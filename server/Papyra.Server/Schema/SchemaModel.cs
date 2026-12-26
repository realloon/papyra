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
    private string? _fullName;

    public required string Name { get; init; }

    public string FullName {
        get => _fullName ?? Name;
        init => _fullName = value;
    }

    public string? BaseTypeName { get; init; }
    public string? AssemblyName { get; init; }
    public required SchemaTypeKind Kind { get; init; }
    public string? Description { get; init; }
    public SchemaType? ItemType { get; private init; }
    public string ItemElementName { get; private init; } = "li";
    public bool AllowRepeatableChildren { get; init; }
    // Triggers Class="$1" completion snippets; bare elements remain valid and rely on PAP011 for unknown fields.
    public bool RequiresClassAttribute { get; init; }
    public IReadOnlyList<string> EnumValues { get; init; } = [];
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

    public static SchemaType Opaque(string name, string? description = null) =>
        new() { Name = name, Kind = SchemaTypeKind.Opaque, Description = description };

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
        string name, SchemaType type, string? defaultValue = null,
        string? description = null, string? declaringType = null, bool isFromMod = false) {
        Fields[name] = new SchemaField(name, type, defaultValue, description, declaringType, isFromMod);
        _sortedFields = null;
        return this;
    }

    public bool TryResolveField(string elementName, out SchemaField field, out bool isAlias) {
        EnsurePopulated();
        isAlias = false;
        if (_fields.TryGetValue(elementName, out field!)) return true;
        if (_aliases.Count > 0 && _aliases.TryGetValue(elementName, out field!)) {
            isAlias = true;
            return true;
        }

        field = null!;
        return false;
    }

    public SchemaField[] GetSortedFields() {
        EnsurePopulated();
        if (_sortedFields is not null) return _sortedFields;
        var arr = _fields.Values.ToArray();
        Array.Sort(arr, static (a, b) => string.CompareOrdinal(a.Name, b.Name));
        return _sortedFields = arr;
    }

    public bool ContainsEnumValue(string token) {
        if (EnumValues.Count == 0) return true;
        _enumValueSet ??= new HashSet<string>(EnumValues, StringComparer.OrdinalIgnoreCase);
        return _enumValueSet.Contains(token);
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
    private readonly Dictionary<string, SchemaType> _typesByName = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, SchemaType> _additionalRoots = new(StringComparer.Ordinal);

    public required string RootElementName { get; init; }
    public required SchemaType RootType { get; init; }
    public bool IgnoreUnrecognizedRoots { get; init; }

    public SchemaRegistry WithRoot(string elementName, SchemaType rootType) {
        _additionalRoots[elementName] = rootType;
        return this;
    }

    public bool TryGetRoot(string elementName, out SchemaType rootType) {
        if (elementName == RootElementName) {
            rootType = RootType;
            return true;
        }

        return _additionalRoots.TryGetValue(elementName, out rootType!);
    }

    public IEnumerable<(string ElementName, SchemaType Type)> GetAllRoots() {
        yield return (RootElementName, RootType);
        foreach (var (name, type) in _additionalRoots) yield return (name, type);
    }

    public SchemaType? ResolveType(string name) {
        if (_typesByName.TryGetValue(name, out var cached)) return cached;
        var resolved = typeResolver?.Invoke(name);
        if (resolved is not null) _typesByName[name] = resolved;
        return resolved;
    }

    public IReadOnlyList<SubclassCandidate> FindSubclasses(string baseFullName) =>
        subclassResolver?.Invoke(baseFullName) ?? [];

    public static SchemaRegistry EmptyDefs() => new() {
        RootElementName = "Defs",
        RootType = new SchemaType { Name = "Defs", Kind = SchemaTypeKind.Object, AllowRepeatableChildren = true },
        IgnoreUnrecognizedRoots = true
    };
}