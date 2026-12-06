using System.Globalization;
using Mono.Cecil;
using Mono.Cecil.Cil;

namespace Papyra.Server.RimWorld;

internal static class CtorDefaultExtractor {
    public static Dictionary<string, string> ExtractDefaults(TypeDefinition type) {
        var defaults = new Dictionary<string, string>(StringComparer.Ordinal);
        var chain = new Stack<TypeDefinition>();

        for (var cur = type; cur is not null && cur.FullName != "System.Object"; cur = ResolveSafe(cur.BaseType)) {
            chain.Push(cur);
        }

        while (chain.Count > 0) {
            var current = chain.Pop();
            ExtractFromTypeCtor(current, defaults);
        }

        return defaults;
    }

    private static void ExtractFromTypeCtor(TypeDefinition type, Dictionary<string, string> defaults) {
        var ctor = type.Methods.FirstOrDefault(m =>
            m.IsConstructor && !m.IsStatic && m.Parameters.Count == 0 && m.HasBody);

        if (ctor is null) return;

        var instructions = ctor.Body.Instructions;
        for (var i = 0; i < instructions.Count; i++) {
            var instr = instructions[i];

            // Stop conservatively at any branch or switch to avoid misreporting conditional assignments.
            if (IsBranch(instr.OpCode)) {
                break;
            }

            if (instr.OpCode != OpCodes.Ldarg_0) continue;
            if (i + 2 >= instructions.Count) continue;

            var valueInstr = instructions[i + 1];
            var nextIndex = i + 2;

            // Optional numeric conversion (e.g. ldc.i4.1; conv.r4; stfld)
            if (nextIndex < instructions.Count && IsNumericConversion(instructions[nextIndex].OpCode)) {
                nextIndex++;
            }

            if (nextIndex >= instructions.Count) continue;
            var storeInstr = instructions[nextIndex];
            if (storeInstr.OpCode != OpCodes.Stfld) continue;
            if (storeInstr.Operand is not FieldReference fieldRef) continue;

            if (TryFormatConstant(valueInstr, fieldRef.FieldType, out var formatted)) {
                defaults[fieldRef.Name] = formatted;
                i = nextIndex;
            }
        }
    }

    public static string? GetClrDefault(TypeReference fieldType) {
        var unwrapped = UnwrapNullable(fieldType);
        if (unwrapped is null) return null; // Nullable<T> defaults to null

        var fullName = unwrapped.FullName;
        if (fullName == "System.Boolean") return "false";
        if (IsIntegerType(fullName)) return "0";
        if (IsFloatType(fullName)) return "0";

        var resolved = ResolveSafe(unwrapped);
        if (resolved is { IsEnum: true }) {
            return FormatEnumValue(resolved, 0);
        }

        return null;
    }

    private static bool TryFormatConstant(Instruction valueInstr, TypeReference fieldType, out string formatted) {
        formatted = "";

        var unwrapped = UnwrapNullable(fieldType);
        var effectiveType = unwrapped ?? fieldType;
        var fullName = effectiveType.FullName;

        if (valueInstr.OpCode == OpCodes.Ldstr && valueInstr.Operand is string str) {
            if (fullName is "System.String" or "Verse.TaggedString") {
                formatted = str;
                return true;
            }

            return false;
        }

        if (TryReadInt64(valueInstr, out var intVal)) {
            if (fullName == "System.Boolean") {
                formatted = intVal != 0 ? "true" : "false";
                return true;
            }

            if (IsIntegerType(fullName)) {
                formatted = intVal.ToString(CultureInfo.InvariantCulture);
                return true;
            }

            if (IsFloatType(fullName)) {
                formatted = ((double)intVal).ToString(CultureInfo.InvariantCulture);
                return true;
            }

            var resolved = ResolveSafe(effectiveType);
            if (resolved is { IsEnum: true }) {
                var enumName = FormatEnumValue(resolved, intVal);
                if (enumName is not null) {
                    formatted = enumName;
                    return true;
                }
            }

            return false;
        }

        if (valueInstr.OpCode == OpCodes.Ldc_R4 && valueInstr.Operand is float f) {
            if (float.IsNaN(f) || float.IsInfinity(f)) return false;
            formatted = f.ToString(CultureInfo.InvariantCulture);
            return true;
        }

        if (valueInstr.OpCode == OpCodes.Ldc_R8 && valueInstr.Operand is double d) {
            if (double.IsNaN(d) || double.IsInfinity(d)) return false;
            formatted = d.ToString(CultureInfo.InvariantCulture);
            return true;
        }

        return false;
    }

    private static string? FormatEnumValue(TypeDefinition enumType, long rawValue) {
        foreach (var field in enumType.Fields) {
            if (!field.IsStatic || !field.HasConstant || field.Constant is null) continue;
            try {
                if (Convert.ToInt64(field.Constant, CultureInfo.InvariantCulture) == rawValue) {
                    return field.Name;
                }
            } catch {
                // Ignore non-convertible enum underlying constants
            }
        }

        return null;
    }

    private static bool TryReadInt64(Instruction instr, out long value) {
        switch (instr.OpCode.Code) {
            case Code.Ldc_I4_M1:
                value = -1;
                return true;
            case Code.Ldc_I4_0:
                value = 0;
                return true;
            case Code.Ldc_I4_1:
                value = 1;
                return true;
            case Code.Ldc_I4_2:
                value = 2;
                return true;
            case Code.Ldc_I4_3:
                value = 3;
                return true;
            case Code.Ldc_I4_4:
                value = 4;
                return true;
            case Code.Ldc_I4_5:
                value = 5;
                return true;
            case Code.Ldc_I4_6:
                value = 6;
                return true;
            case Code.Ldc_I4_7:
                value = 7;
                return true;
            case Code.Ldc_I4_8:
                value = 8;
                return true;
            case Code.Ldc_I4_S:
                value = Convert.ToInt64(instr.Operand, CultureInfo.InvariantCulture);
                return true;
            case Code.Ldc_I4:
                value = Convert.ToInt64(instr.Operand, CultureInfo.InvariantCulture);
                return true;
            case Code.Ldc_I8:
                value = Convert.ToInt64(instr.Operand, CultureInfo.InvariantCulture);
                return true;
            default:
                value = 0;
                return false;
        }
    }

    private static bool IsBranch(OpCode opCode) =>
        opCode.FlowControl is FlowControl.Branch or FlowControl.Cond_Branch;

    private static bool IsNumericConversion(OpCode opCode) => opCode.Code is
        Code.Conv_I1 or Code.Conv_I2 or Code.Conv_I4 or Code.Conv_I8 or
        Code.Conv_U1 or Code.Conv_U2 or Code.Conv_U4 or Code.Conv_U8 or
        Code.Conv_R4 or Code.Conv_R8 or Code.Conv_R_Un;

    private static TypeReference? UnwrapNullable(TypeReference type) {
        if (type is GenericInstanceType git && git.ElementType.FullName == "System.Nullable`1") {
            return null;
        }

        return type;
    }

    private static bool IsIntegerType(string fullName) => fullName is
        "System.Int32" or "System.Int64" or "System.Int16" or "System.SByte" or
        "System.UInt32" or "System.UInt64" or "System.UInt16" or "System.Byte";

    private static bool IsFloatType(string fullName) => fullName is
        "System.Single" or "System.Double" or "System.Decimal";

    private static TypeDefinition? ResolveSafe(TypeReference? typeRef) {
        if (typeRef is null) return null;
        try {
            return typeRef.Resolve();
        } catch {
            return null;
        }
    }
}