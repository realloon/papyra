namespace Papyra.Core.Schema;

public enum SchemaTypeKind {
    Object,
    List,
    String,
    Int,
    Float,
    Bool,
    Enum,
    DefRef,
    Opaque
}

public sealed class SchemaType {
    public required string Name { get; init; }
    public string? FullName { get; init; }
    public string? BaseTypeName { get; init; }
    public string? AssemblyName { get; init; }
    public bool IsFromMod { get; init; }
    public required SchemaTypeKind Kind { get; init; }
    public string? Description { get; init; }
    public SchemaType? ItemType { get; init; }
    public string ItemElementName { get; init; } = "li";
    public Dictionary<string, SchemaField> Fields { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, SchemaField> Aliases { get; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> IgnoredElements { get; } = new(StringComparer.OrdinalIgnoreCase);
    public bool CaseInsensitiveFields { get; init; }
    public bool AllowRepeatableChildren { get; init; }
    public IReadOnlyList<string>? EnumValues { get; init; }
    public bool IsFlagsEnum { get; init; }

    public static SchemaType String { get; } = new() { Name = "string", Kind = SchemaTypeKind.String };
    public static SchemaType Int { get; } = new() { Name = "int", Kind = SchemaTypeKind.Int };
    public static SchemaType Float { get; } = new() { Name = "float", Kind = SchemaTypeKind.Float };
    public static SchemaType Bool { get; } = new() { Name = "bool", Kind = SchemaTypeKind.Bool };

    public static SchemaType Opaque(string name, string? description = null) => new() {
        Name = name,
        Kind = SchemaTypeKind.Opaque,
        Description = description
    };

    public static SchemaType DefRef(string defTypeName, string? fullName = null) => new() {
        Name = defTypeName,
        FullName = fullName ?? defTypeName,
        Kind = SchemaTypeKind.DefRef,
        Description = $"Reference to a `{defTypeName}` by its `defName`."
    };

    public static SchemaType ListOf(SchemaType itemType, string itemElementName = "li", string? description = null) =>
        new() {
            Name = $"List<{itemType.Name}>",
            Kind = SchemaTypeKind.List,
            ItemType = itemType,
            ItemElementName = itemElementName,
            Description = description,
            AllowRepeatableChildren = true
        };

    public SchemaType WithField(
        string name,
        SchemaType type,
        string? defaultValue = null,
        string? description = null,
        string? declaringType = null,
        bool isFromMod = false) {
        Fields[name] = new SchemaField(name, type, defaultValue, description, declaringType, isFromMod);
        return this;
    }

    public bool TryResolveField(string elementName, out SchemaField field, out bool isCaseMismatch, out bool isAlias) {
        isCaseMismatch = false;
        isAlias = false;

        if (Fields.TryGetValue(elementName, out field!)) {
            return true;
        }

        foreach (var pair in Fields) {
            if (string.Equals(pair.Key, elementName, StringComparison.OrdinalIgnoreCase)) {
                field = pair.Value;
                isCaseMismatch = !CaseInsensitiveFields;
                return true;
            }
        }

        if (Aliases.TryGetValue(elementName, out field!)) {
            isAlias = true;
            return true;
        }

        field = null!;
        return false;
    }
}

public sealed record SchemaField(
    string Name,
    SchemaType Type,
    string? DefaultValue = null,
    string? Description = null,
    string? DeclaringType = null,
    bool IsFromMod = false);

public sealed class SchemaRegistry {
    public required string RootElementName { get; init; }
    public required SchemaType RootType { get; init; }
    public bool IgnoreUnrecognizedRoots { get; init; }

    private readonly Dictionary<string, SchemaType> _typesByName = new(StringComparer.OrdinalIgnoreCase);

    public void RegisterType(string name, SchemaType type) {
        _typesByName[name] = type;
    }

    public SchemaType? ResolveType(string name) =>
        _typesByName.TryGetValue(name, out var type) ? type : null;

    public static SchemaRegistry EmptyDefs() => new() {
        RootElementName = "Defs",
        RootType = new SchemaType {
            Name = "Defs",
            Kind = SchemaTypeKind.Object,
            AllowRepeatableChildren = true
        },
        IgnoreUnrecognizedRoots = true
    };
}