using System.Buffers.Binary;
using System.Globalization;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;

namespace Papyra.Server.RimWorld;

internal static class CtorDefaultExtractor {
    private enum ConstKind : byte {
        String,
        Int,
        Float,
        Double
    }

    private readonly record struct DecodedValue(
        ConstKind Kind,
        string? Str = null,
        long Int = 0,
        float Flt = 0,
        double Dbl = 0);

    public static void ExtractOwnDefaults(
        LoadedModule module,
        TypeDefinition typeDef,
        Func<MetaTypeRef, TypeEntry?> resolveTypeRef,
        Func<TypeEntry, long, string?> formatEnumValue,
        Dictionary<string, string> defaults) {
        var reader = module.Reader;
        foreach (var mh in typeDef.GetMethods()) {
            var m = reader.GetMethodDefinition(mh);
            if ((m.Attributes & (MethodAttributes.Static | MethodAttributes.RTSpecialName)) !=
                MethodAttributes.RTSpecialName) continue;
            if (m.RelativeVirtualAddress == 0 || !reader.StringComparer.Equals(m.Name, ".ctor")) continue;

            var sig = reader.GetBlobReader(m.Signature);
            _ = sig.ReadSignatureHeader();
            if (sig.ReadCompressedInteger() != 0) continue;

            var il = module.PeReader.GetMethodBody(m.RelativeVirtualAddress).GetILBytes();
            if (il is { Length: > 0 }) {
                ScanCtorIl(il, module, resolveTypeRef, formatEnumValue, defaults);
            }

            return;
        }
    }

    public static string? GetClrDefault(
        MetaTypeRef fieldType,
        Func<MetaTypeRef, TypeEntry?> resolveTypeRef,
        Func<TypeEntry, long, string?> formatEnumValue) =>
        TryFormatIntLike(0, fieldType, resolveTypeRef, formatEnumValue, out var formatted) ? formatted : null;

    private static void ScanCtorIl(
        byte[] il,
        LoadedModule module,
        Func<MetaTypeRef, TypeEntry?> resolveTypeRef,
        Func<TypeEntry, long, string?> formatEnumValue,
        Dictionary<string, string> defaults) {
        var span = il.AsSpan();
        var pos = 0;

        while (pos < span.Length) {
            var op = span[pos];
            // Stop conservatively at any branch/switch to avoid misreporting conditional assignments.
            if (op is (>= 0x2B and <= 0x45) or 0xDD or 0xDE) break;

            // Match: ldarg.0 (0x02) -> constant load -> [optional conv.*] -> stfld (0x7D)
            if (op == 0x02 && pos + 1 < span.Length) {
                var valPos = pos + 1;
                if (TryReadConstant(span, ref valPos, module.Reader, out var decoded)) {
                    if (valPos < span.Length &&
                        span[valPos] is (>= 0x67 and <= 0x6E) or 0x76 or (>= 0xD1 and <= 0xD6)) {
                        valPos++;
                    }

                    if (valPos + 5 <= span.Length && span[valPos] == 0x7D) {
                        var token = BinaryPrimitives.ReadInt32LittleEndian(span.Slice(valPos + 1, 4));
                        if (TryResolveFieldInfo(module, token, out var fieldName, out var fieldType) &&
                            TryFormatConstant(decoded, fieldType, resolveTypeRef, formatEnumValue, out var formatted)) {
                            defaults[fieldName] = formatted;
                            pos = valPos + 5;
                            continue;
                        }
                    }
                }
            }

            if (!AdvanceInstruction(span, ref pos)) break;
        }
    }

    private static bool TryReadConstant(ReadOnlySpan<byte> span, ref int pos, MetadataReader reader,
        out DecodedValue value) {
        value = default;
        if (pos >= span.Length) return false;

        var op = span[pos];
        switch (op) {
            case >= 0x15 and <= 0x1E:
                value = new DecodedValue(ConstKind.Int, Int: op - 0x16);
                pos++;
                return true;
            case 0x1F when pos + 2 <= span.Length:
                value = new DecodedValue(ConstKind.Int, Int: (sbyte)span[pos + 1]);
                pos += 2;
                return true;
            case 0x20 when pos + 5 <= span.Length:
                value = new DecodedValue(ConstKind.Int,
                    Int: BinaryPrimitives.ReadInt32LittleEndian(span.Slice(pos + 1, 4)));
                pos += 5;
                return true;
            case 0x21 when pos + 9 <= span.Length:
                value = new DecodedValue(ConstKind.Int,
                    Int: BinaryPrimitives.ReadInt64LittleEndian(span.Slice(pos + 1, 8)));
                pos += 9;
                return true;
            case 0x22 when pos + 5 <= span.Length:
                value = new DecodedValue(ConstKind.Float,
                    Flt: BinaryPrimitives.ReadSingleLittleEndian(span.Slice(pos + 1, 4)));
                pos += 5;
                return true;
            case 0x23 when pos + 9 <= span.Length:
                value = new DecodedValue(ConstKind.Double,
                    Dbl: BinaryPrimitives.ReadDoubleLittleEndian(span.Slice(pos + 1, 8)));
                pos += 9;
                return true;
            case 0x72 when pos + 5 <= span.Length: // ldstr
                var tok = BinaryPrimitives.ReadInt32LittleEndian(span.Slice(pos + 1, 4));
                value = new DecodedValue(ConstKind.String,
                    Str: reader.GetUserString(MetadataTokens.UserStringHandle(tok & 0x00FFFFFF)));
                pos += 5;
                return true;
            default:
                return false;
        }
    }

    private static bool TryResolveFieldInfo(LoadedModule module, int token, out string fieldName,
        out MetaTypeRef fieldType) {
        fieldName = "";
        fieldType = default!;
        try {
            var handle = MetadataTokens.EntityHandle(token);
            if (handle.Kind == HandleKind.FieldDefinition) {
                var fd = module.Reader.GetFieldDefinition((FieldDefinitionHandle)handle);
                fieldName = module.Reader.GetString(fd.Name);
                fieldType = fd.DecodeSignature(module.SignatureProvider, null);
                return true;
            }

            if (handle.Kind == HandleKind.MemberReference) {
                var mr = module.Reader.GetMemberReference((MemberReferenceHandle)handle);
                if (mr.GetKind() != MemberReferenceKind.Field) return false;
                fieldName = module.Reader.GetString(mr.Name);
                fieldType = mr.DecodeFieldSignature(module.SignatureProvider, null);
                return true;
            }
        } catch {
            /* ignore malformed tokens */
        }

        return false;
    }

    private static bool TryFormatConstant(
        DecodedValue decoded,
        MetaTypeRef fieldType,
        Func<MetaTypeRef, TypeEntry?> resolveTypeRef,
        Func<TypeEntry, long, string?> formatEnumValue,
        out string formatted) {
        formatted = "";
        if (fieldType.IsNullable) return false;

        switch (decoded.Kind) {
            case ConstKind.String:
                if (fieldType is { Kind: MetaTypeKind.Primitive, PrimitiveType: PrimitiveTypeCode.String } or
                    { Kind: MetaTypeKind.Named, FullName: "System.String" or "Verse.TaggedString" }) {
                    formatted = decoded.Str!;
                    return true;
                }

                return false;
            case ConstKind.Int:
                return TryFormatIntLike(decoded.Int, fieldType, resolveTypeRef, formatEnumValue, out formatted);
            case ConstKind.Float:
                if (!float.IsFinite(decoded.Flt)) return false;
                formatted = decoded.Flt.ToString(CultureInfo.InvariantCulture);
                return true;
            case ConstKind.Double:
                if (!double.IsFinite(decoded.Dbl)) return false;
                formatted = decoded.Dbl.ToString(CultureInfo.InvariantCulture);
                return true;
            default:
                return false;
        }
    }

    private static bool TryFormatIntLike(
        long intVal,
        MetaTypeRef fieldType,
        Func<MetaTypeRef, TypeEntry?> resolveTypeRef,
        Func<TypeEntry, long, string?> formatEnumValue,
        out string formatted) {
        formatted = "";
        if (fieldType.IsNullable) return false;

        if (fieldType.Kind == MetaTypeKind.Primitive) {
            switch (fieldType.PrimitiveType) {
                case PrimitiveTypeCode.Boolean:
                    formatted = intVal != 0 ? "true" : "false";
                    return true;
                case PrimitiveTypeCode.SByte or PrimitiveTypeCode.Byte or
                    PrimitiveTypeCode.Int16 or PrimitiveTypeCode.UInt16 or
                    PrimitiveTypeCode.Int32 or PrimitiveTypeCode.UInt32 or
                    PrimitiveTypeCode.Int64 or PrimitiveTypeCode.UInt64:
                    formatted = intVal.ToString(CultureInfo.InvariantCulture);
                    return true;
                case PrimitiveTypeCode.Single or PrimitiveTypeCode.Double:
                    formatted = ((double)intVal).ToString(CultureInfo.InvariantCulture);
                    return true;
                default:
                    return false;
            }
        }

        if (fieldType.Kind == MetaTypeKind.Named) {
            if (fieldType.FullName == "System.Decimal") {
                formatted = ((double)intVal).ToString(CultureInfo.InvariantCulture);
                return true;
            }

            if (resolveTypeRef(fieldType) is { IsEnum: true } resolved &&
                formatEnumValue(resolved, intVal) is { } enumName) {
                formatted = enumName;
                return true;
            }
        }

        return false;
    }

    private static bool AdvanceInstruction(ReadOnlySpan<byte> span, ref int pos) {
        var op = span[pos++];
        if (op == 0xFE) {
            if (pos >= span.Length) return false;
            pos += span[pos++] switch {
                0x06 or 0x07 or 0x15 or 0x16 or 0x1C => 4,
                >= 0x09 and <= 0x0E => 2,
                0x12 or 0x19 => 1,
                _ => 0
            };
            return pos <= span.Length;
        }

        pos += op switch {
            (>= 0x0E and <= 0x13) or 0x1F or (>= 0x2B and <= 0x37) or 0xDE => 1,
            0x20 or 0x22 or (>= 0x27 and <= 0x29) or (>= 0x38 and <= 0x44) or (>= 0x6F and <= 0x75) or
                0x79 or (>= 0x7B and <= 0x81) or 0x8C or 0x8D or 0x8F or (>= 0xA3 and <= 0xA5) or
                0xC2 or 0xC6 or 0xD0 or 0xDD => 4,
            0x21 or 0x23 => 8,
            _ => 0
        };
        return pos <= span.Length;
    }
}