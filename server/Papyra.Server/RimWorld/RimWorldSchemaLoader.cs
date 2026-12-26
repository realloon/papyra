using System.Collections.Immutable;
using System.Diagnostics;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using Papyra.Server.Schema;

namespace Papyra.Server.RimWorld;

public sealed class RimWorldLoadResult(
    SchemaRegistry schema,
    int vanillaDefCount,
    int modDefCount,
    int indexedTypeCount,
    TimeSpan elapsed,
    IReadOnlyList<IDisposable> ownedResources) : IDisposable {
    public SchemaRegistry Schema { get; } = schema;
    public int VanillaDefCount { get; } = vanillaDefCount;
    public int ModDefCount { get; } = modDefCount;
    public int IndexedTypeCount { get; } = indexedTypeCount;
    public TimeSpan Elapsed { get; } = elapsed;

    public void Dispose() {
        foreach (var resource in ownedResources) resource.Dispose();
    }
}

internal enum MetaTypeKind : byte {
    Primitive,
    Named,
    Array,
    GenericInstance,
    Opaque
}

internal sealed class MetaTypeRef {
    public required MetaTypeKind Kind { get; init; }
    public PrimitiveTypeCode PrimitiveType { get; init; }
    public string FullName { get; init; } = "";
    public string SimpleName { get; init; } = "";
    public string? AssemblyName { get; init; }
    public MetaTypeRef? ElementType { get; init; }
    public MetaTypeRef[]? GenericArguments { get; init; }

    public bool IsNullable =>
        Kind == MetaTypeKind.GenericInstance &&
        ElementType is { FullName: "System.Nullable`1" } &&
        GenericArguments is { Length: 1 };

    public static MetaTypeRef OpaqueInstance { get; } = new()
        { Kind = MetaTypeKind.Opaque, FullName = "System.Object", SimpleName = "Object" };
}

internal sealed record TypeEntry(
    LoadedModule Module,
    TypeDefinitionHandle Handle,
    string Name,
    string FullName,
    string XmlName,
    string? BaseTypeFullName,
    string? BaseTypeXmlName,
    bool IsAbstract,
    bool IsInterface,
    bool IsEnum,
    bool HasGenericParameters) {
    public bool IsMod => Module.IsMod;
}

internal sealed class LoadedModule : IDisposable {
    private readonly Dictionary<StringHandle, string> _namespaceCache = [];
    private readonly Dictionary<AssemblyReferenceHandle, string> _asmRefCache = [];

    private readonly Dictionary<TypeReferenceHandle, (string FullName, string SimpleName, string? AssemblyName)>
        _typeRefCache = [];

    private readonly Dictionary<TypeDefinitionHandle, (string FullName, string SimpleName)> _typeDefNameCache = [];

    private bool _attrCtorsIndexed;
    private readonly HashSet<EntityHandle> _flagsAttrCtors = [];
    private readonly HashSet<EntityHandle> _unsavedAttrCtors = [];
    private readonly HashSet<EntityHandle> _loadAliasAttrCtors = [];

    public PEReader PeReader { get; }
    public MetadataReader Reader { get; }
    public string AssemblyName { get; }
    public bool IsMod { get; }
    private readonly bool _isBase;
    public MetadataSignatureProvider SignatureProvider { get; }

    public HashSet<EntityHandle> FlagsAttrCtors {
        get {
            EnsureAttrCtorsIndexed();
            return _flagsAttrCtors;
        }
    }

    public HashSet<EntityHandle> UnsavedAttrCtors {
        get {
            EnsureAttrCtorsIndexed();
            return _unsavedAttrCtors;
        }
    }

    public HashSet<EntityHandle> LoadAliasAttrCtors {
        get {
            EnsureAttrCtorsIndexed();
            return _loadAliasAttrCtors;
        }
    }

    private LoadedModule(PEReader peReader, MetadataReader reader, bool isMod, bool isBase) {
        PeReader = peReader;
        Reader = reader;
        IsMod = isMod;
        _isBase = isBase;
        AssemblyName = reader.IsAssembly ? reader.GetString(reader.GetAssemblyDefinition().Name) : "";
        SignatureProvider = new MetadataSignatureProvider(this);
    }

    public static LoadedModule? TryLoadInMemory(string path, bool isMod, bool isBase = false) =>
        TryLoadFromBytes(ImmutableCollectionsMarshal.AsImmutableArray(File.ReadAllBytes(path)), isMod, isBase);

    public static LoadedModule? TryLoadFromBytes(ImmutableArray<byte> bytes, bool isMod, bool isBase = false) {
        var peReader = new PEReader(bytes);
        if (!peReader.HasMetadata) {
            peReader.Dispose();
            return null;
        }

        return new LoadedModule(peReader, peReader.GetMetadataReader(), isMod, isBase);
    }

    public string GetCachedNamespace(StringHandle handle) {
        if (handle.IsNil) return "";
        if (!_namespaceCache.TryGetValue(handle, out var ns)) {
            _namespaceCache[handle] = ns = Reader.GetString(handle);
        }

        return ns;
    }

    public (string FullName, string SimpleName) GetTypeDefName(TypeDefinitionHandle handle) {
        if (_typeDefNameCache.TryGetValue(handle, out var cached)) return cached;

        var td = Reader.GetTypeDefinition(handle);
        var simple = Reader.GetString(td.Name);
        var full = td.IsNested
            ? $"{GetTypeDefName(td.GetDeclaringType()).FullName}+{simple}"
            : GetCachedNamespace(td.Namespace) is { Length: > 0 } ns
                ? $"{ns}.{simple}"
                : simple;

        return _typeDefNameCache[handle] = (full, simple);
    }

    public (string FullName, string SimpleName, string? AssemblyName) GetTypeRefName(TypeReferenceHandle handle) {
        if (_typeRefCache.TryGetValue(handle, out var cached)) return cached;

        var tr = Reader.GetTypeReference(handle);
        var simple = Reader.GetString(tr.Name);
        string full;
        string? asm = null;
        if (tr.ResolutionScope.Kind == HandleKind.TypeReference) {
            var decl = GetTypeRefName((TypeReferenceHandle)tr.ResolutionScope);
            full = $"{decl.FullName}+{simple}";
            asm = decl.AssemblyName;
        } else {
            var ns = GetCachedNamespace(tr.Namespace);
            full = ns.Length == 0 ? simple : $"{ns}.{simple}";
            if (tr.ResolutionScope.Kind == HandleKind.AssemblyReference) {
                var asmHandle = (AssemblyReferenceHandle)tr.ResolutionScope;
                if (!_asmRefCache.TryGetValue(asmHandle, out asm)) {
                    _asmRefCache[asmHandle] = asm = Reader.GetString(Reader.GetAssemblyReference(asmHandle).Name);
                }
            }
        }

        return _typeRefCache[handle] = (full, simple, asm);
    }

    public (string? FullName, string? SimpleName) ResolveBaseTypeName(EntityHandle baseHandle) {
        if (baseHandle.IsNil) return (null, null);
        switch (baseHandle.Kind) {
            case HandleKind.TypeDefinition:
                return GetTypeDefName((TypeDefinitionHandle)baseHandle);
            case HandleKind.TypeReference:
                var (full, simple, _) = GetTypeRefName((TypeReferenceHandle)baseHandle);
                return (full, simple);
            case HandleKind.TypeSpecification:
                try {
                    var decoded = Reader.GetTypeSpecification((TypeSpecificationHandle)baseHandle)
                        .DecodeSignature(SignatureProvider, null);
                    return decoded is { Kind: MetaTypeKind.GenericInstance, ElementType: not null }
                        ? (decoded.ElementType.FullName, decoded.ElementType.SimpleName)
                        : (decoded.FullName, decoded.SimpleName);
                } catch {
                    return (null, null);
                }
            default:
                return (null, null);
        }
    }

    private void EnsureAttrCtorsIndexed() {
        if (_attrCtorsIndexed) return;
        _attrCtorsIndexed = true;

        var targetTypeRefs = new Dictionary<TypeReferenceHandle, HashSet<EntityHandle>>();
        foreach (var trh in Reader.TypeReferences) {
            var tr = Reader.GetTypeReference(trh);
            if (MatchWellKnownAttr(tr.Namespace, tr.Name) is { } set) targetTypeRefs[trh] = set;
        }

        if (targetTypeRefs.Count > 0) {
            foreach (var mrh in Reader.MemberReferences) {
                var mr = Reader.GetMemberReference(mrh);
                if (mr.Parent.Kind == HandleKind.TypeReference &&
                    targetTypeRefs.TryGetValue((TypeReferenceHandle)mr.Parent, out var set)) {
                    set.Add(mrh);
                }
            }
        }

        if (_isBase) {
            foreach (var tdh in Reader.TypeDefinitions) {
                var td = Reader.GetTypeDefinition(tdh);
                if (MatchWellKnownAttr(td.Namespace, td.Name) is not { } set) continue;
                foreach (var mh in td.GetMethods()) {
                    if (Reader.StringComparer.Equals(Reader.GetMethodDefinition(mh).Name, ".ctor")) set.Add(mh);
                }
            }
        }
    }

    private HashSet<EntityHandle>? MatchWellKnownAttr(StringHandle ns, StringHandle name) {
        if (Reader.StringComparer.Equals(name, "FlagsAttribute") && Reader.StringComparer.Equals(ns, "System"))
            return _flagsAttrCtors;
        if (Reader.StringComparer.Equals(name, "UnsavedAttribute") && Reader.StringComparer.Equals(ns, "Verse"))
            return _unsavedAttrCtors;
        if (Reader.StringComparer.Equals(name, "LoadAliasAttribute") && Reader.StringComparer.Equals(ns, "Verse"))
            return _loadAliasAttrCtors;
        return null;
    }

    public void Dispose() => PeReader.Dispose();
}

internal sealed class MetadataSignatureProvider(LoadedModule module) : ISignatureTypeProvider<MetaTypeRef, object?> {
    private static readonly MetaTypeRef?[] PrimitiveCache = CreatePrimitiveCache();

    private static MetaTypeRef?[] CreatePrimitiveCache() {
        var cache = new MetaTypeRef?[32];
        foreach (var code in Enum.GetValues<PrimitiveTypeCode>()) {
            if ((uint)code < cache.Length) {
                var simple = code.ToString();
                cache[(int)code] = new MetaTypeRef {
                    Kind = MetaTypeKind.Primitive,
                    PrimitiveType = code,
                    FullName = "System." + simple,
                    SimpleName = simple
                };
            }
        }

        return cache;
    }

    public MetaTypeRef GetPrimitiveType(PrimitiveTypeCode typeCode) =>
        (uint)typeCode < PrimitiveCache.Length
            ? PrimitiveCache[(int)typeCode] ?? MetaTypeRef.OpaqueInstance
            : MetaTypeRef.OpaqueInstance;

    public MetaTypeRef GetTypeFromDefinition(MetadataReader reader, TypeDefinitionHandle handle, byte rawTypeKind) {
        var (full, simple) = module.GetTypeDefName(handle);
        return new MetaTypeRef { Kind = MetaTypeKind.Named, FullName = full, SimpleName = simple };
    }

    public MetaTypeRef GetTypeFromReference(MetadataReader reader, TypeReferenceHandle handle, byte rawTypeKind) {
        var (full, simple, asm) = module.GetTypeRefName(handle);
        return new MetaTypeRef { Kind = MetaTypeKind.Named, FullName = full, SimpleName = simple, AssemblyName = asm };
    }

    public MetaTypeRef GetSZArrayType(MetaTypeRef elementType) => new() {
        Kind = MetaTypeKind.Array,
        ElementType = elementType,
        FullName = elementType.FullName + "[]",
        SimpleName = elementType.SimpleName + "[]"
    };

    public MetaTypeRef GetArrayType(MetaTypeRef elementType, ArrayShape shape) => GetSZArrayType(elementType);

    public MetaTypeRef GetGenericInstantiation(MetaTypeRef genericType, ImmutableArray<MetaTypeRef> typeArguments) =>
        new() {
            Kind = MetaTypeKind.GenericInstance,
            ElementType = genericType,
            GenericArguments = [.. typeArguments],
            FullName = genericType.FullName,
            SimpleName = genericType.SimpleName
        };

    public MetaTypeRef GetByReferenceType(MetaTypeRef elementType) => elementType;
    public MetaTypeRef GetPointerType(MetaTypeRef elementType) => MetaTypeRef.OpaqueInstance;
    public MetaTypeRef GetPinnedType(MetaTypeRef elementType) => elementType;

    public MetaTypeRef GetModifiedType(MetaTypeRef modifier, MetaTypeRef unmodifiedType, bool isRequired) =>
        unmodifiedType;

    public MetaTypeRef GetFunctionPointerType(MethodSignature<MetaTypeRef> signature) => MetaTypeRef.OpaqueInstance;
    public MetaTypeRef GetGenericMethodParameter(object? genericContext, int index) => MetaTypeRef.OpaqueInstance;
    public MetaTypeRef GetGenericTypeParameter(object? genericContext, int index) => MetaTypeRef.OpaqueInstance;

    public MetaTypeRef GetTypeFromSpecification(MetadataReader reader, object? genericContext,
        TypeSpecificationHandle handle, byte rawTypeKind) =>
        reader.GetTypeSpecification(handle).DecodeSignature(this, genericContext);
}

public static class RimWorldSchemaLoader {
    private const string DefFullName = "Verse.Def";
    private const string ModMetaDataInternalFullName = "Verse.ModMetaData+ModMetaDataInternal";
    private const string PatchOperationFullName = "Verse.PatchOperation";

    // Runtime-only fields that RimWorld does not annotate with [Unsaved] because PatchOperation is never Scribe-saved.
    private static readonly HashSet<(string DeclaringFullName, string FieldName)> SkippedRuntimeFields = [
        (PatchOperationFullName, "sourceFile"),
        (PatchOperationFullName, "neverSucceeded"),
        ("Verse.PatchOperationSequence", "lastFailedOperation")
    ];

    // Exact match with Verse.GenTypes.IgnoredNamespaceNames
    private static readonly HashSet<string> IgnoredNamespaces = new(StringComparer.Ordinal) {
        "RimWorld", "Verse", "LudeonTK", "Verse.AI", "Verse.AI.Group", "Verse.Sound",
        "Verse.Grammar", "RimWorld.Planet", "RimWorld.BaseGen", "RimWorld.QuestGen", "RimWorld.SketchGen", "System"
    };

    private static readonly SchemaType SystemTypeSchema = new() {
        Name = "Type",
        FullName = "System.Type",
        Kind = SchemaTypeKind.String,
        Description = "C# type name (resolved via `GenTypes`)."
    };

    public static RimWorldLoadResult LoadWithInheritance(
        RimWorldEnvironment env,
        string? workspaceRoot,
        out DefInheritanceIndex inheritance,
        IReadOnlyList<string>? dependencyModDirs = null,
        IReadOnlyList<string>? extraModDefDirs = null,
        ImmutableArray<byte>? sharedBaseAssemblyBytes = null) {
        var schemaTask = Task.Run(() => Load(env, sharedBaseAssemblyBytes));
        try {
            inheritance = DefInheritanceIndex.Load(env, workspaceRoot, dependencyModDirs, extraModDefDirs);
        } catch {
            try {
                schemaTask.GetAwaiter().GetResult().Dispose();
            } catch {
                /* preserve primary failure */
            }

            throw;
        }

        return schemaTask.GetAwaiter().GetResult();
    }

    public static RimWorldLoadResult Load(RimWorldEnvironment env,
        ImmutableArray<byte>? sharedBaseAssemblyBytes = null) {
        var sw = Stopwatch.StartNew();
        var dependencyPaths = env.DependencyAssemblyPaths ?? [];

        var searchDirs = new[] { Path.GetDirectoryName(env.BaseAssemblyPath) }
            .Concat(dependencyPaths.Select(Path.GetDirectoryName))
            .Concat(env.ModAssemblyPaths.Select(Path.GetDirectoryName))
            .Where(d => !string.IsNullOrWhiteSpace(d) && Directory.Exists(d))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Cast<string>()
            .ToList();

        var loadedModules = new List<LoadedModule>(1 + dependencyPaths.Count + env.ModAssemblyPaths.Count);
        var ownedResources = new List<IDisposable>(1 + dependencyPaths.Count + env.ModAssemblyPaths.Count);
        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try {
            var baseFull = Path.GetFullPath(env.BaseAssemblyPath);
            seenPaths.Add(baseFull);
            var baseMod = (sharedBaseAssemblyBytes is { IsDefault: false } sharedBytes
                              ? LoadedModule.TryLoadFromBytes(sharedBytes, isMod: false, isBase: true)
                              : LoadedModule.TryLoadInMemory(env.BaseAssemblyPath, isMod: false, isBase: true))
                          ?? throw new InvalidDataException($"Assembly has no .NET metadata: {env.BaseAssemblyPath}");
            loadedModules.Add(baseMod);

            foreach (var depDll in dependencyPaths) {
                if (!seenPaths.Add(Path.GetFullPath(depDll))) continue;
                try {
                    if (LoadedModule.TryLoadInMemory(depDll, isMod: false) is { } dep) loadedModules.Add(dep);
                } catch {
                    /* ignore unreadable/non-.NET DLLs */
                }
            }

            foreach (var modDll in env.ModAssemblyPaths) {
                if (!seenPaths.Add(Path.GetFullPath(modDll))) continue;
                try {
                    if (LoadedModule.TryLoadInMemory(modDll, isMod: true) is { } mod) loadedModules.Add(mod);
                } catch {
                    /* ignore unreadable/non-.NET DLLs */
                }
            }

            ownedResources.AddRange(loadedModules);
            var index = new LazySchemaIndex(loadedModules, searchDirs, ownedResources);
            var (schema, vanillaDefs, modDefs, indexedTypes) = index.BuildRootSchema();
            sw.Stop();
            return new RimWorldLoadResult(schema, vanillaDefs, modDefs, indexedTypes, sw.Elapsed, ownedResources);
        } catch {
            foreach (var m in loadedModules) m.Dispose();
            foreach (var r in ownedResources) r.Dispose();
            throw;
        }
    }

    private sealed class LazySchemaIndex {
        private readonly Dictionary<string, TypeEntry> _typesByFullName;
        private readonly Dictionary<string, TypeEntry> _typesByXmlName;
        private readonly Dictionary<string, List<TypeEntry>> _directSubclasses;
        private readonly IReadOnlyList<string> _searchDirs;
        private readonly List<IDisposable> _ownedResources;
        private readonly Dictionary<string, LoadedModule?> _externalModules = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, TypeEntry> _externalTypesByFullName = new(StringComparer.Ordinal);
        private readonly HashSet<string> _defTypeFullNames = new(StringComparer.Ordinal);
        private readonly Dictionary<string, SchemaType> _objectCache = new(StringComparer.Ordinal);
        private readonly Dictionary<string, SchemaType> _enumCache = new(StringComparer.Ordinal);

        private readonly Dictionary<string, IReadOnlyList<SubclassCandidate>> _subclassesCache =
            new(StringComparer.Ordinal);

        private readonly Dictionary<string, bool> _customLoaderCache = new(StringComparer.Ordinal);
        private readonly Dictionary<TypeEntry, Dictionary<string, string>> _ownCtorDefaultsCache = [];

        private readonly Dictionary<TypeEntry, (ConstantTypeCode UnderlyingType, Dictionary<long, string> Map)>
            _enumValueNameCache = [];

        public LazySchemaIndex(List<LoadedModule> modules, IReadOnlyList<string> searchDirs,
            List<IDisposable> ownedResources) {
            _searchDirs = searchDirs;
            _ownedResources = ownedResources;
            var estimated = modules.Sum(m => m.Reader.TypeDefinitions.Count);
            _typesByFullName = new Dictionary<string, TypeEntry>(estimated, StringComparer.Ordinal);
            _typesByXmlName = new Dictionary<string, TypeEntry>(estimated * 2, StringComparer.OrdinalIgnoreCase);
            _directSubclasses = new Dictionary<string, List<TypeEntry>>(estimated / 4 + 64, StringComparer.Ordinal);

            foreach (var module in modules) {
                foreach (var tdh in module.Reader.TypeDefinitions) {
                    var entry = TryCreateTypeEntry(module, tdh);
                    if (entry is null) continue;

                    _typesByFullName[entry.FullName] = entry;
                    _typesByXmlName.TryAdd(entry.FullName, entry);
                    if (entry.XmlName != entry.FullName) _typesByXmlName.TryAdd(entry.XmlName, entry);

                    if (entry.BaseTypeFullName is not null and not ("System.ValueType" or "System.Enum")) {
                        if (!_directSubclasses.TryGetValue(entry.BaseTypeFullName, out var children)) {
                            _directSubclasses[entry.BaseTypeFullName] = children = [];
                        }

                        children.Add(entry);
                    }
                }
            }

            var queue = new Queue<string>();
            _defTypeFullNames.Add(DefFullName);
            queue.Enqueue(DefFullName);
            while (queue.Count > 0) {
                if (!_directSubclasses.TryGetValue(queue.Dequeue(), out var children)) continue;
                foreach (var child in children) {
                    if (_defTypeFullNames.Add(child.FullName)) queue.Enqueue(child.FullName);
                }
            }
        }

        private static TypeEntry? TryCreateTypeEntry(LoadedModule module, TypeDefinitionHandle tdh) {
            var (fullName, simpleName) = module.GetTypeDefName(tdh);
            // Skip compiler-generated types (<Module>, closures, state machines).
            if (fullName.Contains('<')) return null;

            var td = module.Reader.GetTypeDefinition(tdh);
            var ns = td.IsNested ? "" : module.GetCachedNamespace(td.Namespace);
            var xmlName = (ns.Length == 0 || IgnoredNamespaces.Contains(ns)) ? simpleName : fullName;
            var (baseFull, baseSimple) = module.ResolveBaseTypeName(td.BaseType);
            var isEnum = baseFull == "System.Enum";
            if (baseFull == "System.Object") (baseFull, baseSimple) = (null, null);
            var baseXmlName = FormatXmlName(baseFull, baseSimple);
            var attrs = td.Attributes;

            return new TypeEntry(
                module, tdh, simpleName, fullName, xmlName, baseFull, baseXmlName,
                // PatchOperation is non-abstract in RimWorld but always fails at runtime if instantiated directly.
                IsAbstract: (attrs & TypeAttributes.Abstract) != 0 || fullName == PatchOperationFullName,
                IsInterface: (attrs & TypeAttributes.Interface) != 0,
                IsEnum: isEnum,
                HasGenericParameters: td.GetGenericParameters().Count > 0);
        }

        private static string? FormatXmlName(string? fullName, string? simpleName) {
            if (fullName is null || simpleName is null) return null;
            if (fullName.Contains('+')) return simpleName;
            var dot = fullName.LastIndexOf('.');
            if (dot <= 0) return simpleName;
            var ns = fullName[..dot];
            return IgnoredNamespaces.Contains(ns) ? simpleName : fullName;
        }

        public (SchemaRegistry Schema, int VanillaDefs, int ModDefs, int IndexedTypes) BuildRootSchema() {
            var rootDefsType = new SchemaType {
                Name = "Defs",
                Kind = SchemaTypeKind.Object,
                Description = "RimWorld Defs root element.",
                AllowRepeatableChildren = true
            };

            var registry = new SchemaRegistry(ResolveByXmlName, FindConcreteSubclasses) {
                RootElementName = "Defs",
                RootType = rootDefsType,
                IgnoreUnrecognizedRoots = true
            };

            var defTypes = _defTypeFullNames
                .Select(fn => _typesByFullName.GetValueOrDefault(fn))
                .Where(e => e is { IsAbstract: false, IsInterface: false })
                .Cast<TypeEntry>()
                .OrderBy(e => e.IsMod ? 0 : 1)
                .ThenBy(e => e.XmlName, StringComparer.Ordinal)
                .ToList();

            int vanillaDefs = 0, modDefs = 0;
            foreach (var defEntry in defTypes) {
                var schemaType = GetOrCreateObjectType(defEntry);
                rootDefsType.WithField(defEntry.XmlName, schemaType, description: schemaType.Description,
                    declaringType: "Defs", isFromMod: defEntry.IsMod);
                if (defEntry.IsMod) modDefs++;
                else vanillaDefs++;
            }

            if (_typesByFullName.TryGetValue(ModMetaDataInternalFullName, out var modMetaEntry)) {
                var modMetaType = new SchemaType(target => PopulateObjectFields(target, modMetaEntry, "ModMetaData")) {
                    Name = "ModMetaData",
                    FullName = "Verse.ModMetaData",
                    AssemblyName = modMetaEntry.Module.AssemblyName,
                    Kind = SchemaTypeKind.Object,
                    Description = "RimWorld mod metadata (`About.xml`)."
                };
                registry.WithRoot("ModMetaData", modMetaType);
            }

            if (_typesByFullName.TryGetValue(PatchOperationFullName, out var patchOpEntry)) {
                var patchOpType = GetOrCreateObjectType(patchOpEntry);
                var patchRootType = new SchemaType {
                        Name = "Patch",
                        Kind = SchemaTypeKind.Object,
                        Description = "RimWorld XML patch root element.",
                        AllowRepeatableChildren = true
                    }
                    .WithField("Operation", patchOpType,
                        description: "Patch operation applied to loaded RimWorld XML.",
                        declaringType: "Patch");
                registry.WithRoot("Patch", patchRootType);
            }

            return (registry, vanillaDefs, modDefs, _typesByFullName.Count);
        }

        private IReadOnlyList<SubclassCandidate> FindConcreteSubclasses(string baseFullName) {
            if (_subclassesCache.TryGetValue(baseFullName, out var cached)) return cached;

            var results = new List<SubclassCandidate>();
            var visited = new HashSet<string>(StringComparer.Ordinal) { baseFullName };
            var queue = new Queue<string>();
            queue.Enqueue(baseFullName);

            void TryAdd(TypeEntry e) {
                if (!e.IsAbstract && !e.IsInterface && !e.HasGenericParameters) {
                    results.Add(new SubclassCandidate(e.XmlName, e.BaseTypeXmlName, e.Module.AssemblyName, e.IsMod));
                }
            }

            if (_typesByFullName.TryGetValue(baseFullName, out var self)) TryAdd(self);

            while (queue.Count > 0) {
                if (!_directSubclasses.TryGetValue(queue.Dequeue(), out var children)) continue;
                foreach (var child in children) {
                    if (!visited.Add(child.FullName)) continue;
                    queue.Enqueue(child.FullName);
                    TryAdd(child);
                }
            }

            results.Sort((a, b) => {
                var modCmp = (a.IsFromMod ? 0 : 1).CompareTo(b.IsFromMod ? 0 : 1);
                return modCmp != 0 ? modCmp : string.CompareOrdinal(a.XmlName, b.XmlName);
            });
            return _subclassesCache[baseFullName] = results;
        }

        private SchemaType? ResolveByXmlName(string name) =>
            _typesByXmlName.TryGetValue(name, out var entry)
                ? (entry.IsEnum ? GetOrCreateEnumType(entry) : GetOrCreateObjectType(entry))
                : null;

        private TypeEntry? ResolveByFullName(string fullName) =>
            _typesByFullName.GetValueOrDefault(fullName) ?? _externalTypesByFullName.GetValueOrDefault(fullName);

        private TypeEntry? ResolveTypeRef(MetaTypeRef typeRef) {
            if (ResolveByFullName(typeRef.FullName) is { } found) return found;
            if (!string.IsNullOrWhiteSpace(typeRef.AssemblyName) && TryLoadExternalModule(typeRef.AssemblyName)) {
                return _externalTypesByFullName.GetValueOrDefault(typeRef.FullName);
            }

            return null;
        }

        private bool TryLoadExternalModule(string assemblyName) {
            if (_externalModules.TryGetValue(assemblyName, out var existing)) return existing is not null;

            LoadedModule? loaded = null;
            foreach (var dir in _searchDirs) {
                var candidate = Path.Combine(dir, assemblyName + ".dll");
                if (!File.Exists(candidate)) continue;
                try {
                    loaded = LoadedModule.TryLoadInMemory(candidate, isMod: false);
                    if (loaded is not null) break;
                } catch {
                    /* ignore unreadable DLL */
                }
            }

            _externalModules[assemblyName] = loaded;
            if (loaded is null) return false;

            _ownedResources.Add(loaded);
            foreach (var tdh in loaded.Reader.TypeDefinitions) {
                if (TryCreateTypeEntry(loaded, tdh) is { } entry) {
                    _externalTypesByFullName.TryAdd(entry.FullName, entry);
                }
            }

            return true;
        }

        private SchemaType GetOrCreateObjectType(TypeEntry entry) {
            if (_objectCache.TryGetValue(entry.FullName, out var cached)) return cached;

            var schemaType = HasCustomLoader(entry)
                ? new SchemaType {
                    Name = entry.XmlName,
                    FullName = entry.FullName,
                    BaseTypeName = entry.BaseTypeXmlName,
                    AssemblyName = entry.Module.AssemblyName,
                    Kind = SchemaTypeKind.Opaque,
                    Description = "Uses custom XML loader (`LoadDataFromXmlCustom`)."
                }
                : new SchemaType(target => PopulateObjectFields(target, entry)) {
                    Name = entry.XmlName,
                    FullName = entry.FullName,
                    BaseTypeName = entry.BaseTypeXmlName,
                    AssemblyName = entry.Module.AssemblyName,
                    Kind = SchemaTypeKind.Object,
                    RequiresClassAttribute = entry.FullName == PatchOperationFullName
                };

            return _objectCache[entry.FullName] = schemaType;
        }

        private void PopulateObjectFields(SchemaType schemaType, TypeEntry entry,
            string? declaringNameOverride = null) {
            var chain = new List<TypeEntry>(8);
            for (var cur = entry; cur is not null && chain.Count < 64;) {
                chain.Add(cur);
                cur = cur.BaseTypeFullName is not null ? ResolveByFullName(cur.BaseTypeFullName) : null;
            }

            var ctorDefaults = new Dictionary<string, string>(StringComparer.Ordinal);
            var fieldsByName =
                new Dictionary<string, (LoadedModule Module, FieldDefinitionHandle Handle, TypeEntry Declaring)>(
                    StringComparer.Ordinal);

            for (var i = chain.Count - 1; i >= 0; i--) {
                var current = chain[i];
                foreach (var (k, v) in GetOrExtractOwnCtorDefaults(current)) ctorDefaults[k] = v;

                var module = current.Module;
                var reader = module.Reader;
                foreach (var fh in reader.GetTypeDefinition(current.Handle).GetFields()) {
                    var fd = reader.GetFieldDefinition(fh);
                    if ((fd.Attributes & (FieldAttributes.Static | FieldAttributes.Literal)) != 0) continue;

                    var fieldName = reader.GetString(fd.Name);
                    if (fieldName.Contains('<') || fieldName.Contains('>') ||
                        SkippedRuntimeFields.Contains((current.FullName, fieldName)) ||
                        ShouldSkipField(module, fd)) continue;

                    fieldsByName[fieldName] = (module, fh, current);
                }
            }

            foreach (var (fieldName, (module, fh, declaring)) in fieldsByName) {
                var fd = module.Reader.GetFieldDefinition(fh);
                var fieldMetaType = fd.DecodeSignature(module.SignatureProvider, null);
                var fieldSchemaType = ConvertFieldType(fieldMetaType);
                var defaultVal = ResolveFieldDefault(fieldName, fieldMetaType, fieldSchemaType, ctorDefaults);
                var declaringType = declaringNameOverride is not null && ReferenceEquals(declaring, entry)
                    ? declaringNameOverride
                    : declaring.Name;

                var field = new SchemaField(
                    fieldName, fieldSchemaType, defaultVal, Description: null,
                    DeclaringType: declaringType, IsFromMod: declaring.IsMod);
                schemaType.Fields[fieldName] = field;

                if (module.LoadAliasAttrCtors.Count > 0) AddLoadAliases(module, fd, schemaType, field);
            }
        }

        private Dictionary<string, string> GetOrExtractOwnCtorDefaults(TypeEntry entry) {
            if (_ownCtorDefaultsCache.TryGetValue(entry, out var cached)) return cached;
            var own = new Dictionary<string, string>(StringComparer.Ordinal);
            CtorDefaultExtractor.ExtractOwnDefaults(
                entry.Module, entry.Module.Reader.GetTypeDefinition(entry.Handle), ResolveTypeRef, FormatEnumValue,
                own);
            return _ownCtorDefaultsCache[entry] = own;
        }

        private static bool ShouldSkipField(LoadedModule module, FieldDefinition fd) {
            if (module.UnsavedAttrCtors.Count == 0) return false;
            var reader = module.Reader;
            foreach (var cah in fd.GetCustomAttributes()) {
                var ca = reader.GetCustomAttribute(cah);
                if (!module.UnsavedAttrCtors.Contains(ca.Constructor)) continue;
                // [Unsaved(true)] sets allowLoading = true
                var blob = reader.GetBlobReader(ca.Value);
                if (blob.Length < 3 || blob.ReadUInt16() != 0x0001 || blob.ReadByte() != 1) return true;
            }

            return false;
        }

        private static void AddLoadAliases(LoadedModule module, FieldDefinition fd, SchemaType schemaType,
            SchemaField field) {
            var reader = module.Reader;
            foreach (var cah in fd.GetCustomAttributes()) {
                var ca = reader.GetCustomAttribute(cah);
                if (!module.LoadAliasAttrCtors.Contains(ca.Constructor)) continue;
                var blob = reader.GetBlobReader(ca.Value);
                if (blob.Length >= 3 && blob.ReadUInt16() == 0x0001 &&
                    blob.ReadSerializedString() is { } alias && !string.IsNullOrWhiteSpace(alias)) {
                    schemaType.Aliases.TryAdd(alias, field);
                }
            }
        }

        private SchemaType ConvertFieldType(MetaTypeRef typeRef) {
            if (typeRef.IsNullable) return ConvertFieldType(typeRef.GenericArguments![0]);
            if (typeRef.Kind == MetaTypeKind.Array && typeRef.ElementType is not null) {
                return SchemaType.ListOf(ConvertFieldType(typeRef.ElementType));
            }

            if (typeRef is { Kind: MetaTypeKind.GenericInstance, ElementType: not null, GenericArguments: not null }) {
                var elemFull = typeRef.ElementType.FullName;
                if (elemFull is "System.Collections.Generic.List`1" or "System.Collections.Generic.HashSet`1"
                        or "System.Collections.Generic.IList`1" or "System.Collections.Generic.IEnumerable`1" &&
                    typeRef.GenericArguments.Length == 1) {
                    return SchemaType.ListOf(ConvertFieldType(typeRef.GenericArguments[0]));
                }

                if (elemFull is "System.Collections.Generic.Dictionary`2"
                    or "System.Collections.Generic.IDictionary`2") {
                    return SchemaType.Opaque(FormatGenericName(typeRef), "Dictionary element.");
                }
            }

            if (typeRef.Kind == MetaTypeKind.Primitive) {
                return typeRef.PrimitiveType switch {
                    PrimitiveTypeCode.String => SchemaType.String,
                    PrimitiveTypeCode.Boolean => SchemaType.Bool,
                    PrimitiveTypeCode.SByte or PrimitiveTypeCode.Byte or PrimitiveTypeCode.Int16
                        or PrimitiveTypeCode.UInt16
                        or PrimitiveTypeCode.Int32 or PrimitiveTypeCode.UInt32 or PrimitiveTypeCode.Int64
                        or PrimitiveTypeCode.UInt64 => SchemaType.Int,
                    PrimitiveTypeCode.Single or PrimitiveTypeCode.Double => SchemaType.Float,
                    _ => SchemaType.Opaque(typeRef.SimpleName)
                };
            }

            var fullName = typeRef.FullName;
            if (fullName is "Verse.TaggedString" or "System.String") return SchemaType.String;
            if (fullName == "System.Type") return SystemTypeSchema;
            if (fullName == "System.Decimal") return SchemaType.Float;
            if (fullName.StartsWith("UnityEngine.", StringComparison.Ordinal) ||
                fullName.StartsWith("System.", StringComparison.Ordinal)) {
                return SchemaType.Opaque(typeRef.SimpleName);
            }

            var resolved = ResolveTypeRef(typeRef);
            if (resolved is null) return SchemaType.Opaque(typeRef.SimpleName);
            if (resolved.IsEnum) return GetOrCreateEnumType(resolved);
            if (_defTypeFullNames.Contains(resolved.FullName))
                return SchemaType.DefRef(resolved.XmlName, resolved.FullName);
            if (resolved.IsInterface || resolved.HasGenericParameters || IsParseHelperScalar(resolved.FullName)) {
                return SchemaType.Opaque(
                    typeRef.Kind == MetaTypeKind.GenericInstance ? FormatGenericName(typeRef) : resolved.Name);
            }

            return GetOrCreateObjectType(resolved);
        }

        private SchemaType GetOrCreateEnumType(TypeEntry enumEntry) {
            if (_enumCache.TryGetValue(enumEntry.FullName, out var cached)) return cached;

            var module = enumEntry.Module;
            var reader = module.Reader;
            var td = reader.GetTypeDefinition(enumEntry.Handle);

            var values = new List<string>();
            foreach (var fh in td.GetFields()) {
                var fd = reader.GetFieldDefinition(fh);
                if (IsEnumConstant(fd.Attributes)) values.Add(reader.GetString(fd.Name));
            }

            var isFlags = module.FlagsAttrCtors.Count > 0 &&
                          td.GetCustomAttributes().Any(cah =>
                              module.FlagsAttrCtors.Contains(reader.GetCustomAttribute(cah).Constructor));

            return _enumCache[enumEntry.FullName] = new SchemaType {
                Name = enumEntry.Name,
                FullName = enumEntry.FullName,
                Kind = SchemaTypeKind.Enum,
                EnumValues = values.ToArray(),
                IsFlagsEnum = isFlags
            };
        }

        private string? FormatEnumValue(TypeEntry enumEntry, long rawValue) {
            if (!_enumValueNameCache.TryGetValue(enumEntry, out var cached)) {
                var map = new Dictionary<long, string>();
                var underlying = ConstantTypeCode.Int32;
                var reader = enumEntry.Module.Reader;
                foreach (var fh in reader.GetTypeDefinition(enumEntry.Handle).GetFields()) {
                    var fd = reader.GetFieldDefinition(fh);
                    if (!IsEnumConstant(fd.Attributes)) continue;
                    var ch = fd.GetDefaultValue();
                    if (ch.IsNil) continue;

                    var constant = reader.GetConstant(ch);
                    underlying = constant.TypeCode;
                    var blob = reader.GetBlobReader(constant.Value);
                    if (TryReadConstantInt64(constant.TypeCode, ref blob) is { } val) {
                        map.TryAdd(val, reader.GetString(fd.Name));
                    }
                }

                _enumValueNameCache[enumEntry] = cached = (underlying, map);
            }

            var normalized = cached.UnderlyingType switch {
                ConstantTypeCode.Byte => unchecked((byte)rawValue),
                ConstantTypeCode.UInt16 => unchecked((ushort)rawValue),
                ConstantTypeCode.UInt32 => unchecked((uint)rawValue),
                _ => rawValue
            };
            return cached.Map.GetValueOrDefault(normalized);
        }

        private static bool IsEnumConstant(FieldAttributes attrs) =>
            (attrs & (FieldAttributes.Static | FieldAttributes.HasDefault)) ==
            (FieldAttributes.Static | FieldAttributes.HasDefault);

        private static long? TryReadConstantInt64(ConstantTypeCode typeCode, ref BlobReader blob) => typeCode switch {
            ConstantTypeCode.SByte => blob.ReadSByte(),
            ConstantTypeCode.Byte => blob.ReadByte(),
            ConstantTypeCode.Int16 => blob.ReadInt16(),
            ConstantTypeCode.UInt16 => blob.ReadUInt16(),
            ConstantTypeCode.Int32 => blob.ReadInt32(),
            ConstantTypeCode.UInt32 => blob.ReadUInt32(),
            ConstantTypeCode.Int64 => blob.ReadInt64(),
            ConstantTypeCode.UInt64 => unchecked((long)blob.ReadUInt64()),
            _ => null
        };

        private string? ResolveFieldDefault(string fieldName, MetaTypeRef fieldMetaType, SchemaType fieldSchemaType,
            Dictionary<string, string> ctorDefaults) {
            if (fieldSchemaType.Kind is not (SchemaTypeKind.Int or SchemaTypeKind.Float or SchemaTypeKind.Bool
                or SchemaTypeKind.Enum or SchemaTypeKind.String)) {
                return null;
            }

            // Suppress empty-string defaults only after hierarchy merge so a subclass setting "" clears a non-empty base default.
            if (ctorDefaults.TryGetValue(fieldName, out var explicitDefault)) {
                return string.IsNullOrEmpty(explicitDefault) ? null : explicitDefault;
            }

            return fieldSchemaType.Kind != SchemaTypeKind.String
                ? CtorDefaultExtractor.GetClrDefault(fieldMetaType, ResolveTypeRef, FormatEnumValue)
                : null;
        }

        private bool HasCustomLoader(TypeEntry entry, int depth = 0) {
            if (_customLoaderCache.TryGetValue(entry.FullName, out var cached)) return cached;
            if (depth >= 64) return false;

            var reader = entry.Module.Reader;
            var result = reader.GetTypeDefinition(entry.Handle).GetMethods()
                .Any(mh => reader.StringComparer.Equals(reader.GetMethodDefinition(mh).Name, "LoadDataFromXmlCustom"));

            if (!result && entry.BaseTypeFullName is not null &&
                ResolveByFullName(entry.BaseTypeFullName) is { } baseEntry) {
                result = HasCustomLoader(baseEntry, depth + 1);
            }

            return _customLoaderCache[entry.FullName] = result;
        }

        private static bool IsParseHelperScalar(string fullName) => fullName is
            "Verse.IntVec2" or "Verse.IntVec3" or "Verse.Rot4" or "Verse.CellRect" or
            "Verse.FloatRange" or "Verse.IntRange" or "Verse.ColorInt" or "Verse.CurvePoint" or
            "Verse.NameTriple" or "RimWorld.QualityRange" or "Verse.SimpleCurve";

        private static string FormatGenericName(MetaTypeRef git) {
            var baseName = git.ElementType?.SimpleName ?? git.SimpleName;
            var tick = baseName.IndexOf('`');
            if (tick >= 0) baseName = baseName[..tick];
            var args = git.GenericArguments is not null
                ? string.Join(", ", git.GenericArguments.Select(a =>
                    a.Kind == MetaTypeKind.GenericInstance ? FormatGenericName(a) : a.SimpleName))
                : "";
            return $"{baseName}<{args}>";
        }
    }
}