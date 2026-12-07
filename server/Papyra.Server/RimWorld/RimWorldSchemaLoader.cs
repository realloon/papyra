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
        foreach (var resource in ownedResources) {
            resource.Dispose();
        }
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

    public static MetaTypeRef OpaqueInstance { get; } = new() {
        Kind = MetaTypeKind.Opaque,
        FullName = "System.Object",
        SimpleName = "Object"
    };
}

internal sealed class TypeEntry {
    public required LoadedModule Module { get; init; }
    public required TypeDefinitionHandle Handle { get; init; }
    public required string Name { get; init; }
    public required string Namespace { get; init; }
    public required string FullName { get; init; }
    public required string XmlName { get; init; }
    public required string? BaseTypeFullName { get; init; }
    public required string? BaseTypeSimpleName { get; init; }
    public required bool IsAbstract { get; init; }
    public required bool IsInterface { get; init; }
    public required bool IsEnum { get; init; }
    public required bool HasGenericParameters { get; init; }
    public bool IsMod => Module.IsMod;
}

internal sealed class LoadedModule : IDisposable {
    public PEReader PeReader { get; }
    public MetadataReader Reader { get; }
    public string AssemblyName { get; }
    public bool IsMod { get; }
    public MetadataSignatureProvider SignatureProvider { get; }

    public HashSet<EntityHandle> CompilerGeneratedAttrCtors { get; }
    public HashSet<EntityHandle> FlagsAttrCtors { get; }
    public HashSet<EntityHandle> UnsavedAttrCtors { get; }
    public HashSet<EntityHandle> LoadAliasAttrCtors { get; }

    private readonly Dictionary<StringHandle, string> _namespaceCache = new();
    private readonly Dictionary<AssemblyReferenceHandle, string> _asmRefNameCache = new();
    private readonly Dictionary<TypeReferenceHandle, (string FullName, string SimpleName, string? AssemblyName)> _typeRefCache = new();
    private readonly Dictionary<TypeDefinitionHandle, (string FullName, string SimpleName)> _typeDefNameCache = new();

    private LoadedModule(PEReader peReader, MetadataReader reader, bool isMod) {
        PeReader = peReader;
        Reader = reader;
        IsMod = isMod;
        AssemblyName = reader.IsAssembly
            ? reader.GetString(reader.GetAssemblyDefinition().Name)
            : "";
        SignatureProvider = new MetadataSignatureProvider(this);

        CompilerGeneratedAttrCtors = [];
        FlagsAttrCtors = [];
        UnsavedAttrCtors = [];
        LoadAliasAttrCtors = [];

        IndexWellKnownAttributeCtors();
    }

    public static LoadedModule? TryLoadInMemory(string path, bool isMod) {
        var bytes = File.ReadAllBytes(path);
        var peReader = new PEReader(ImmutableCollectionsMarshal.AsImmutableArray(bytes));
        if (!peReader.HasMetadata) {
            peReader.Dispose();
            return null;
        }

        var reader = peReader.GetMetadataReader();
        return new LoadedModule(peReader, reader, isMod);
    }

    public string GetCachedNamespace(StringHandle handle) {
        if (handle.IsNil) return "";
        if (_namespaceCache.TryGetValue(handle, out var cached)) {
            return cached;
        }

        var ns = Reader.GetString(handle);
        _namespaceCache[handle] = ns;
        return ns;
    }

    public (string FullName, string SimpleName) GetTypeDefName(TypeDefinitionHandle handle) {
        if (_typeDefNameCache.TryGetValue(handle, out var cached)) {
            return cached;
        }

        var td = Reader.GetTypeDefinition(handle);
        var simpleName = Reader.GetString(td.Name);
        string fullName;
        if (td.IsNested) {
            var (declFull, _) = GetTypeDefName(td.GetDeclaringType());
            fullName = $"{declFull}+{simpleName}";
        } else {
            var ns = GetCachedNamespace(td.Namespace);
            fullName = ns.Length == 0 ? simpleName : $"{ns}.{simpleName}";
        }

        var res = (fullName, simpleName);
        _typeDefNameCache[handle] = res;
        return res;
    }

    public string GetCachedAssemblyRefName(AssemblyReferenceHandle handle) {
        if (_asmRefNameCache.TryGetValue(handle, out var cached)) {
            return cached;
        }

        var name = Reader.GetString(Reader.GetAssemblyReference(handle).Name);
        _asmRefNameCache[handle] = name;
        return name;
    }

    public (string FullName, string SimpleName, string? AssemblyName) GetTypeRefName(TypeReferenceHandle handle) {
        if (_typeRefCache.TryGetValue(handle, out var cached)) {
            return cached;
        }

        var tr = Reader.GetTypeReference(handle);
        var simpleName = Reader.GetString(tr.Name);
        string fullName;
        string? asmName = null;
        if (tr.ResolutionScope.Kind == HandleKind.TypeReference) {
            var (declFull, _, declAsm) = GetTypeRefName((TypeReferenceHandle)tr.ResolutionScope);
            fullName = $"{declFull}+{simpleName}";
            asmName = declAsm;
        } else {
            var ns = GetCachedNamespace(tr.Namespace);
            fullName = ns.Length == 0 ? simpleName : $"{ns}.{simpleName}";
            if (tr.ResolutionScope.Kind == HandleKind.AssemblyReference) {
                asmName = GetCachedAssemblyRefName((AssemblyReferenceHandle)tr.ResolutionScope);
            }
        }

        var res = (fullName, simpleName, asmName);
        _typeRefCache[handle] = res;
        return res;
    }

    public (string? FullName, string? SimpleName) ResolveBaseTypeName(EntityHandle baseHandle) {
        if (baseHandle.IsNil) return (null, null);

        switch (baseHandle.Kind) {
            case HandleKind.TypeDefinition: {
                var (full, simple) = GetTypeDefName((TypeDefinitionHandle)baseHandle);
                return (full, simple);
            }
            case HandleKind.TypeReference: {
                var (full, simple, _) = GetTypeRefName((TypeReferenceHandle)baseHandle);
                return (full, simple);
            }
            case HandleKind.TypeSpecification: {
                try {
                    var ts = Reader.GetTypeSpecification((TypeSpecificationHandle)baseHandle);
                    var decoded = ts.DecodeSignature(SignatureProvider, null);
                    if (decoded.Kind == MetaTypeKind.GenericInstance && decoded.ElementType is not null) {
                        return (decoded.ElementType.FullName, decoded.ElementType.SimpleName);
                    }
                    return (decoded.FullName, decoded.SimpleName);
                } catch {
                    return (null, null);
                }
            }
            default:
                return (null, null);
        }
    }

    public HashSet<TypeDefinitionHandle> CollectCompilerGeneratedTypeHandles() {
        var result = new HashSet<TypeDefinitionHandle>();
        if (CompilerGeneratedAttrCtors.Count == 0) return result;

        foreach (var cah in Reader.CustomAttributes) {
            var ca = Reader.GetCustomAttribute(cah);
            if (ca.Parent.Kind == HandleKind.TypeDefinition &&
                CompilerGeneratedAttrCtors.Contains(ca.Constructor)) {
                result.Add((TypeDefinitionHandle)ca.Parent);
            }
        }

        return result;
    }

    private void IndexWellKnownAttributeCtors() {
        // 1. Check TypeRefs for external attributes (CompilerGeneratedAttribute, FlagsAttribute, and Verse.* in mod DLLs)
        var targetTypeRefs = new Dictionary<TypeReferenceHandle, HashSet<EntityHandle>>();
        foreach (var trh in Reader.TypeReferences) {
            var tr = Reader.GetTypeReference(trh);
            var targetSet = MatchWellKnownAttribute(tr.Namespace, tr.Name);
            if (targetSet is not null) {
                targetTypeRefs[trh] = targetSet;
            }
        }

        if (targetTypeRefs.Count > 0) {
            foreach (var mrh in Reader.MemberReferences) {
                var mr = Reader.GetMemberReference(mrh);
                if (mr.Parent.Kind == HandleKind.TypeReference &&
                    targetTypeRefs.TryGetValue((TypeReferenceHandle)mr.Parent, out var targetSet)) {
                    targetSet.Add(mrh);
                }
            }
        }

        // 2. Check TypeDefs for in-assembly attributes (only Assembly-CSharp defines Verse.UnsavedAttribute / Verse.LoadAliasAttribute)
        if (!IsMod) {
            foreach (var tdh in Reader.TypeDefinitions) {
                var td = Reader.GetTypeDefinition(tdh);
                var targetSet = MatchWellKnownAttribute(td.Namespace, td.Name);
                if (targetSet is null) continue;

                foreach (var mh in td.GetMethods()) {
                    var m = Reader.GetMethodDefinition(mh);
                    if (Reader.StringComparer.Equals(m.Name, ".ctor")) {
                        targetSet.Add(mh);
                    }
                }
            }
        }
    }

    private HashSet<EntityHandle>? MatchWellKnownAttribute(StringHandle ns, StringHandle name) {
        if (Reader.StringComparer.Equals(name, "CompilerGeneratedAttribute") &&
            Reader.StringComparer.Equals(ns, "System.Runtime.CompilerServices")) {
            return CompilerGeneratedAttrCtors;
        }
        if (Reader.StringComparer.Equals(name, "FlagsAttribute") &&
            Reader.StringComparer.Equals(ns, "System")) {
            return FlagsAttrCtors;
        }
        if (Reader.StringComparer.Equals(name, "UnsavedAttribute") &&
            Reader.StringComparer.Equals(ns, "Verse")) {
            return UnsavedAttrCtors;
        }
        if (Reader.StringComparer.Equals(name, "LoadAliasAttribute") &&
            Reader.StringComparer.Equals(ns, "Verse")) {
            return LoadAliasAttrCtors;
        }
        return null;
    }

    public void Dispose() {
        PeReader.Dispose();
    }
}

internal sealed class MetadataSignatureProvider(LoadedModule module) : ISignatureTypeProvider<MetaTypeRef, object?> {
    private static readonly Dictionary<PrimitiveTypeCode, MetaTypeRef> PrimitiveCache = new() {
        [PrimitiveTypeCode.Boolean] = MakePrimitive(PrimitiveTypeCode.Boolean, "System.Boolean", "Boolean"),
        [PrimitiveTypeCode.Char] = MakePrimitive(PrimitiveTypeCode.Char, "System.Char", "Char"),
        [PrimitiveTypeCode.SByte] = MakePrimitive(PrimitiveTypeCode.SByte, "System.SByte", "SByte"),
        [PrimitiveTypeCode.Byte] = MakePrimitive(PrimitiveTypeCode.Byte, "System.Byte", "Byte"),
        [PrimitiveTypeCode.Int16] = MakePrimitive(PrimitiveTypeCode.Int16, "System.Int16", "Int16"),
        [PrimitiveTypeCode.UInt16] = MakePrimitive(PrimitiveTypeCode.UInt16, "System.UInt16", "UInt16"),
        [PrimitiveTypeCode.Int32] = MakePrimitive(PrimitiveTypeCode.Int32, "System.Int32", "Int32"),
        [PrimitiveTypeCode.UInt32] = MakePrimitive(PrimitiveTypeCode.UInt32, "System.UInt32", "UInt32"),
        [PrimitiveTypeCode.Int64] = MakePrimitive(PrimitiveTypeCode.Int64, "System.Int64", "Int64"),
        [PrimitiveTypeCode.UInt64] = MakePrimitive(PrimitiveTypeCode.UInt64, "System.UInt64", "UInt64"),
        [PrimitiveTypeCode.Single] = MakePrimitive(PrimitiveTypeCode.Single, "System.Single", "Single"),
        [PrimitiveTypeCode.Double] = MakePrimitive(PrimitiveTypeCode.Double, "System.Double", "Double"),
        [PrimitiveTypeCode.String] = MakePrimitive(PrimitiveTypeCode.String, "System.String", "String"),
        [PrimitiveTypeCode.Object] = MakePrimitive(PrimitiveTypeCode.Object, "System.Object", "Object"),
        [PrimitiveTypeCode.Void] = MakePrimitive(PrimitiveTypeCode.Void, "System.Void", "Void"),
        [PrimitiveTypeCode.IntPtr] = MakePrimitive(PrimitiveTypeCode.IntPtr, "System.IntPtr", "IntPtr"),
        [PrimitiveTypeCode.UIntPtr] = MakePrimitive(PrimitiveTypeCode.UIntPtr, "System.UIntPtr", "UIntPtr"),
        [PrimitiveTypeCode.TypedReference] = MakePrimitive(PrimitiveTypeCode.TypedReference, "System.TypedReference", "TypedReference")
    };

    private static MetaTypeRef MakePrimitive(PrimitiveTypeCode code, string fullName, string simpleName) => new() {
        Kind = MetaTypeKind.Primitive,
        PrimitiveType = code,
        FullName = fullName,
        SimpleName = simpleName
    };

    public MetaTypeRef GetPrimitiveType(PrimitiveTypeCode typeCode) =>
        PrimitiveCache.TryGetValue(typeCode, out var cached) ? cached : MetaTypeRef.OpaqueInstance;

    public MetaTypeRef GetTypeFromDefinition(MetadataReader reader, TypeDefinitionHandle handle, byte rawTypeKind) {
        var (full, simple) = module.GetTypeDefName(handle);
        return new MetaTypeRef { Kind = MetaTypeKind.Named, FullName = full, SimpleName = simple };
    }

    public MetaTypeRef GetTypeFromReference(MetadataReader reader, TypeReferenceHandle handle, byte rawTypeKind) {
        var (full, simple, asmName) = module.GetTypeRefName(handle);
        return new MetaTypeRef { Kind = MetaTypeKind.Named, FullName = full, SimpleName = simple, AssemblyName = asmName };
    }

    public MetaTypeRef GetSZArrayType(MetaTypeRef elementType) => new() {
        Kind = MetaTypeKind.Array,
        ElementType = elementType,
        FullName = elementType.FullName + "[]",
        SimpleName = elementType.SimpleName + "[]"
    };

    public MetaTypeRef GetArrayType(MetaTypeRef elementType, ArrayShape shape) =>
        GetSZArrayType(elementType);

    public MetaTypeRef GetGenericInstantiation(MetaTypeRef genericType, ImmutableArray<MetaTypeRef> typeArguments) => new() {
        Kind = MetaTypeKind.GenericInstance,
        ElementType = genericType,
        GenericArguments = [.. typeArguments],
        FullName = genericType.FullName,
        SimpleName = genericType.SimpleName
    };

    public MetaTypeRef GetByReferenceType(MetaTypeRef elementType) => elementType;
    public MetaTypeRef GetPointerType(MetaTypeRef elementType) => MetaTypeRef.OpaqueInstance;
    public MetaTypeRef GetPinnedType(MetaTypeRef elementType) => elementType;
    public MetaTypeRef GetModifiedType(MetaTypeRef modifier, MetaTypeRef unmodifiedType, bool isRequired) => unmodifiedType;
    public MetaTypeRef GetFunctionPointerType(MethodSignature<MetaTypeRef> signature) => MetaTypeRef.OpaqueInstance;
    public MetaTypeRef GetGenericMethodParameter(object? genericContext, int index) => MetaTypeRef.OpaqueInstance;
    public MetaTypeRef GetGenericTypeParameter(object? genericContext, int index) => MetaTypeRef.OpaqueInstance;

    public MetaTypeRef GetTypeFromSpecification(MetadataReader reader, object? genericContext, TypeSpecificationHandle handle, byte rawTypeKind) {
        var ts = reader.GetTypeSpecification(handle);
        return ts.DecodeSignature(this, genericContext);
    }
}

public static class RimWorldSchemaLoader {
    private const string DefFullName = "Verse.Def";

    // Exact match with Verse.GenTypes.IgnoredNamespaceNames
    private static readonly HashSet<string> IgnoredNamespaces = new(StringComparer.Ordinal) {
        "RimWorld",
        "Verse",
        "LudeonTK",
        "Verse.AI",
        "Verse.AI.Group",
        "Verse.Sound",
        "Verse.Grammar",
        "RimWorld.Planet",
        "RimWorld.BaseGen",
        "RimWorld.QuestGen",
        "RimWorld.SketchGen",
        "System"
    };

    private static readonly SchemaType SystemTypeSchema = new() {
        Name = "Type",
        FullName = "System.Type",
        Kind = SchemaTypeKind.String,
        Description = "C# type name (resolved via `GenTypes`)."
    };

    public static RimWorldLoadResult Load(RimWorldEnvironment env) {
        var sw = Stopwatch.StartNew();

        var searchDirs = new List<string>();
        var seenDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void AddSearchDir(string? dir) {
            if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir) && seenDirs.Add(dir)) {
                searchDirs.Add(dir);
            }
        }
        AddSearchDir(Path.GetDirectoryName(env.BaseAssemblyPath));
        foreach (var modDll in env.ModAssemblyPaths) {
            AddSearchDir(Path.GetDirectoryName(modDll));
        }

        var ownedResources = new List<IDisposable>(1 + env.ModAssemblyPaths.Count);
        var loadedModules = new List<LoadedModule>(1 + env.ModAssemblyPaths.Count);
        try {
            var baseMod = LoadedModule.TryLoadInMemory(env.BaseAssemblyPath, isMod: false)
                ?? throw new InvalidDataException($"Assembly has no .NET metadata: {env.BaseAssemblyPath}");
            loadedModules.Add(baseMod);
            ownedResources.Add(baseMod);

            foreach (var modDll in env.ModAssemblyPaths) {
                try {
                    var mod = LoadedModule.TryLoadInMemory(modDll, isMod: true);
                    if (mod is not null) {
                        loadedModules.Add(mod);
                        ownedResources.Add(mod);
                    }
                } catch {
                    // Ignore unreadable/non-.NET DLLs in Assemblies/
                }
            }

            var index = new LazySchemaIndex(loadedModules, searchDirs, ownedResources);
            var (schema, vanillaDefs, modDefs, indexedTypes) = index.BuildRootSchema();
            sw.Stop();

            return new RimWorldLoadResult(schema, vanillaDefs, modDefs, indexedTypes, sw.Elapsed, ownedResources);
        } catch {
            foreach (var resource in ownedResources) {
                resource.Dispose();
            }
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
        private readonly Dictionary<string, IReadOnlyList<SubclassCandidate>> _subclassesCache = new(StringComparer.Ordinal);
        private readonly Dictionary<string, bool> _customLoaderCache = new(StringComparer.Ordinal);
        private readonly Dictionary<TypeEntry, Dictionary<string, string>> _ownCtorDefaultsCache = new();
        private readonly Dictionary<TypeEntry, (ConstantTypeCode UnderlyingType, Dictionary<long, string> Map)> _enumValueNameCache = new();

        public LazySchemaIndex(
            List<LoadedModule> modules,
            IReadOnlyList<string> searchDirs,
            List<IDisposable> ownedResources) {
            _searchDirs = searchDirs;
            _ownedResources = ownedResources;
            var estimatedTypes = 0;
            foreach (var m in modules) {
                estimatedTypes += m.Reader.TypeDefinitions.Count;
            }

            _typesByFullName = new Dictionary<string, TypeEntry>(estimatedTypes, StringComparer.Ordinal);
            _typesByXmlName = new Dictionary<string, TypeEntry>(estimatedTypes * 2, StringComparer.OrdinalIgnoreCase);
            _directSubclasses = new Dictionary<string, List<TypeEntry>>(estimatedTypes / 4 + 64, StringComparer.Ordinal);

            foreach (var module in modules) {
                var reader = module.Reader;
                var compilerGenerated = module.CollectCompilerGeneratedTypeHandles();

                foreach (var tdh in reader.TypeDefinitions) {
                    if (compilerGenerated.Contains(tdh)) continue;

                    var td = reader.GetTypeDefinition(tdh);
                    var (fullName, simpleName) = module.GetTypeDefName(tdh);
                    if (simpleName.Length > 0 && simpleName[0] == '<') continue;

                    // Skip types nested inside compiler-generated types (matches Cecil Flatten + ShouldSkipType)
                    if (td.IsNested && HasSkippedDeclaringType(reader, td, compilerGenerated)) {
                        continue;
                    }

                    var ns = td.IsNested ? "" : module.GetCachedNamespace(td.Namespace);
                    var xmlName = (ns.Length == 0 || IgnoredNamespaces.Contains(ns))
                        ? simpleName
                        : fullName;

                    var (baseFull, baseSimple) = module.ResolveBaseTypeName(td.BaseType);
                    var attrs = td.Attributes;

                    var entry = new TypeEntry {
                        Module = module,
                        Handle = tdh,
                        Name = simpleName,
                        Namespace = ns,
                        FullName = fullName,
                        XmlName = xmlName,
                        BaseTypeFullName = baseFull,
                        BaseTypeSimpleName = baseSimple,
                        IsAbstract = (attrs & TypeAttributes.Abstract) != 0,
                        IsInterface = (attrs & TypeAttributes.Interface) != 0,
                        IsEnum = baseFull == "System.Enum",
                        HasGenericParameters = td.GetGenericParameters().Count > 0
                    };

                    _typesByFullName[fullName] = entry;
                    _typesByXmlName.TryAdd(fullName, entry);
                    if (xmlName != fullName) {
                        _typesByXmlName.TryAdd(xmlName, entry);
                    }

                    if (baseFull is not null &&
                        baseFull != "System.Object" &&
                        baseFull != "System.ValueType" &&
                        baseFull != "System.Enum") {
                        if (!_directSubclasses.TryGetValue(baseFull, out var children)) {
                            children = [];
                            _directSubclasses[baseFull] = children;
                        }
                        children.Add(entry);
                    }
                }
            }

            // Precompute all Verse.Def subclasses via BFS on _directSubclasses (< 0.1ms)
            PopulateDefTypeSet();
        }

        private static bool HasSkippedDeclaringType(
            MetadataReader reader,
            TypeDefinition td,
            HashSet<TypeDefinitionHandle> compilerGenerated) {
            var cur = td;
            while (cur.IsNested) {
                var declHandle = cur.GetDeclaringType();
                if (compilerGenerated.Contains(declHandle)) return true;
                cur = reader.GetTypeDefinition(declHandle);
                var declName = reader.GetString(cur.Name);
                if (declName.Length > 0 && declName[0] == '<') return true;
            }
            return false;
        }

        private void PopulateDefTypeSet() {
            var queue = new Queue<string>();
            _defTypeFullNames.Add(DefFullName);
            queue.Enqueue(DefFullName);

            while (queue.Count > 0) {
                var current = queue.Dequeue();
                if (!_directSubclasses.TryGetValue(current, out var children)) continue;
                foreach (var child in children) {
                    if (_defTypeFullNames.Add(child.FullName)) {
                        queue.Enqueue(child.FullName);
                    }
                }
            }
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

            var defTypes = new List<TypeEntry>(_defTypeFullNames.Count);
            foreach (var defFullName in _defTypeFullNames) {
                if (_typesByFullName.TryGetValue(defFullName, out var entry) &&
                    !entry.IsAbstract && !entry.IsInterface) {
                    defTypes.Add(entry);
                }
            }

            defTypes.Sort((a, b) => {
                var modCmp = (a.IsMod ? 0 : 1).CompareTo(b.IsMod ? 0 : 1);
                return modCmp != 0 ? modCmp : string.CompareOrdinal(a.XmlName, b.XmlName);
            });

            var vanillaDefs = 0;
            var modDefs = 0;

            foreach (var defEntry in defTypes) {
                var schemaType = GetOrCreateObjectType(defEntry);
                rootDefsType.WithField(
                    defEntry.XmlName,
                    schemaType,
                    description: schemaType.Description,
                    declaringType: "Defs",
                    isFromMod: defEntry.IsMod);

                if (defEntry.IsMod) modDefs++;
                else vanillaDefs++;
            }

            return (registry, vanillaDefs, modDefs, _typesByFullName.Count);
        }

        private IReadOnlyList<SubclassCandidate> FindConcreteSubclasses(string baseFullName) {
            if (_subclassesCache.TryGetValue(baseFullName, out var cached)) {
                return cached;
            }

            var results = new List<SubclassCandidate>();
            var visited = new HashSet<string>(StringComparer.Ordinal) { baseFullName };
            var queue = new Queue<string>();
            queue.Enqueue(baseFullName);

            if (_typesByFullName.TryGetValue(baseFullName, out var selfEntry) &&
                !selfEntry.IsAbstract && !selfEntry.IsInterface && !selfEntry.HasGenericParameters) {
                results.Add(ToSubclassCandidate(selfEntry));
            }

            while (queue.Count > 0) {
                var current = queue.Dequeue();
                if (!_directSubclasses.TryGetValue(current, out var children)) continue;

                foreach (var child in children) {
                    if (!visited.Add(child.FullName)) continue;
                    queue.Enqueue(child.FullName);

                    if (!child.IsAbstract && !child.IsInterface && !child.HasGenericParameters) {
                        results.Add(ToSubclassCandidate(child));
                    }
                }
            }

            results.Sort((a, b) => {
                var modCmp = (a.IsFromMod ? 0 : 1).CompareTo(b.IsFromMod ? 0 : 1);
                return modCmp != 0 ? modCmp : string.CompareOrdinal(a.XmlName, b.XmlName);
            });

            _subclassesCache[baseFullName] = results;
            return results;
        }

        private static SubclassCandidate ToSubclassCandidate(TypeEntry entry) => new(
            entry.XmlName,
            entry.BaseTypeFullName is not null and not "System.Object" ? entry.BaseTypeSimpleName : null,
            entry.Module.AssemblyName,
            entry.IsMod);

        private SchemaType? ResolveByXmlName(string name) {
            if (!_typesByXmlName.TryGetValue(name, out var entry)) {
                return null;
            }

            return entry.IsEnum
                ? GetOrCreateEnumType(entry)
                : GetOrCreateObjectType(entry);
        }

        private TypeEntry? ResolveByFullName(string fullName) {
            if (_typesByFullName.TryGetValue(fullName, out var entry)) return entry;
            if (_externalTypesByFullName.TryGetValue(fullName, out var ext)) return ext;
            return null;
        }

        private TypeEntry? ResolveTypeRef(MetaTypeRef typeRef) {
            if (_typesByFullName.TryGetValue(typeRef.FullName, out var entry)) {
                return entry;
            }

            if (_externalTypesByFullName.TryGetValue(typeRef.FullName, out var ext)) {
                return ext;
            }

            if (string.IsNullOrWhiteSpace(typeRef.AssemblyName)) {
                return null;
            }

            if (TryLoadExternalModule(typeRef.AssemblyName)) {
                return _externalTypesByFullName.TryGetValue(typeRef.FullName, out var loaded) ? loaded : null;
            }

            return null;
        }

        private bool TryLoadExternalModule(string assemblyName) {
            if (_externalModules.TryGetValue(assemblyName, out var existing)) {
                return existing is not null;
            }

            LoadedModule? loaded = null;
            foreach (var dir in _searchDirs) {
                var candidate = Path.Combine(dir, assemblyName + ".dll");
                if (!File.Exists(candidate)) continue;
                try {
                    loaded = LoadedModule.TryLoadInMemory(candidate, isMod: false);
                    if (loaded is not null) break;
                } catch {
                    // Ignore unreadable DLL
                }
            }

            _externalModules[assemblyName] = loaded;
            if (loaded is null) return false;

            _ownedResources.Add(loaded);
            var reader = loaded.Reader;
            foreach (var tdh in reader.TypeDefinitions) {
                var td = reader.GetTypeDefinition(tdh);
                var (fullName, simpleName) = loaded.GetTypeDefName(tdh);
                if (simpleName.Length > 0 && simpleName[0] == '<') continue;

                var ns = td.IsNested ? "" : loaded.GetCachedNamespace(td.Namespace);
                var xmlName = (ns.Length == 0 || IgnoredNamespaces.Contains(ns)) ? simpleName : fullName;
                var (baseFull, baseSimple) = loaded.ResolveBaseTypeName(td.BaseType);
                var attrs = td.Attributes;

                _externalTypesByFullName.TryAdd(fullName, new TypeEntry {
                    Module = loaded,
                    Handle = tdh,
                    Name = simpleName,
                    Namespace = ns,
                    FullName = fullName,
                    XmlName = xmlName,
                    BaseTypeFullName = baseFull,
                    BaseTypeSimpleName = baseSimple,
                    IsAbstract = (attrs & TypeAttributes.Abstract) != 0,
                    IsInterface = (attrs & TypeAttributes.Interface) != 0,
                    IsEnum = baseFull == "System.Enum",
                    HasGenericParameters = td.GetGenericParameters().Count > 0
                });
            }

            return true;
        }

        private SchemaType GetOrCreateObjectType(TypeEntry entry) {
            if (_objectCache.TryGetValue(entry.FullName, out var cached)) {
                return cached;
            }

            if (HasCustomLoader(entry)) {
                var opaque = new SchemaType {
                    Name = entry.XmlName,
                    FullName = entry.FullName,
                    BaseTypeName = entry.BaseTypeSimpleName,
                    AssemblyName = entry.Module.AssemblyName,
                    Kind = SchemaTypeKind.Opaque,
                    Description = "Uses custom XML loader (`LoadDataFromXmlCustom`)."
                };
                _objectCache[entry.FullName] = opaque;
                return opaque;
            }

            var schemaType = new SchemaType(target => PopulateObjectFields(target, entry)) {
                Name = entry.XmlName,
                FullName = entry.FullName,
                BaseTypeName = entry.BaseTypeFullName is not null and not "System.Object" ? entry.BaseTypeSimpleName : null,
                AssemblyName = entry.Module.AssemblyName,
                Kind = SchemaTypeKind.Object
            };

            _objectCache[entry.FullName] = schemaType;
            return schemaType;
        }

        private void PopulateObjectFields(SchemaType schemaType, TypeEntry entry) {
            // Walk base chain once (base-first) for both ctor defaults and fields; cap depth against malformed circular DLLs
            var chain = new List<TypeEntry>(8);
            for (var cur = entry; cur is not null && cur.FullName != "System.Object" && chain.Count < 64;) {
                chain.Add(cur);
                cur = cur.BaseTypeFullName is not null ? ResolveByFullName(cur.BaseTypeFullName) : null;
            }

            var ctorDefaults = new Dictionary<string, string>(StringComparer.Ordinal);
            var fieldsByName = new Dictionary<string, (LoadedModule Module, FieldDefinitionHandle FieldHandle, TypeEntry DeclaringType)>(StringComparer.Ordinal);

            for (var i = chain.Count - 1; i >= 0; i--) {
                var current = chain[i];
                var ownDefaults = GetOrExtractOwnCtorDefaults(current);
                foreach (var (k, v) in ownDefaults) {
                    ctorDefaults[k] = v;
                }

                var module = current.Module;
                var reader = module.Reader;
                var td = reader.GetTypeDefinition(current.Handle);

                foreach (var fh in td.GetFields()) {
                    var fd = reader.GetFieldDefinition(fh);
                    var attrs = fd.Attributes;
                    if ((attrs & (FieldAttributes.Static | FieldAttributes.Literal)) != 0) continue;

                    var fieldName = reader.GetString(fd.Name);
                    if (fieldName.Contains('<') || fieldName.Contains('>')) continue;

                    if (ShouldSkipFieldByAttributes(module, fd)) continue;

                    fieldsByName[fieldName] = (module, fh, current);
                }
            }

            foreach (var (fieldName, (module, fh, declaringType)) in fieldsByName) {
                var reader = module.Reader;
                var fd = reader.GetFieldDefinition(fh);
                var fieldMetaType = fd.DecodeSignature(module.SignatureProvider, null);
                var fieldSchemaType = ConvertFieldType(fieldMetaType);
                var defaultVal = ResolveFieldDefault(fieldName, fieldMetaType, fieldSchemaType, ctorDefaults);

                var field = new SchemaField(
                    fieldName,
                    fieldSchemaType,
                    defaultVal,
                    Description: null,
                    DeclaringType: declaringType.Name,
                    IsFromMod: entry.IsMod && ReferenceEquals(declaringType, entry));

                schemaType.Fields[fieldName] = field;

                if (module.LoadAliasAttrCtors.Count > 0) {
                    AddLoadAliases(module, fd, schemaType, field);
                }
            }
        }

        private Dictionary<string, string> GetOrExtractOwnCtorDefaults(TypeEntry entry) {
            if (_ownCtorDefaultsCache.TryGetValue(entry, out var cached)) {
                return cached;
            }

            var own = new Dictionary<string, string>(StringComparer.Ordinal);
            var td = entry.Module.Reader.GetTypeDefinition(entry.Handle);
            CtorDefaultExtractor.ExtractOwnDefaults(
                entry.Module,
                td,
                ResolveTypeRef,
                FormatEnumValue,
                own);

            _ownCtorDefaultsCache[entry] = own;
            return own;
        }

        private static bool ShouldSkipFieldByAttributes(LoadedModule module, FieldDefinition fd) {
            var reader = module.Reader;
            var hasCompilerGen = module.CompilerGeneratedAttrCtors.Count > 0;
            var hasUnsaved = module.UnsavedAttrCtors.Count > 0;
            if (!hasCompilerGen && !hasUnsaved) return false;

            foreach (var cah in fd.GetCustomAttributes()) {
                var ca = reader.GetCustomAttribute(cah);
                if (hasCompilerGen && module.CompilerGeneratedAttrCtors.Contains(ca.Constructor)) {
                    return true;
                }

                if (hasUnsaved && module.UnsavedAttrCtors.Contains(ca.Constructor)) {
                    // [Unsaved(true)] sets allowLoading = true
                    if (!IsUnsavedAllowLoadingTrue(reader, ca)) {
                        return true;
                    }
                }
            }

            return false;
        }

        private static bool IsUnsavedAllowLoadingTrue(MetadataReader reader, CustomAttribute ca) {
            var blob = reader.GetBlobReader(ca.Value);
            if (blob.Length < 3) return false;
            var prolog = blob.ReadUInt16();
            if (prolog != 0x0001) return false;
            return blob.ReadByte() == 1;
        }

        private static void AddLoadAliases(LoadedModule module, FieldDefinition fd, SchemaType schemaType, SchemaField field) {
            var reader = module.Reader;
            foreach (var cah in fd.GetCustomAttributes()) {
                var ca = reader.GetCustomAttribute(cah);
                if (!module.LoadAliasAttrCtors.Contains(ca.Constructor)) continue;

                var blob = reader.GetBlobReader(ca.Value);
                if (blob.Length < 3) continue;
                if (blob.ReadUInt16() != 0x0001) continue;
                var alias = blob.ReadSerializedString();
                if (!string.IsNullOrWhiteSpace(alias)) {
                    schemaType.Aliases.TryAdd(alias, field);
                }
            }
        }

        private SchemaType ConvertFieldType(MetaTypeRef typeRef) {
            // Unwrap Nullable<T>
            if (typeRef.IsNullable) {
                return ConvertFieldType(typeRef.GenericArguments![0]);
            }

            // Arrays -> List<T>
            if (typeRef.Kind == MetaTypeKind.Array && typeRef.ElementType is not null) {
                return SchemaType.ListOf(ConvertFieldType(typeRef.ElementType));
            }

            // Generic collections
            if (typeRef.Kind == MetaTypeKind.GenericInstance && typeRef.ElementType is not null && typeRef.GenericArguments is not null) {
                var elemFullName = typeRef.ElementType.FullName;
                if (elemFullName is
                        "System.Collections.Generic.List`1" or
                        "System.Collections.Generic.HashSet`1" or
                        "System.Collections.Generic.IList`1" or
                        "System.Collections.Generic.IEnumerable`1" &&
                    typeRef.GenericArguments.Length == 1) {
                    return SchemaType.ListOf(ConvertFieldType(typeRef.GenericArguments[0]));
                }

                if (elemFullName is
                    "System.Collections.Generic.Dictionary`2" or
                    "System.Collections.Generic.IDictionary`2") {
                    return SchemaType.Opaque(FormatGenericName(typeRef), "Dictionary element.");
                }
            }

            if (typeRef.Kind == MetaTypeKind.Primitive) {
                return typeRef.PrimitiveType switch {
                    PrimitiveTypeCode.String => SchemaType.String,
                    PrimitiveTypeCode.Boolean => SchemaType.Bool,
                    PrimitiveTypeCode.SByte or PrimitiveTypeCode.Byte or
                    PrimitiveTypeCode.Int16 or PrimitiveTypeCode.UInt16 or
                    PrimitiveTypeCode.Int32 or PrimitiveTypeCode.UInt32 or
                    PrimitiveTypeCode.Int64 or PrimitiveTypeCode.UInt64 => SchemaType.Int,
                    PrimitiveTypeCode.Single or PrimitiveTypeCode.Double => SchemaType.Float,
                    _ => SchemaType.Opaque(typeRef.SimpleName)
                };
            }

            var fullName = typeRef.FullName;
            switch (fullName) {
                case "System.String":
                case "Verse.TaggedString":
                    return SchemaType.String;
                case "System.Type":
                    return SystemTypeSchema;
                case "System.Boolean":
                    return SchemaType.Bool;
                case "System.Int32":
                case "System.Int64":
                case "System.Int16":
                case "System.SByte":
                case "System.UInt32":
                case "System.UInt64":
                case "System.UInt16":
                case "System.Byte":
                    return SchemaType.Int;
                case "System.Single":
                case "System.Double":
                case "System.Decimal":
                    return SchemaType.Float;
            }

            if (fullName.StartsWith("UnityEngine.", StringComparison.Ordinal) ||
                fullName.StartsWith("System.", StringComparison.Ordinal)) {
                return SchemaType.Opaque(typeRef.SimpleName);
            }

            var resolved = ResolveTypeRef(typeRef);
            if (resolved is null) {
                return SchemaType.Opaque(typeRef.SimpleName);
            }

            if (resolved.IsEnum) {
                return GetOrCreateEnumType(resolved);
            }

            if (_defTypeFullNames.Contains(resolved.FullName)) {
                return SchemaType.DefRef(resolved.XmlName, resolved.FullName);
            }

            if (resolved.IsInterface || resolved.HasGenericParameters) {
                return SchemaType.Opaque(resolved.Name);
            }

            if (HasCustomLoader(resolved)) {
                return SchemaType.Opaque(resolved.XmlName, "Uses custom XML loader (`LoadDataFromXmlCustom`).");
            }

            if (IsParseHelperScalar(resolved.FullName)) {
                return SchemaType.Opaque(resolved.Name);
            }

            return GetOrCreateObjectType(resolved);
        }

        private SchemaType GetOrCreateEnumType(TypeEntry enumEntry) {
            if (_enumCache.TryGetValue(enumEntry.FullName, out var cached)) {
                return cached;
            }

            var module = enumEntry.Module;
            var reader = module.Reader;
            var td = reader.GetTypeDefinition(enumEntry.Handle);

            var values = new List<string>();
            foreach (var fh in td.GetFields()) {
                var fd = reader.GetFieldDefinition(fh);
                if ((fd.Attributes & (FieldAttributes.Static | FieldAttributes.HasDefault)) ==
                    (FieldAttributes.Static | FieldAttributes.HasDefault)) {
                    values.Add(reader.GetString(fd.Name));
                }
            }

            var isFlags = false;
            if (module.FlagsAttrCtors.Count > 0) {
                foreach (var cah in td.GetCustomAttributes()) {
                    if (module.FlagsAttrCtors.Contains(reader.GetCustomAttribute(cah).Constructor)) {
                        isFlags = true;
                        break;
                    }
                }
            }

            var schemaType = new SchemaType {
                Name = enumEntry.Name,
                FullName = enumEntry.FullName,
                Kind = SchemaTypeKind.Enum,
                EnumValues = values.ToArray(),
                IsFlagsEnum = isFlags
            };

            _enumCache[enumEntry.FullName] = schemaType;
            return schemaType;
        }

        private string? FormatEnumValue(TypeEntry enumEntry, long rawValue) {
            if (!_enumValueNameCache.TryGetValue(enumEntry, out var cached)) {
                var map = new Dictionary<long, string>();
                var underlyingType = ConstantTypeCode.Int32;
                var reader = enumEntry.Module.Reader;
                var td = reader.GetTypeDefinition(enumEntry.Handle);

                foreach (var fh in td.GetFields()) {
                    var fd = reader.GetFieldDefinition(fh);
                    if ((fd.Attributes & (FieldAttributes.Static | FieldAttributes.HasDefault)) !=
                        (FieldAttributes.Static | FieldAttributes.HasDefault)) {
                        continue;
                    }

                    var ch = fd.GetDefaultValue();
                    if (ch.IsNil) continue;

                    var constant = reader.GetConstant(ch);
                    underlyingType = constant.TypeCode;
                    var blob = reader.GetBlobReader(constant.Value);
                    if (TryReadConstantInt64(constant.TypeCode, ref blob, out var val)) {
                        map.TryAdd(val, reader.GetString(fd.Name));
                    }
                }

                cached = (underlyingType, map);
                _enumValueNameCache[enumEntry] = cached;
            }

            // Normalize IL ldc.i4 (sign-extended int32) for unsigned underlying enum types (e.g. uint with bit 31 set)
            var normalized = cached.UnderlyingType switch {
                ConstantTypeCode.Byte => unchecked((byte)rawValue),
                ConstantTypeCode.UInt16 => unchecked((ushort)rawValue),
                ConstantTypeCode.UInt32 => unchecked((uint)rawValue),
                _ => rawValue
            };

            return cached.Map.TryGetValue(normalized, out var name) ? name : null;
        }

        private static bool TryReadConstantInt64(ConstantTypeCode typeCode, ref BlobReader blob, out long value) {
            switch (typeCode) {
                case ConstantTypeCode.SByte: value = blob.ReadSByte(); return true;
                case ConstantTypeCode.Byte: value = blob.ReadByte(); return true;
                case ConstantTypeCode.Int16: value = blob.ReadInt16(); return true;
                case ConstantTypeCode.UInt16: value = blob.ReadUInt16(); return true;
                case ConstantTypeCode.Int32: value = blob.ReadInt32(); return true;
                case ConstantTypeCode.UInt32: value = blob.ReadUInt32(); return true;
                case ConstantTypeCode.Int64: value = blob.ReadInt64(); return true;
                case ConstantTypeCode.UInt64: value = unchecked((long)blob.ReadUInt64()); return true;
                default: value = 0; return false;
            }
        }

        private string? ResolveFieldDefault(
            string fieldName,
            MetaTypeRef fieldMetaType,
            SchemaType fieldSchemaType,
            Dictionary<string, string> ctorDefaults) {
            if (fieldSchemaType.Kind is not (SchemaTypeKind.Int or SchemaTypeKind.Float or SchemaTypeKind.Bool
                or SchemaTypeKind.Enum or SchemaTypeKind.String)) {
                return null;
            }

            if (ctorDefaults.TryGetValue(fieldName, out var explicitDefault)) {
                return explicitDefault;
            }

            if (fieldSchemaType.Kind is SchemaTypeKind.Int or SchemaTypeKind.Float or SchemaTypeKind.Bool
                or SchemaTypeKind.Enum) {
                return CtorDefaultExtractor.GetClrDefault(fieldMetaType, ResolveTypeRef, FormatEnumValue);
            }

            return null;
        }

        private bool HasCustomLoader(TypeEntry entry, int depth = 0) {
            if (_customLoaderCache.TryGetValue(entry.FullName, out var cached)) {
                return cached;
            }

            if (depth >= 64) {
                return false;
            }

            var result = false;
            var reader = entry.Module.Reader;
            var td = reader.GetTypeDefinition(entry.Handle);
            foreach (var mh in td.GetMethods()) {
                var m = reader.GetMethodDefinition(mh);
                if (reader.StringComparer.Equals(m.Name, "LoadDataFromXmlCustom")) {
                    result = true;
                    break;
                }
            }

            if (!result &&
                entry.BaseTypeFullName is not null and not "System.Object" &&
                ResolveByFullName(entry.BaseTypeFullName) is { } baseEntry) {
                result = HasCustomLoader(baseEntry, depth + 1);
            }

            _customLoaderCache[entry.FullName] = result;
            return result;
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
                ? string.Join(", ", git.GenericArguments.Select(a => a.SimpleName))
                : "";
            return $"{baseName}<{args}>";
        }
    }
}
