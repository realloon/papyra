using System.Buffers.Binary;
using System.Globalization;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;

namespace Papyra.Server.RimWorld;

internal static class CtorDefaultExtractor {
    public static void ExtractOwnDefaults(
        LoadedModule module,
        TypeDefinition typeDef,
        Func<MetaTypeRef, TypeEntry?> resolveTypeRef,
        Func<TypeEntry, long, string?> formatEnumValue,
        Dictionary<string, string> defaults) {
        var reader = module.Reader;

        MethodDefinitionHandle ctorHandle = default;
        foreach (var mh in typeDef.GetMethods()) {
            var method = reader.GetMethodDefinition(mh);
            if ((method.Attributes & MethodAttributes.Static) != 0) continue;
            if ((method.Attributes & MethodAttributes.RTSpecialName) == 0) continue;
            if (!reader.StringComparer.Equals(method.Name, ".ctor")) continue;
            if (method.RelativeVirtualAddress == 0) continue;

            // Check parameterless signature: header byte followed by ParamCount == 0
            var sig = reader.GetBlobReader(method.Signature);
            _ = sig.ReadSignatureHeader();
            if (sig.ReadCompressedInteger() != 0) continue;

            ctorHandle = mh;
            break;
        }

        if (ctorHandle.IsNil) return;

        var ctorDef = reader.GetMethodDefinition(ctorHandle);
        var body = module.PeReader.GetMethodBody(ctorDef.RelativeVirtualAddress);
        var il = body.GetILBytes();
        if (il is null || il.Length == 0) return;

        ScanCtorIl(il, module, resolveTypeRef, formatEnumValue, defaults);
    }

    public static string? GetClrDefault(
        MetaTypeRef fieldType,
        Func<MetaTypeRef, TypeEntry?> resolveTypeRef,
        Func<TypeEntry, long, string?> formatEnumValue) {
        if (fieldType.IsNullable) return null; // Nullable<T> defaults to null

        if (fieldType.Kind == MetaTypeKind.Primitive) {
            return fieldType.PrimitiveType switch {
                PrimitiveTypeCode.Boolean => "false",
                PrimitiveTypeCode.SByte or PrimitiveTypeCode.Byte or
                PrimitiveTypeCode.Int16 or PrimitiveTypeCode.UInt16 or
                PrimitiveTypeCode.Int32 or PrimitiveTypeCode.UInt32 or
                PrimitiveTypeCode.Int64 or PrimitiveTypeCode.UInt64 => "0",
                PrimitiveTypeCode.Single or PrimitiveTypeCode.Double => "0",
                _ => null
            };
        }

        if (fieldType.Kind == MetaTypeKind.Named) {
            if (fieldType.FullName == "System.Decimal") return "0";
            var resolved = resolveTypeRef(fieldType);
            if (resolved is { IsEnum: true }) {
                return formatEnumValue(resolved, 0);
            }
        }

        return null;
    }

    private readonly struct DecodedValue {
        public readonly byte Kind; // 1 = string, 2 = int64, 3 = float, 4 = double
        public readonly string? StringVal;
        public readonly long IntVal;
        public readonly float FloatVal;
        public readonly double DoubleVal;

        private DecodedValue(byte kind, string? s, long i, float f, double d) {
            Kind = kind;
            StringVal = s;
            IntVal = i;
            FloatVal = f;
            DoubleVal = d;
        }

        public static DecodedValue Str(string s) => new(1, s, 0, 0, 0);
        public static DecodedValue Int(long i) => new(2, null, i, 0, 0);
        public static DecodedValue Flt(float f) => new(3, null, 0, f, 0);
        public static DecodedValue Dbl(double d) => new(4, null, 0, 0, d);
    }

    private static void ScanCtorIl(
        byte[] il,
        LoadedModule module,
        Func<MetaTypeRef, TypeEntry?> resolveTypeRef,
        Func<TypeEntry, long, string?> formatEnumValue,
        Dictionary<string, string> defaults) {
        var reader = module.Reader;
        var span = il.AsSpan();
        var pos = 0;

        while (pos < span.Length) {
            var op = span[pos];

            // Stop conservatively at any branch or switch to avoid misreporting conditional assignments.
            if (IsBranchOpcode(op)) {
                break;
            }

            // Match: ldarg.0 (0x02) -> constant load -> [optional conv.*] -> stfld (0x7D)
            if (op == 0x02 && pos + 1 < span.Length) {
                var valPos = pos + 1;
                if (TryReadConstant(span, ref valPos, reader, out var decoded)) {
                    // Optional numeric conversion
                    if (valPos < span.Length && IsNumericConversion(span[valPos])) {
                        valPos++;
                    }

                    if (valPos + 5 <= span.Length && span[valPos] == 0x7D) {
                        var fieldToken = BinaryPrimitives.ReadInt32LittleEndian(span.Slice(valPos + 1, 4));
                        if (TryResolveFieldInfo(module, fieldToken, out var fieldName, out var fieldType) &&
                            TryFormatConstant(decoded, fieldType, resolveTypeRef, formatEnumValue, out var formatted)) {
                            defaults[fieldName] = formatted;
                            pos = valPos + 5;
                            continue;
                        }
                    }
                }
            }

            if (!AdvanceInstruction(span, ref pos)) {
                break;
            }
        }
    }

    private static bool TryReadConstant(
        ReadOnlySpan<byte> span,
        ref int pos,
        MetadataReader reader,
        out DecodedValue value) {
        value = default;
        if (pos >= span.Length) return false;

        var op = span[pos];
        switch (op) {
            case 0x15: value = DecodedValue.Int(-1); pos++; return true;
            case 0x16: value = DecodedValue.Int(0); pos++; return true;
            case 0x17: value = DecodedValue.Int(1); pos++; return true;
            case 0x18: value = DecodedValue.Int(2); pos++; return true;
            case 0x19: value = DecodedValue.Int(3); pos++; return true;
            case 0x1A: value = DecodedValue.Int(4); pos++; return true;
            case 0x1B: value = DecodedValue.Int(5); pos++; return true;
            case 0x1C: value = DecodedValue.Int(6); pos++; return true;
            case 0x1D: value = DecodedValue.Int(7); pos++; return true;
            case 0x1E: value = DecodedValue.Int(8); pos++; return true;
            case 0x1F:
                if (pos + 2 > span.Length) return false;
                value = DecodedValue.Int((sbyte)span[pos + 1]);
                pos += 2;
                return true;
            case 0x20:
                if (pos + 5 > span.Length) return false;
                value = DecodedValue.Int(BinaryPrimitives.ReadInt32LittleEndian(span.Slice(pos + 1, 4)));
                pos += 5;
                return true;
            case 0x21:
                if (pos + 9 > span.Length) return false;
                value = DecodedValue.Int(BinaryPrimitives.ReadInt64LittleEndian(span.Slice(pos + 1, 8)));
                pos += 9;
                return true;
            case 0x22:
                if (pos + 5 > span.Length) return false;
                value = DecodedValue.Flt(BinaryPrimitives.ReadSingleLittleEndian(span.Slice(pos + 1, 4)));
                pos += 5;
                return true;
            case 0x23:
                if (pos + 9 > span.Length) return false;
                value = DecodedValue.Dbl(BinaryPrimitives.ReadDoubleLittleEndian(span.Slice(pos + 1, 8)));
                pos += 9;
                return true;
            case 0x72: // ldstr
                if (pos + 5 > span.Length) return false;
                var strToken = BinaryPrimitives.ReadInt32LittleEndian(span.Slice(pos + 1, 4));
                var strHandle = MetadataTokens.UserStringHandle(strToken & 0x00FFFFFF);
                value = DecodedValue.Str(reader.GetUserString(strHandle));
                pos += 5;
                return true;
            default:
                return false;
        }
    }

    private static bool TryResolveFieldInfo(
        LoadedModule module,
        int token,
        out string fieldName,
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
            // Ignore malformed metadata tokens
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
        if (fieldType.IsNullable) {
            // Matches Cecil behavior: UnwrapNullable returned null -> effectiveType was Nullable<T>, whose FullName != primitive
            return false;
        }

        if (decoded.Kind == 1) {
            if ((fieldType.Kind == MetaTypeKind.Primitive && fieldType.PrimitiveType == PrimitiveTypeCode.String) ||
                (fieldType.Kind == MetaTypeKind.Named && fieldType.FullName is "System.String" or "Verse.TaggedString")) {
                formatted = decoded.StringVal!;
                return true;
            }
            return false;
        }

        if (decoded.Kind == 2) {
            var intVal = decoded.IntVal;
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

                var resolved = resolveTypeRef(fieldType);
                if (resolved is { IsEnum: true }) {
                    var enumName = formatEnumValue(resolved, intVal);
                    if (enumName is not null) {
                        formatted = enumName;
                        return true;
                    }
                }
            }

            return false;
        }

        if (decoded.Kind == 3) {
            if (float.IsNaN(decoded.FloatVal) || float.IsInfinity(decoded.FloatVal)) return false;
            formatted = decoded.FloatVal.ToString(CultureInfo.InvariantCulture);
            return true;
        }

        if (decoded.Kind == 4) {
            if (double.IsNaN(decoded.DoubleVal) || double.IsInfinity(decoded.DoubleVal)) return false;
            formatted = decoded.DoubleVal.ToString(CultureInfo.InvariantCulture);
            return true;
        }

        return false;
    }

    private static bool IsBranchOpcode(byte op) =>
        (op >= 0x2B && op <= 0x45) || op == 0xDD || op == 0xDE;

    private static bool IsNumericConversion(byte op) =>
        (op >= 0x67 && op <= 0x6E) || op == 0x76 || (op >= 0xD1 && op <= 0xD6);

    private static bool AdvanceInstruction(ReadOnlySpan<byte> span, ref int pos) {
        var op = span[pos++];
        if (op == 0xFE) {
            if (pos >= span.Length) return false;
            var op2 = span[pos++];
            var size2 = op2 switch {
                0x06 or 0x07 or 0x15 or 0x16 or 0x1C => 4,
                0x09 or 0x0A or 0x0B or 0x0C or 0x0D or 0x0E => 2,
                0x12 or 0x19 => 1,
                _ => 0
            };
            pos += size2;
            return pos <= span.Length;
        }

        if (op == 0x45) {
            // switch
            if (pos + 4 > span.Length) return false;
            var count = BinaryPrimitives.ReadInt32LittleEndian(span.Slice(pos, 4));
            pos += 4 + count * 4;
            return pos <= span.Length;
        }

        var size = op switch {
            >= 0x0E and <= 0x13 => 1,
            0x1F => 1,
            >= 0x2B and <= 0x37 => 1,
            0xDE => 1,
            0x20 or 0x22 => 4,
            0x27 or 0x28 or 0x29 => 4,
            >= 0x38 and <= 0x44 => 4,
            >= 0x6F and <= 0x75 => 4,
            0x79 or 0x7B or 0x7C or 0x7D or 0x7E or 0x7F or 0x80 or 0x81 => 4,
            0x8C or 0x8D or 0x8F => 4,
            0xA3 or 0xA4 or 0xA5 => 4,
            0xC2 or 0xC6 or 0xD0 or 0xDD => 4,
            0x21 or 0x23 => 8,
            _ => 0
        };

        pos += size;
        return pos <= span.Length;
    }
}
