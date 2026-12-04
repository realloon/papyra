using Mono.Cecil;
using Papyra.Core.Schema;

namespace Papyra.RimWorld;

public sealed record RimWorldLoadResult(
    SchemaRegistry Schema,
    int VanillaDefCount,
    int ModDefCount,
    int RegisteredTypeCount,
    TimeSpan Elapsed);

public static class RimWorldSchemaLoader {
    private const string DefFullName = "Verse.Def";
    private const string UnsavedAttrName = "Verse.UnsavedAttribute";
    private const string LoadAliasAttrName = "Verse.LoadAliasAttribute";
    private const string IgnoreSavedElementAttrName = "Verse.IgnoreSavedElementAttribute";
    private const string CaseInsensitiveAttrName = "Verse.CaseInsensitiveXMLParsing";
    private const string CompilerGeneratedAttrName = "System.Runtime.CompilerServices.CompilerGeneratedAttribute";
    private const string FlagsAttrName = "System.FlagsAttribute";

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

    public static RimWorldLoadResult Load(RimWorldEnvironment env) {
        var sw = System.Diagnostics.Stopwatch.StartNew();

        using var resolver = new DefaultAssemblyResolver();
        var resolverDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddSearchDir(string? dir) {
            if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir) && resolverDirs.Add(dir)) {
                resolver.AddSearchDirectory(dir);
            }
        }

        AddSearchDir(Path.GetDirectoryName(env.BaseAssemblyPath));
        foreach (var modDll in env.ModAssemblyPaths) {
            AddSearchDir(Path.GetDirectoryName(modDll));
        }

        var loadedModules = new List<(ModuleDefinition Module, bool IsMod)>();
        try {
            loadedModules.Add((ReadModuleInMemory(env.BaseAssemblyPath, resolver), false));
            foreach (var modDll in env.ModAssemblyPaths) {
                try {
                    loadedModules.Add((ReadModuleInMemory(modDll, resolver), true));
                } catch {
                    // Ignore unreadable/non-.NET DLLs in Assemblies/
                }
            }

            var builder = new SchemaBuilder(loadedModules);
            var (schema, vanillaDefs, modDefs, registeredTypes) = builder.Build();
            sw.Stop();
            return new RimWorldLoadResult(schema, vanillaDefs, modDefs, registeredTypes, sw.Elapsed);
        } finally {
            foreach (var (module, _) in loadedModules) {
                module.Dispose();
            }
        }
    }

    private static ModuleDefinition ReadModuleInMemory(string path, IAssemblyResolver resolver) {
        var bytes = File.ReadAllBytes(path);
        var stream = new MemoryStream(bytes, writable: false);
        return ModuleDefinition.ReadModule(stream, new ReaderParameters {
            AssemblyResolver = resolver,
            InMemory = true
        });
    }

    private static string GetXmlTagName(TypeDefinition type) {
        if (string.IsNullOrEmpty(type.Namespace) || IgnoredNamespaces.Contains(type.Namespace)) {
            return type.Name;
        }

        return type.FullName.Replace('/', '+');
    }

    private sealed class SchemaBuilder {
        private readonly Dictionary<string, (TypeDefinition Type, bool IsMod)> _allTypes = new(StringComparer.Ordinal);

        private readonly Dictionary<string, List<(TypeDefinition Type, bool IsMod)>> _subclassesByBase =
            new(StringComparer.Ordinal);

        private readonly Dictionary<string, SchemaType> _objectCache = new(StringComparer.Ordinal);
        private readonly Dictionary<string, SchemaType> _enumCache = new(StringComparer.Ordinal);
        private readonly HashSet<string> _referencedObjectBases = new(StringComparer.Ordinal);
        private readonly SchemaRegistry _registry;
        private readonly SchemaType _rootDefsType;
        private int _registeredCount;

        public SchemaBuilder(List<(ModuleDefinition Module, bool IsMod)> modules) {
            _rootDefsType = new SchemaType {
                Name = "Defs",
                Kind = SchemaTypeKind.Object,
                Description = "RimWorld Defs root element.",
                AllowRepeatableChildren = true
            };

            _registry = new SchemaRegistry {
                RootElementName = "Defs",
                RootType = _rootDefsType,
                IgnoreUnrecognizedRoots = true
            };

            foreach (var (module, isMod) in modules) {
                foreach (var type in module.Types.SelectMany(Flatten)) {
                    if (ShouldSkipType(type)) continue;
                    _allTypes[type.FullName] = (type, isMod);
                }
            }

            foreach (var entry in _allTypes.Values) {
                var baseRef = entry.Type.BaseType;
                while (baseRef is not null && baseRef.FullName != "System.Object") {
                    var baseName = baseRef.GetElementType().FullName;
                    if (!_subclassesByBase.TryGetValue(baseName, out var list)) {
                        list = [];
                        _subclassesByBase[baseName] = list;
                    }

                    list.Add(entry);
                    baseRef = ResolveSafe(baseRef)?.BaseType;
                }
            }
        }

        public (SchemaRegistry Schema, int VanillaDefs, int ModDefs, int RegisteredTypes) Build() {
            var vanillaDefs = 0;
            var modDefs = 0;

            var defTypes = _allTypes.Values
                .Where(e => !e.Type.IsAbstract && !e.Type.IsInterface && IsAssignableTo(e.Type, DefFullName))
                .OrderBy(e => e.IsMod ? 0 : 1)
                .ThenBy(e => GetXmlTagName(e.Type), StringComparer.Ordinal)
                .ToArray();

            foreach (var (defType, isMod) in defTypes) {
                var schemaType = GetOrCreateObjectType(defType, isMod);
                var tagName = GetXmlTagName(defType);

                _rootDefsType.WithField(
                    tagName,
                    schemaType,
                    description: schemaType.Description,
                    declaringType: "Defs",
                    isFromMod: isMod);

                if (isMod) modDefs++;
                else vanillaDefs++;
            }

            // Also build concrete subclasses of any polymorphic object types referenced by fields
            // (e.g. CompProperties, DefModExtension, VerbProperties, StatPart, etc.) so `Class="..."` works!
            var processedBases = new HashSet<string>(StringComparer.Ordinal);
            var queue = new Queue<string>(_referencedObjectBases);

            while (queue.Count > 0) {
                var baseName = queue.Dequeue();
                if (!processedBases.Add(baseName)) continue;

                if (!_subclassesByBase.TryGetValue(baseName, out var subclasses)) continue;
                foreach (var (subType, isMod) in subclasses) {
                    if (subType.IsAbstract || subType.IsInterface || subType.HasGenericParameters) continue;
                    var beforeCount = _referencedObjectBases.Count;
                    GetOrCreateObjectType(subType, isMod);
                    if (_referencedObjectBases.Count > beforeCount) {
                        foreach (var newlyAdded in _referencedObjectBases) {
                            if (!processedBases.Contains(newlyAdded)) {
                                queue.Enqueue(newlyAdded);
                            }
                        }
                    }
                }
            }

            return (_registry, vanillaDefs, modDefs, _registeredCount);
        }

        private SchemaType GetOrCreateObjectType(TypeDefinition type, bool isMod) {
            if (_objectCache.TryGetValue(type.FullName, out var cached)) {
                return cached;
            }

            if (HasCustomLoader(type)) {
                var opaque = new SchemaType {
                    Name = GetXmlTagName(type),
                    FullName = type.FullName,
                    BaseTypeName = type.BaseType?.Name,
                    AssemblyName = type.Module.Assembly.Name.Name,
                    IsFromMod = isMod,
                    Kind = SchemaTypeKind.Opaque,
                    Description = "Uses custom XML loader (`LoadDataFromXmlCustom`)."
                };
                _objectCache[type.FullName] = opaque;
                RegisterInRegistry(type, opaque);
                return opaque;
            }

            var schemaType = new SchemaType {
                Name = GetXmlTagName(type),
                FullName = type.FullName,
                BaseTypeName = type.BaseType is { FullName: not "System.Object" } ? type.BaseType.Name : null,
                AssemblyName = type.Module.Assembly.Name.Name,
                IsFromMod = isMod,
                Kind = SchemaTypeKind.Object,
                CaseInsensitiveFields = HasAttributeInHierarchy(type, CaseInsensitiveAttrName)
            };

            // Cache immediately to break recursive type cycles
            _objectCache[type.FullName] = schemaType;
            RegisterInRegistry(type, schemaType);

            CollectIgnoredElements(type, schemaType.IgnoredElements);

            var ctorDefaults = CtorDefaultExtractor.ExtractDefaults(type);
            var fields = CollectFields(type);

            foreach (var (fieldDef, declaringType) in fields) {
                var fieldSchemaType = ConvertFieldType(fieldDef.FieldType);
                var defaultVal = ResolveFieldDefault(fieldDef, fieldSchemaType, ctorDefaults);

                var field = new SchemaField(
                    fieldDef.Name,
                    fieldSchemaType,
                    defaultVal,
                    Description: null,
                    DeclaringType: declaringType.Name,
                    IsFromMod: isMod && declaringType == type);

                schemaType.Fields[fieldDef.Name] = field;

                foreach (var alias in GetLoadAliases(fieldDef)) {
                    schemaType.Aliases.TryAdd(alias, field);
                }
            }

            return schemaType;
        }

        private SchemaType ConvertFieldType(TypeReference typeRef) {
            // Unwrap Nullable<T>
            if (typeRef is GenericInstanceType nullableGit &&
                nullableGit.ElementType.FullName == "System.Nullable`1" &&
                nullableGit.GenericArguments.Count == 1) {
                return ConvertFieldType(nullableGit.GenericArguments[0]);
            }

            // Arrays -> List<T>
            if (typeRef is ArrayType arrayType) {
                return SchemaType.ListOf(ConvertFieldType(arrayType.ElementType));
            }

            // Generic collections
            if (typeRef is GenericInstanceType git) {
                var elemFullName = git.ElementType.FullName;
                if (elemFullName is
                        "System.Collections.Generic.List`1" or
                        "System.Collections.Generic.HashSet`1" or
                        "System.Collections.Generic.IList`1" or
                        "System.Collections.Generic.IEnumerable`1" &&
                    git.GenericArguments.Count == 1) {
                    return SchemaType.ListOf(ConvertFieldType(git.GenericArguments[0]));
                }

                if (elemFullName is
                    "System.Collections.Generic.Dictionary`2" or
                    "System.Collections.Generic.IDictionary`2") {
                    return SchemaType.Opaque(FormatGenericName(git), "Dictionary element.");
                }
            }

            var fullName = typeRef.FullName;
            switch (fullName) {
                case "System.String":
                case "Verse.TaggedString":
                    return SchemaType.String;
                case "System.Type":
                    return new SchemaType {
                        Name = "Type",
                        FullName = "System.Type",
                        Kind = SchemaTypeKind.String,
                        Description = "C# type name (resolved via `GenTypes`)."
                    };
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

            // Unity & System structs / primitives parsed via ParseHelper
            if (fullName.StartsWith("UnityEngine.", StringComparison.Ordinal) ||
                fullName.StartsWith("System.", StringComparison.Ordinal)) {
                return SchemaType.Opaque(typeRef.Name);
            }

            var resolved = ResolveSafe(typeRef);
            if (resolved is null) {
                return SchemaType.Opaque(typeRef.Name);
            }

            if (resolved.IsEnum) {
                return GetOrCreateEnumType(resolved);
            }

            // When a Verse.Def subclass is used as a FIELD, XML stores its `defName` reference string!
            if (IsAssignableTo(resolved, DefFullName)) {
                return SchemaType.DefRef(GetXmlTagName(resolved), resolved.FullName);
            }

            if (resolved.IsInterface || resolved.HasGenericParameters) {
                return SchemaType.Opaque(resolved.Name);
            }

            if (HasCustomLoader(resolved)) {
                return SchemaType.Opaque(GetXmlTagName(resolved), "Uses custom XML loader (`LoadDataFromXmlCustom`).");
            }

            // Known RimWorld ParseHelper value structs without LoadDataFromXmlCustom
            if (IsParseHelperScalar(resolved.FullName)) {
                return SchemaType.Opaque(resolved.Name);
            }

            var isMod = _allTypes.TryGetValue(resolved.FullName, out var entry) && entry.IsMod;
            _referencedObjectBases.Add(resolved.FullName);
            return GetOrCreateObjectType(resolved, isMod);
        }

        private SchemaType GetOrCreateEnumType(TypeDefinition enumType) {
            if (_enumCache.TryGetValue(enumType.FullName, out var cached)) {
                return cached;
            }

            var values = enumType.Fields
                .Where(f => f.IsStatic && f.HasConstant)
                .Select(f => f.Name)
                .ToArray();

            var isFlags = enumType.CustomAttributes.Any(a => a.AttributeType.FullName == FlagsAttrName);

            var schemaType = new SchemaType {
                Name = enumType.Name,
                FullName = enumType.FullName,
                Kind = SchemaTypeKind.Enum,
                EnumValues = values,
                IsFlagsEnum = isFlags
            };

            _enumCache[enumType.FullName] = schemaType;
            return schemaType;
        }

        private void RegisterInRegistry(TypeDefinition type, SchemaType schemaType) {
            _registeredCount++;
            _registry.RegisterType(type.FullName.Replace('/', '+'), schemaType);
            if (string.IsNullOrEmpty(type.Namespace) || IgnoredNamespaces.Contains(type.Namespace)) {
                _registry.RegisterType(type.Name, schemaType);
            }
        }

        private static string? ResolveFieldDefault(
            FieldDefinition fieldDef,
            SchemaType fieldSchemaType,
            Dictionary<string, string> ctorDefaults) {
            if (fieldSchemaType.Kind is not (SchemaTypeKind.Int or SchemaTypeKind.Float or SchemaTypeKind.Bool
                or SchemaTypeKind.Enum or SchemaTypeKind.String)) {
                return null;
            }

            if (ctorDefaults.TryGetValue(fieldDef.Name, out var explicitDefault)) {
                return explicitDefault;
            }

            // Only apply implicit CLR defaults for value primitives/enums (not strings, where null != "")
            if (fieldSchemaType.Kind is SchemaTypeKind.Int or SchemaTypeKind.Float or SchemaTypeKind.Bool
                or SchemaTypeKind.Enum) {
                return CtorDefaultExtractor.GetClrDefault(fieldDef.FieldType);
            }

            return null;
        }

        private static List<(FieldDefinition Field, TypeDefinition DeclaringType)> CollectFields(TypeDefinition type) {
            var chain = new Stack<TypeDefinition>();
            for (var cur = type; cur is not null && cur.FullName != "System.Object"; cur = ResolveSafe(cur.BaseType)) {
                chain.Push(cur);
            }

            var byName =
                new Dictionary<string, (FieldDefinition Field, TypeDefinition DeclaringType)>(StringComparer.Ordinal);
            while (chain.Count > 0) {
                var current = chain.Pop();
                foreach (var field in current.Fields) {
                    if (field.IsStatic || field.HasConstant) continue;
                    if (field.Name.Contains('<') || field.Name.Contains('>')) continue;
                    if (field.CustomAttributes.Any(a => a.AttributeType.FullName == CompilerGeneratedAttrName))
                        continue;
                    if (IsDisallowedUnsaved(field)) continue;

                    byName[field.Name] = (field, current);
                }
            }

            return byName.Values.ToList();
        }

        private static bool IsDisallowedUnsaved(FieldDefinition field) {
            var attr = field.CustomAttributes.FirstOrDefault(a => a.AttributeType.FullName == UnsavedAttrName);
            if (attr is null) return false;

            // [Unsaved(true)] sets allowLoading = true
            return !attr.HasConstructorArguments ||
                   attr.ConstructorArguments[0].Value is not true;
        }

        private static IEnumerable<string> GetLoadAliases(FieldDefinition field) {
            foreach (var attr in field.CustomAttributes) {
                if (attr.AttributeType.FullName != LoadAliasAttrName) continue;
                if (attr.HasConstructorArguments && attr.ConstructorArguments[0].Value is string alias &&
                    !string.IsNullOrWhiteSpace(alias)) {
                    yield return alias;
                }
            }
        }

        private static void CollectIgnoredElements(TypeDefinition type, HashSet<string> ignored) {
            for (var cur = type; cur is not null && cur.FullName != "System.Object"; cur = ResolveSafe(cur.BaseType)) {
                foreach (var attr in cur.CustomAttributes) {
                    if (attr.AttributeType.FullName != IgnoreSavedElementAttrName) continue;
                    if (attr.HasConstructorArguments && attr.ConstructorArguments[0].Value is string elem) {
                        ignored.Add(elem);
                    }
                }
            }
        }

        private static bool HasAttributeInHierarchy(TypeDefinition type, string attrFullName) {
            for (var cur = type; cur is not null && cur.FullName != "System.Object"; cur = ResolveSafe(cur.BaseType)) {
                if (cur.CustomAttributes.Any(a => a.AttributeType.FullName == attrFullName)) {
                    return true;
                }
            }

            return false;
        }

        private static bool HasCustomLoader(TypeDefinition type) {
            for (var cur = type; cur is not null && cur.FullName != "System.Object"; cur = ResolveSafe(cur.BaseType)) {
                if (cur.Methods.Any(m => m.Name == "LoadDataFromXmlCustom")) {
                    return true;
                }
            }

            return false;
        }

        private static bool IsParseHelperScalar(string fullName) => fullName is
            "Verse.IntVec2" or "Verse.IntVec3" or "Verse.Rot4" or "Verse.CellRect" or
            "Verse.FloatRange" or "Verse.IntRange" or "Verse.ColorInt" or "Verse.CurvePoint" or
            "Verse.NameTriple" or "RimWorld.QualityRange" or "Verse.SimpleCurve";

        private static bool IsAssignableTo(TypeDefinition type, string targetFullName) {
            for (var cur = type; cur is not null; cur = ResolveSafe(cur.BaseType)) {
                if (cur.FullName == targetFullName) return true;
            }

            return false;
        }

        private static bool ShouldSkipType(TypeDefinition type) =>
            type.Name.StartsWith("<", StringComparison.Ordinal) ||
            type.CustomAttributes.Any(a => a.AttributeType.FullName == CompilerGeneratedAttrName);

        private static IEnumerable<TypeDefinition> Flatten(TypeDefinition type) {
            yield return type;
            foreach (var nested in type.NestedTypes.SelectMany(Flatten)) {
                yield return nested;
            }
        }

        private static string FormatGenericName(GenericInstanceType git) {
            var baseName = git.ElementType.Name;
            var tick = baseName.IndexOf('`');
            if (tick >= 0) baseName = baseName[..tick];
            var args = string.Join(", ", git.GenericArguments.Select(a => a.Name));
            return $"{baseName}<{args}>";
        }

        private static TypeDefinition? ResolveSafe(TypeReference? typeRef) {
            if (typeRef is null) return null;
            try {
                return typeRef.Resolve();
            } catch {
                return null;
            }
        }
    }
}