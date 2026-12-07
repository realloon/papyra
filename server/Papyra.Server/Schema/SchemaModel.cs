namespace Papyra.Server.Schema;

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

public sealed class SchemaType(Action<SchemaType>? populate = null) {
    private readonly Dictionary<string, SchemaField> _fields = new(StringComparer.Ordinal);
    private readonly Dictionary<string, SchemaField> _aliases = new(StringComparer.OrdinalIgnoreCase);
    private Action<SchemaType>? _populate = populate;
    private HashSet<string>? _enumValueSet;
    private SchemaField[]? _sortedFields;

    public required string Name { get; init; }
    public string? FullName { get; init; }
    public string? BaseTypeName { get; init; }
    public string? AssemblyName { get; init; }
    public required SchemaTypeKind Kind { get; init; }
    public string? Description { get; init; }
    public SchemaType? ItemType { get; private init; }
    public string ItemElementName { get; private init; } = "li";
    public bool AllowRepeatableChildren { get; init; }
    public IReadOnlyList<string>? EnumValues { get; init; }
    public bool IsFlagsEnum { get; init; }

    public Dictionary<string, SchemaField> Fields {
        get {
            EnsurePopulated();
            return _fields;
        }
    }

    public Dictionary<string, SchemaField> Aliases {
        get {
            EnsurePopulated();
            return _aliases;
        }
    }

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

    public static SchemaType ListOf(SchemaType itemType, string itemElementName = "li", string? description = null) => new() {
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
        _sortedFields = null;
        return this;
    }

    public bool TryResolveField(string elementName, out SchemaField field, out bool isAlias) {
        EnsurePopulated();
        isAlias = false;

        if (_fields.TryGetValue(elementName, out field!)) {
            return true;
        }

        if (_aliases.Count > 0 && _aliases.TryGetValue(elementName, out field!)) {
            isAlias = true;
            return true;
        }

        field = null!;
        return false;
    }

    public SchemaField[] GetSortedFields() {
        EnsurePopulated();
        var cached = _sortedFields;
        if (cached is not null) return cached;

        var arr = new SchemaField[_fields.Count];
        var idx = 0;
        foreach (var field in _fields.Values) {
            arr[idx++] = field;
        }
        Array.Sort(arr, static (a, b) => string.CompareOrdinal(a.Name, b.Name));
        _sortedFields = arr;
        return arr;
    }

    public bool ContainsEnumValue(string token) => ContainsEnumValue(token.AsSpan());

    public bool ContainsEnumValue(ReadOnlySpan<char> token) {
        if (EnumValues is null) return true;
        var set = _enumValueSet;
        if (set is null) {
            set = new HashSet<string>(EnumValues.Count, StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < EnumValues.Count; i++) {
                set.Add(EnumValues[i]);
            }
            _enumValueSet = set;
        }
        return set.GetAlternateLookup<ReadOnlySpan<char>>().Contains(token);
    }

    private void EnsurePopulated() {
        var populate = _populate;
        if (populate is null) return;
        _populate = null;
        _sortedFields = null;
        populate(this);
    }
}

public sealed record SchemaField(
    string Name,
    SchemaType Type,
    string? DefaultValue = null,
    string? Description = null,
    string? DeclaringType = null,
    bool IsFromMod = false);

public sealed record SubclassCandidate(
    string XmlName,
    string? BaseTypeName,
    string? AssemblyName,
    bool IsFromMod);

public sealed class SchemaRegistry(
    Func<string, SchemaType?>? typeResolver = null,
    Func<string, IReadOnlyList<SubclassCandidate>>? subclassResolver = null) {
    public required string RootElementName { get; init; }
    public required SchemaType RootType { get; init; }
    public bool IgnoreUnrecognizedRoots { get; init; }

    private readonly Dictionary<string, SchemaType> _typesByName = new(StringComparer.OrdinalIgnoreCase);

    public SchemaType? ResolveType(string name) {
        if (_typesByName.TryGetValue(name, out var cached)) {
            return cached;
        }

        var resolved = typeResolver?.Invoke(name);
        if (resolved is not null) {
            _typesByName[name] = resolved;
        }

        return resolved;
    }

    public IReadOnlyList<SubclassCandidate> FindSubclasses(string baseFullName) =>
        subclassResolver?.Invoke(baseFullName) ?? [];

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
