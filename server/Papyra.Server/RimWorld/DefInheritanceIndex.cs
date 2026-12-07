using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Papyra.Server.Schema;
using Papyra.Server.Text;
using Papyra.Server.Xml;

namespace Papyra.Server.RimWorld;

public sealed class NamedDefEntry {
    private sealed class LazyTreeSource(byte[] cacheBuffer, int treeOffset, int treeLength, string[] stringTable) {
        public readonly byte[] CacheBuffer = cacheBuffer;
        public readonly int TreeOffset = treeOffset;
        public readonly int TreeLength = treeLength;
        public readonly string[] StringTable = stringTable;
    }

    private XmlElement? _element;
    private LazyTreeSource? _lazySource;

    public string Name { get; }
    public string? ParentName { get; }
    public string DefTagName { get; }
    public bool IsAbstract { get; }
    public bool IsFromMod { get; }
    public string SourceLabel { get; }
    public string Uri { get; }
    public string FilePath { get; }
    public TextRange NameRange { get; }
    internal string? CachedFileName { get; init; }
    internal string FileName => CachedFileName ?? Path.GetFileName(FilePath);

    public XmlElement Element {
        get {
            var el = Volatile.Read(ref _element);
            if (el is not null) return el;

            var src = Volatile.Read(ref _lazySource);
            if (src is null) {
                // Another thread already published _element and cleared _lazySource
                return Volatile.Read(ref _element)!;
            }

            var materialized = VanillaXmlCache.DeserializeElementTree(
                src.CacheBuffer, src.TreeOffset, src.TreeLength, src.StringTable);
            var existing = Interlocked.CompareExchange(ref _element, materialized, null);
            Volatile.Write(ref _lazySource, null);
            return existing ?? materialized;
        }
    }

    public NamedDefEntry(
        string Name,
        string? ParentName,
        string DefTagName,
        bool IsAbstract,
        bool IsFromMod,
        string SourceLabel,
        string Uri,
        string FilePath,
        TextRange NameRange,
        XmlElement Element) {
        this.Name = Name;
        this.ParentName = ParentName;
        this.DefTagName = DefTagName;
        this.IsAbstract = IsAbstract;
        this.IsFromMod = IsFromMod;
        this.SourceLabel = SourceLabel;
        this.Uri = Uri;
        this.FilePath = FilePath;
        this.NameRange = NameRange;
        _element = Element;
    }

    private NamedDefEntry(
        string name,
        string? parentName,
        string defTagName,
        bool isAbstract,
        bool isFromMod,
        string sourceLabel,
        string uri,
        string filePath,
        string fileName,
        TextRange nameRange,
        byte[] cacheBuffer,
        int treeOffset,
        int treeLength,
        string[] stringTable) {
        Name = name;
        ParentName = parentName;
        DefTagName = defTagName;
        IsAbstract = isAbstract;
        IsFromMod = isFromMod;
        SourceLabel = sourceLabel;
        Uri = uri;
        FilePath = filePath;
        CachedFileName = fileName;
        NameRange = nameRange;
        _lazySource = new LazyTreeSource(cacheBuffer, treeOffset, treeLength, stringTable);
    }

    internal static NamedDefEntry CreateLazy(
        string name,
        string? parentName,
        string defTagName,
        bool isAbstract,
        bool isFromMod,
        string sourceLabel,
        string uri,
        string filePath,
        string fileName,
        TextRange nameRange,
        byte[] cacheBuffer,
        int treeOffset,
        int treeLength,
        string[] stringTable) =>
        new(name, parentName, defTagName, isAbstract, isFromMod, sourceLabel, uri, filePath, fileName, nameRange,
            cacheBuffer, treeOffset, treeLength, stringTable);
}

public sealed record DefEntry(
    string DefName,
    string DefTagName,
    string? Label,
    bool IsFromMod,
    string SourceLabel,
    string Uri,
    string FilePath,
    TextRange DefNameRange) {
    internal string? CachedFileName { get; init; }
    internal string FileName => CachedFileName ?? Path.GetFileName(FilePath);
}

public sealed record InheritedFieldValue(
    string Value,
    string SourceName,
    string SourceLabel);

public sealed record ParentReference(
    string ParentName,
    string Uri,
    TextRange Range);

public sealed record DefReference(
    string DefName,
    string ExpectedDefTagName,
    string Uri,
    TextRange Range);

public sealed record ParentChainResolution(
    IReadOnlyList<NamedDefEntry> Ancestors,
    bool IsComplete,
    bool HasCycle,
    string? CycleTarget);

public sealed partial class DefInheritanceIndex {
    private static readonly ParentChainResolution EmptyCompleteChain =
        new([], IsComplete: true, HasCycle: false, CycleTarget: null);

    private struct EntrySlot<T> where T : class {
        public T? First;
        public List<T>? Extra;

        public void Add(T item) {
            if (First is null) {
                First = item;
            } else {
                Extra ??= new List<T>(2);
                Extra.Add(item);
            }
        }

        public bool Remove(T item) {
            if (ReferenceEquals(First, item) || (First is not null && EqualityComparer<T>.Default.Equals(First, item))) {
                if (Extra is { Count: > 0 }) {
                    First = Extra[^1];
                    Extra.RemoveAt(Extra.Count - 1);
                } else {
                    First = null;
                }
                return true;
            }

            if (Extra is not null) {
                for (var i = 0; i < Extra.Count; i++) {
                    if (ReferenceEquals(Extra[i], item) || EqualityComparer<T>.Default.Equals(Extra[i], item)) {
                        Extra[i] = Extra[^1];
                        Extra.RemoveAt(Extra.Count - 1);
                        return true;
                    }
                }
            }

            return false;
        }

        public readonly bool IsEmpty => First is null;
    }

    private Dictionary<string, EntrySlot<NamedDefEntry>> _byName = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<NamedDefEntry>> _byUri = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<ParentReference>> _refsByParentName = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<ParentReference>> _refsByUri = new(StringComparer.Ordinal);

    private Dictionary<string, EntrySlot<DefEntry>> _defsByDefName = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<DefEntry>> _vanillaDefsByTagName = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<DefEntry>> _modDefsByTagName = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<DefEntry>> _defsByUri = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<DefReference>> _defRefsByDefName = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<DefReference>> _defRefsByUri = new(StringComparer.Ordinal);

    private string? _rimWorldDataDir;
    private SchemaRegistry? _schema;
    private List<(string Uri, XmlDocument Doc)>? _pendingModDocsForDefRefs;

    public int VanillaNamedDefCount { get; private set; }
    public int ModNamedDefCount { get; private set; }
    public int VanillaDefCount { get; private set; }
    public int ModDefCount { get; private set; }
    public bool UsedVanillaCache { get; private set; }
    public TimeSpan LoadElapsed { get; private set; }

    public int NamedDefVersion { get; private set; }
    public int DefVersion { get; private set; }

    public void AttachSchema(SchemaRegistry schema) => _schema = schema;

    public void AttachSchemaAndExtractModDefRefs(SchemaRegistry schema) {
        _schema = schema;
        var pending = _pendingModDocsForDefRefs;
        _pendingModDocsForDefRefs = null;
        if (pending is null || pending.Count == 0) return;

        foreach (var (uri, doc) in pending) {
            var results = new List<DefReference>();
            ExtractDefReferencesInto(doc, uri, schema, results);
            foreach (var defRef in results) {
                AddDefReference(defRef);
            }
        }
    }

    public static DefInheritanceIndex Load(
        RimWorldEnvironment env,
        string? workspaceRoot,
        string? cacheDirectory = null,
        SchemaRegistry? schema = null,
        bool deferModDefRefs = false) {
        var sw = Stopwatch.StartNew();
        var index = new DefInheritanceIndex { _schema = schema };

        // 1. Vanilla Core + official DLCs under RimWorldRoot/Data/*/Defs (cached by Version.txt + expansion list)
        var dataDir = Path.Combine(env.RimWorldRoot, "Data");
        index._rimWorldDataDir = Path.GetFullPath(dataDir).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;

        var expansionDirs = Directory.Exists(dataDir)
            ? Directory.EnumerateDirectories(dataDir)
                .OrderBy(d => Path.GetFileName(d).Equals("Core", StringComparison.OrdinalIgnoreCase) ? 0 : 1)
                .ThenBy(d => Path.GetFileName(d), StringComparer.OrdinalIgnoreCase)
                .ToArray()
            : [];

        var expansionNames = expansionDirs.Select(Path.GetFileName).OfType<string>().ToArray();
        var effectiveCacheDir = cacheDirectory ?? VanillaXmlCache.GetDefaultCacheDirectory();
        var cacheKey = VanillaXmlCache.BuildCacheKey(env.RimWorldRoot, expansionNames);
        var cacheFilePath = VanillaXmlCache.GetCacheFilePath(effectiveCacheDir, env.RimWorldRoot);

        List<NamedDefEntry> vanillaNamed;
        List<DefEntry> vanillaDefs;

        if (VanillaXmlCache.TryRead(cacheFilePath, cacheKey, out var cachedNamed, out var cachedDefs)) {
            index.UsedVanillaCache = true;
            vanillaNamed = cachedNamed;
            vanillaDefs = cachedDefs;
        } else {
            var vanillaTargets = new List<(string FilePath, string SourceLabel)>(512);
            foreach (var expDir in expansionDirs) {
                var sourceLabel = Path.GetFileName(expDir);
                var defsDir = Path.Combine(expDir, "Defs");
                CollectXmlFiles(defsDir, sourceLabel, vanillaTargets);
            }

            (vanillaNamed, vanillaDefs) = ScanVanillaFilesInParallel(vanillaTargets);

            if (vanillaNamed.Count > 0 || vanillaDefs.Count > 0) {
                VanillaXmlCache.TryWrite(cacheFilePath, cacheKey, vanillaNamed, vanillaDefs);
            }
        }

        // Pre-size dictionaries to avoid repeated hash-table resizes
        index._byName = new Dictionary<string, EntrySlot<NamedDefEntry>>(vanillaNamed.Count + 64, StringComparer.Ordinal);
        index._defsByDefName = new Dictionary<string, EntrySlot<DefEntry>>(vanillaDefs.Count + 256, StringComparer.Ordinal);

        foreach (var entry in vanillaNamed) {
            index.AddNamedEntry(entry, trackByUri: false);
            index.VanillaNamedDefCount++;
        }

        foreach (var def in vanillaDefs) {
            index.AddDefEntry(def, trackByUri: false);
            index.VanillaDefCount++;
        }

        // 2. Current workspace Mod Defs (always parsed fresh — small and frequently edited)
        if (!string.IsNullOrWhiteSpace(workspaceRoot) && Directory.Exists(workspaceRoot)) {
            var modTargets = new List<(string FilePath, string SourceLabel)>();
            var seenDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            void CollectModDefsDir(string? dir) {
                if (dir is not null && seenDirs.Add(dir)) {
                    CollectXmlFiles(dir, "Mod", modTargets);
                }
            }

            CollectModDefsDir(FindBestVersionedDefsDir(workspaceRoot, env.GameVersion));
            CollectModDefsDir(Path.Combine(workspaceRoot, "Defs"));
            CollectModDefsDir(Path.Combine(workspaceRoot, "Common", "Defs"));

            if (modTargets.Count > 0) {
                var parsed = ParseModFilesInParallel(modTargets, captureDocs: schema is not null || deferModDefRefs);
                foreach (var entry in parsed.NamedDefs) {
                    index.AddNamedEntry(entry, trackByUri: true);
                    index.ModNamedDefCount++;
                }

                foreach (var def in parsed.Defs) {
                    index.AddDefEntry(def, trackByUri: true);
                    index.ModDefCount++;
                }

                foreach (var reference in parsed.ParentRefs) {
                    index.AddParentReference(reference);
                }

                if (schema is not null && parsed.Docs is not null) {
                    var results = new List<DefReference>();
                    foreach (var (uri, doc) in parsed.Docs) {
                        results.Clear();
                        ExtractDefReferencesInto(doc, uri, schema, results);
                        foreach (var defRef in results) {
                            index.AddDefReference(defRef);
                        }
                    }
                } else if (deferModDefRefs && parsed.Docs is not null) {
                    index._pendingModDocsForDefRefs = parsed.Docs;
                }
            }
        }

        sw.Stop();
        index.LoadElapsed = sw.Elapsed;
        return index;
    }

    public bool UpdateDocument(string uri, XmlDocument document, bool isFromMod = true, string sourceLabel = "Mod") {
        var filePath = Uri.TryCreate(uri, UriKind.Absolute, out var parsed) && parsed.IsFile
            ? parsed.LocalPath
            : uri;

        // Never overwrite vanilla/DLC Defs as Mod entries when user jumps into RimWorld/Data XMLs
        if (isFromMod && IsRimWorldDataPath(filePath)) {
            return false;
        }

        var fileName = Path.GetFileName(filePath);
        var newNamed = new List<NamedDefEntry>();
        var newDefs = new List<DefEntry>();
        var newParentRefs = isFromMod ? new List<ParentReference>() : null;

        ExtractDocumentTopLevel(document, uri, filePath, fileName, isFromMod, sourceLabel, newNamed, newDefs, newParentRefs);

        // Update concrete Defs
        var hadOldDefs = _defsByUri.ContainsKey(uri);
        if (hadOldDefs) {
            RemoveDocumentDefs(uri);
        }
        if (newDefs.Count > 0) {
            foreach (var def in newDefs) {
                AddDefEntry(def, trackByUri: true);
            }
        }
        if (hadOldDefs || newDefs.Count > 0) {
            DefVersion++;
        }

        if (isFromMod) {
            RemoveDocumentParentReferences(uri);
            if (newParentRefs is { Count: > 0 }) {
                foreach (var reference in newParentRefs) {
                    AddParentReference(reference);
                }
            }

            UpdateDocumentDefReferences(uri, document);
        }

        var hadOldNamed = _byUri.TryGetValue(uri, out var oldEntries) && oldEntries.Count > 0;
        if (!hadOldNamed && newNamed.Count == 0) {
            return false;
        }

        if (hadOldNamed && oldEntries is not null) {
            foreach (var old in oldEntries) {
                RemoveNamedEntry(old);
            }
            _byUri.Remove(uri);
        }

        foreach (var entry in newNamed) {
            AddNamedEntry(entry, trackByUri: true);
        }

        NamedDefVersion++;
        return true;
    }

    public bool RemoveDocument(string uri) {
        RemoveDocumentParentReferences(uri);
        RemoveDocumentDefReferences(uri);

        if (_defsByUri.ContainsKey(uri)) {
            RemoveDocumentDefs(uri);
            DefVersion++;
        }

        if (!_byUri.TryGetValue(uri, out var oldEntries) || oldEntries.Count == 0) {
            return false;
        }

        foreach (var old in oldEntries) {
            RemoveNamedEntry(old);
        }

        _byUri.Remove(uri);
        NamedDefVersion++;
        return true;
    }

    public NamedDefEntry? FindByName(string name) {
        if (!_byName.TryGetValue(name, out var slot) || slot.First is null) {
            return null;
        }

        // Prefer current Mod definition over vanilla/DLC if shadowed (matches XmlInheritance.GetBestParentFor)
        if (slot.First.IsFromMod) return slot.First;
        if (slot.Extra is not null) {
            foreach (var entry in slot.Extra) {
                if (entry.IsFromMod) return entry;
            }
        }

        return slot.First;
    }

    public IEnumerable<NamedDefEntry> GetAllNamedDefs() {
        foreach (var slot in _byName.Values) {
            if (slot.First is null) continue;
            if (slot.First.IsFromMod) {
                yield return slot.First;
                continue;
            }

            NamedDefEntry? modEntry = null;
            if (slot.Extra is not null) {
                foreach (var e in slot.Extra) {
                    if (e.IsFromMod) {
                        modEntry = e;
                        break;
                    }
                }
            }
            yield return modEntry ?? slot.First;
        }
    }

    public IReadOnlyList<ParentReference> FindParentReferences(string parentName) =>
        _refsByParentName.TryGetValue(parentName, out var list) ? list : [];

    public DefEntry? FindDef(string defName, IReadOnlySet<string> compatibleDefTagNames) {
        if (!_defsByDefName.TryGetValue(defName, out var slot) || slot.First is null) {
            return null;
        }

        DefEntry? fallback = null;
        if (compatibleDefTagNames.Contains(slot.First.DefTagName)) {
            if (slot.First.IsFromMod) return slot.First;
            fallback = slot.First;
        }

        if (slot.Extra is not null) {
            foreach (var entry in slot.Extra) {
                if (!compatibleDefTagNames.Contains(entry.DefTagName)) continue;
                if (entry.IsFromMod) return entry;
                fallback ??= entry;
            }
        }

        return fallback;
    }

    public DefEntry? FindDefSingleTag(string defName, string tagName) {
        if (!_defsByDefName.TryGetValue(defName, out var slot) || slot.First is null) {
            return null;
        }

        DefEntry? fallback = null;
        if (slot.First.DefTagName == tagName) {
            if (slot.First.IsFromMod) return slot.First;
            fallback = slot.First;
        }

        if (slot.Extra is not null) {
            foreach (var entry in slot.Extra) {
                if (entry.DefTagName != tagName) continue;
                if (entry.IsFromMod) return entry;
                fallback ??= entry;
            }
        }

        return fallback;
    }

    public IEnumerable<DefEntry> GetDefsByCompatibleTags(IReadOnlySet<string> compatibleDefTagNames) {
        var hasMod = false;
        HashSet<string>? seen = null;

        // Emit Mod entries first so they win over shadowed vanilla defNames
        foreach (var tagName in compatibleDefTagNames) {
            if (!_modDefsByTagName.TryGetValue(tagName, out var list)) continue;
            seen ??= new HashSet<string>(StringComparer.Ordinal);
            foreach (var entry in list) {
                if (seen.Add(entry.DefName)) {
                    hasMod = true;
                    yield return entry;
                }
            }
        }

        if (!hasMod && compatibleDefTagNames.Count == 1) {
            // Fast path: single tag with no mod defs -> deduplicate only if needed
            foreach (var tagName in compatibleDefTagNames) {
                if (!_vanillaDefsByTagName.TryGetValue(tagName, out var list)) continue;
                var vanillaSeen = new HashSet<string>(list.Count, StringComparer.Ordinal);
                foreach (var entry in list) {
                    if (vanillaSeen.Add(entry.DefName)) {
                        yield return entry;
                    }
                }
            }
            yield break;
        }

        seen ??= new HashSet<string>(StringComparer.Ordinal);
        foreach (var tagName in compatibleDefTagNames) {
            if (!_vanillaDefsByTagName.TryGetValue(tagName, out var list)) continue;
            foreach (var entry in list) {
                if (seen.Add(entry.DefName)) {
                    yield return entry;
                }
            }
        }
    }

    public IReadOnlyList<DefReference> FindDefReferences(string defName, IReadOnlySet<string> compatibleExpectedTags) {
        if (!_defRefsByDefName.TryGetValue(defName, out var list) || list.Count == 0) {
            return [];
        }

        var results = new List<DefReference>(list.Count);
        foreach (var r in list) {
            if (compatibleExpectedTags.Contains(r.ExpectedDefTagName)) {
                results.Add(r);
            }
        }
        return results;
    }

    public ParentChainResolution ResolveParentChain(XmlElement defElement) {
        var parentName = GetAttrValue(defElement, "ParentName");
        if (string.IsNullOrWhiteSpace(parentName)) {
            return EmptyCompleteChain;
        }

        var ancestors = new List<NamedDefEntry>(4);
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var selfName = GetAttrValue(defElement, "Name");
        if (!string.IsNullOrWhiteSpace(selfName)) {
            visited.Add(selfName);
        }

        var currentParentName = parentName;
        while (!string.IsNullOrWhiteSpace(currentParentName)) {
            if (!visited.Add(currentParentName)) {
                return new ParentChainResolution(ancestors, IsComplete: false, HasCycle: true, CycleTarget: currentParentName);
            }

            var parentEntry = FindByName(currentParentName);
            if (parentEntry is null) {
                return new ParentChainResolution(ancestors, IsComplete: false, HasCycle: false, CycleTarget: null);
            }

            ancestors.Add(parentEntry);
            currentParentName = parentEntry.ParentName;
        }

        return new ParentChainResolution(ancestors, IsComplete: true, HasCycle: false, CycleTarget: null);
    }

    public InheritedFieldValue? ResolveInheritedScalarValue(
        XmlElement defElement,
        IReadOnlyList<XmlElement> elementPathFromDef,
        out bool chainResolved) {
        chainResolved = true;

        if (HasInheritFalse(defElement)) {
            return null;
        }
        for (var i = 0; i < elementPathFromDef.Count; i++) {
            if (HasInheritFalse(elementPathFromDef[i])) {
                return null;
            }
        }

        var resolution = ResolveParentChain(defElement);
        if (resolution.HasCycle) {
            chainResolved = false;
            return null;
        }

        var fieldNames = new string[elementPathFromDef.Count];
        for (var i = 0; i < elementPathFromDef.Count; i++) {
            fieldNames[i] = elementPathFromDef[i].Name;
        }

        return ResolveInheritedScalarValue(resolution, cutOffInSelf: false, fieldNames, out chainResolved);
    }

    internal InheritedFieldValue? ResolveInheritedScalarValue(
        ParentChainResolution resolution,
        bool cutOffInSelf,
        IReadOnlyList<string> fieldNames,
        out bool chainResolved) {
        chainResolved = true;
        if (cutOffInSelf) {
            return null;
        }

        if (resolution.HasCycle) {
            chainResolved = false;
            return null;
        }

        var ancestors = resolution.Ancestors;
        for (var i = 0; i < ancestors.Count; i++) {
            var ancestor = ancestors[i];
            var match = FindDescendantAlongPath(ancestor.Element, fieldNames, out var cutOffByInheritFalse);
            if (match is not null) {
                if (!match.HasChildren && !match.HasOmittedChildren && !match.IsSelfClosing && !HasIsNullTrue(match)) {
                    return new InheritedFieldValue(
                        match.InnerText ?? "",
                        ancestor.Name,
                        ancestor.SourceLabel);
                }

                // Ancestor set it to null/empty/non-scalar, so stop walking further up
                return null;
            }

            if (cutOffByInheritFalse) {
                return null;
            }
        }

        chainResolved = resolution.IsComplete;
        return null;
    }

    public InheritedFieldValue? ResolveInheritedScalarByFieldPath(
        XmlElement defElement,
        IReadOnlyList<XmlElement> parentPathFromDef,
        string childFieldName) {
        if (HasInheritFalse(defElement)) return null;
        for (var i = 0; i < parentPathFromDef.Count; i++) {
            if (HasInheritFalse(parentPathFromDef[i])) return null;
        }

        var resolution = ResolveParentChain(defElement);
        if (resolution.HasCycle) return null;

        var fieldNames = new string[parentPathFromDef.Count + 1];
        for (var i = 0; i < parentPathFromDef.Count; i++) {
            fieldNames[i] = parentPathFromDef[i].Name;
        }
        fieldNames[^1] = childFieldName;

        return ResolveInheritedScalarValue(resolution, cutOffInSelf: false, fieldNames, out _);
    }

    /// <summary>
    /// Resolves all inherited direct scalar children of the container at <paramref name="parentPathFromDef"/>
    /// in a single walk of the ancestor chain (O(ancestors * children) instead of O(fields * ancestors * children)).
    /// </summary>
    internal void CollectInheritedDirectScalars(
        XmlElement defElement,
        IReadOnlyList<XmlElement> parentPathFromDef,
        Dictionary<string, InheritedFieldValue?> results) {
        if (HasInheritFalse(defElement)) return;
        for (var i = 0; i < parentPathFromDef.Count; i++) {
            if (HasInheritFalse(parentPathFromDef[i])) return;
        }

        var resolution = ResolveParentChain(defElement);
        if (resolution.HasCycle || resolution.Ancestors.Count == 0) return;

        string[]? parentFieldNames = null;
        if (parentPathFromDef.Count > 0) {
            parentFieldNames = new string[parentPathFromDef.Count];
            for (var i = 0; i < parentPathFromDef.Count; i++) {
                parentFieldNames[i] = parentPathFromDef[i].Name;
            }
        }

        var ancestors = resolution.Ancestors;
        for (var a = 0; a < ancestors.Count; a++) {
            var ancestor = ancestors[a];
            XmlElement? container;
            bool cutOff;
            if (parentFieldNames is null) {
                container = ancestor.Element;
                cutOff = HasInheritFalse(container);
            } else {
                container = FindDescendantAlongPath(ancestor.Element, parentFieldNames, out cutOff);
            }

            if (container is not null && container.HasChildren) {
                var children = container.Children;
                for (var c = 0; c < children.Count; c++) {
                    var child = children[c];
                    if (!child.IsOpenTagComplete || string.IsNullOrEmpty(child.Name)) continue;
                    if (results.ContainsKey(child.Name)) continue;

                    if (!child.HasChildren && !child.HasOmittedChildren && !child.IsSelfClosing && !HasIsNullTrue(child)) {
                        results[child.Name] = new InheritedFieldValue(
                            child.InnerText ?? "",
                            ancestor.Name,
                            ancestor.SourceLabel);
                    } else {
                        // Blocked by non-scalar / IsNull / self-closing in closer ancestor
                        results[child.Name] = null;
                    }
                }
            }

            if (cutOff) {
                break;
            }
        }
    }

    private static (List<NamedDefEntry> NamedDefs, List<DefEntry> Defs) ScanVanillaFilesInParallel(
        List<(string FilePath, string SourceLabel)> targets) {
        // Index-addressed per-file buckets preserve deterministic Core-first ordering with zero merge lock contention
        var perFile = new (List<NamedDefEntry>? Named, List<DefEntry>? Defs)[targets.Count];

        Parallel.For(
            0,
            targets.Count,
            () => new Dictionary<string, string>(256, StringComparer.Ordinal),
            (i, _, intern) => {
                var target = targets[i];
                try {
                    var fileNamed = new List<NamedDefEntry>();
                    var fileDefs = new List<DefEntry>();
                    FastVanillaXmlScanner.ScanFile(
                        target.FilePath,
                        target.SourceLabel,
                        intern,
                        fileNamed,
                        fileDefs);
                    if (fileNamed.Count > 0 || fileDefs.Count > 0) {
                        perFile[i] = (
                            fileNamed.Count > 0 ? fileNamed : null,
                            fileDefs.Count > 0 ? fileDefs : null);
                    }
                } catch {
                    // Skip unreadable XML files gracefully
                }
                return intern;
            },
            _ => { });

        var allNamed = new List<NamedDefEntry>(1024);
        var allDefs = new List<DefEntry>(16384);
        for (var i = 0; i < perFile.Length; i++) {
            var (named, defs) = perFile[i];
            if (named is not null) allNamed.AddRange(named);
            if (defs is not null) allDefs.AddRange(defs);
        }

        return (allNamed, allDefs);
    }

    private static (List<NamedDefEntry> NamedDefs, List<DefEntry> Defs, List<ParentReference> ParentRefs, List<(string Uri, XmlDocument Doc)>? Docs)
        ParseModFilesInParallel(
            List<(string FilePath, string SourceLabel)> targets,
            bool captureDocs) {
        var perFile = new (List<NamedDefEntry>? Named, List<DefEntry>? Defs, List<ParentReference>? ParentRefs, (string Uri, XmlDocument Doc)? Doc)[targets.Count];

        Parallel.For(0, targets.Count, i => {
            var target = targets[i];
            try {
                var text = File.ReadAllText(target.FilePath);
                if (!text.Contains("<Defs", StringComparison.Ordinal)) {
                    return;
                }

                var doc = XmlParser.Parse(text);
                var uri = new Uri(target.FilePath).AbsoluteUri;
                var fileName = Path.GetFileName(target.FilePath);

                var localNamed = new List<NamedDefEntry>();
                var localDefs = new List<DefEntry>();
                var localParentRefs = new List<ParentReference>();
                ExtractDocumentTopLevel(doc, uri, target.FilePath, fileName, isFromMod: true, target.SourceLabel,
                    localNamed, localDefs, localParentRefs);

                perFile[i] = (
                    localNamed.Count > 0 ? localNamed : null,
                    localDefs.Count > 0 ? localDefs : null,
                    localParentRefs.Count > 0 ? localParentRefs : null,
                    captureDocs ? (uri, doc) : null);
            } catch {
                // Skip unreadable XML files gracefully
            }
        });

        var allNamed = new List<NamedDefEntry>();
        var allDefs = new List<DefEntry>();
        var allParentRefs = new List<ParentReference>();
        var allDocs = captureDocs ? new List<(string Uri, XmlDocument Doc)>(targets.Count) : null;

        for (var i = 0; i < perFile.Length; i++) {
            var (named, defs, parentRefs, doc) = perFile[i];
            if (named is not null) allNamed.AddRange(named);
            if (defs is not null) allDefs.AddRange(defs);
            if (parentRefs is not null) allParentRefs.AddRange(parentRefs);
            if (doc is not null) allDocs!.Add(doc.Value);
        }

        return (allNamed, allDefs, allParentRefs, allDocs);
    }

    private static XmlElement? FindDescendantAlongPath(
        XmlElement root,
        IReadOnlyList<string> fieldNames,
        out bool cutOffByInheritFalse) {
        cutOffByInheritFalse = HasInheritFalse(root);
        var current = root;

        for (var i = 0; i < fieldNames.Count; i++) {
            if (!current.HasChildren) {
                return null;
            }
            var segment = fieldNames[i];
            XmlElement? next = null;
            var children = current.Children;
            for (var c = 0; c < children.Count; c++) {
                var child = children[c];
                if (child.IsOpenTagComplete && child.Name == segment) {
                    next = child;
                    break;
                }
            }

            if (next is null) {
                return null;
            }

            if (HasInheritFalse(next)) {
                cutOffByInheritFalse = true;
            }

            current = next;
        }

        return current;
    }

    private void AddNamedEntry(NamedDefEntry entry, bool trackByUri) {
        ref var slot = ref CollectionsMarshal.GetValueRefOrAddDefault(_byName, entry.Name, out _);
        slot.Add(entry);

        if (trackByUri) {
            if (!_byUri.TryGetValue(entry.Uri, out var uriList)) {
                uriList = [];
                _byUri[entry.Uri] = uriList;
            }
            uriList.Add(entry);
        }
    }

    private void RemoveNamedEntry(NamedDefEntry entry) {
        ref var slot = ref CollectionsMarshal.GetValueRefOrNullRef(_byName, entry.Name);
        if (!System.Runtime.CompilerServices.Unsafe.IsNullRef(ref slot)) {
            slot.Remove(entry);
            if (slot.IsEmpty) {
                _byName.Remove(entry.Name);
            }
        }
    }

    private void RemoveDocumentDefs(string uri) {
        if (!_defsByUri.TryGetValue(uri, out var oldDefs)) return;

        foreach (var old in oldDefs) {
            ref var slot = ref CollectionsMarshal.GetValueRefOrNullRef(_defsByDefName, old.DefName);
            if (!System.Runtime.CompilerServices.Unsafe.IsNullRef(ref slot)) {
                slot.Remove(old);
                if (slot.IsEmpty) _defsByDefName.Remove(old.DefName);
            }

            var tagDict = old.IsFromMod ? _modDefsByTagName : _vanillaDefsByTagName;
            if (tagDict.TryGetValue(old.DefTagName, out var byTag)) {
                // Swap-remove using reference equality first for O(1) removal in mod lists
                for (var i = 0; i < byTag.Count; i++) {
                    if (ReferenceEquals(byTag[i], old) || byTag[i] == old) {
                        byTag[i] = byTag[^1];
                        byTag.RemoveAt(byTag.Count - 1);
                        break;
                    }
                }
                if (byTag.Count == 0) tagDict.Remove(old.DefTagName);
            }
        }

        _defsByUri.Remove(uri);
    }

    private void AddDefEntry(DefEntry def, bool trackByUri) {
        ref var slot = ref CollectionsMarshal.GetValueRefOrAddDefault(_defsByDefName, def.DefName, out _);
        slot.Add(def);

        var tagDict = def.IsFromMod ? _modDefsByTagName : _vanillaDefsByTagName;
        if (!tagDict.TryGetValue(def.DefTagName, out var byTag)) {
            byTag = [];
            tagDict[def.DefTagName] = byTag;
        }
        byTag.Add(def);

        if (trackByUri) {
            if (!_defsByUri.TryGetValue(def.Uri, out var byUri)) {
                byUri = [];
                _defsByUri[def.Uri] = byUri;
            }
            byUri.Add(def);
        }
    }

    private void RemoveDocumentParentReferences(string uri) {
        if (!_refsByUri.TryGetValue(uri, out var oldRefs)) return;

        foreach (var old in oldRefs) {
            if (_refsByParentName.TryGetValue(old.ParentName, out var list)) {
                list.Remove(old);
                if (list.Count == 0) {
                    _refsByParentName.Remove(old.ParentName);
                }
            }
        }

        _refsByUri.Remove(uri);
    }

    private void AddParentReference(ParentReference reference) {
        if (!_refsByParentName.TryGetValue(reference.ParentName, out var byName)) {
            byName = [];
            _refsByParentName[reference.ParentName] = byName;
        }
        byName.Add(reference);

        if (!_refsByUri.TryGetValue(reference.Uri, out var byUri)) {
            byUri = [];
            _refsByUri[reference.Uri] = byUri;
        }
        byUri.Add(reference);
    }

    private void UpdateDocumentDefReferences(string uri, XmlDocument document) {
        RemoveDocumentDefReferences(uri);
        if (_schema is null) return;

        var results = new List<DefReference>();
        ExtractDefReferencesInto(document, uri, _schema, results);
        foreach (var reference in results) {
            AddDefReference(reference);
        }
    }

    private void RemoveDocumentDefReferences(string uri) {
        if (!_defRefsByUri.TryGetValue(uri, out var oldRefs)) return;

        foreach (var old in oldRefs) {
            if (_defRefsByDefName.TryGetValue(old.DefName, out var list)) {
                list.Remove(old);
                if (list.Count == 0) {
                    _defRefsByDefName.Remove(old.DefName);
                }
            }
        }

        _defRefsByUri.Remove(uri);
    }

    private void AddDefReference(DefReference reference) {
        if (!_defRefsByDefName.TryGetValue(reference.DefName, out var byName)) {
            byName = [];
            _defRefsByDefName[reference.DefName] = byName;
        }
        byName.Add(reference);

        if (!_defRefsByUri.TryGetValue(reference.Uri, out var byUri)) {
            byUri = [];
            _defRefsByUri[reference.Uri] = byUri;
        }
        byUri.Add(reference);
    }

    private static void ExtractDocumentTopLevel(
        XmlDocument doc,
        string uri,
        string filePath,
        string fileName,
        bool isFromMod,
        string sourceLabel,
        List<NamedDefEntry> namedOut,
        List<DefEntry> defsOut,
        List<ParentReference>? parentRefsOut) {
        var root = doc.Root;
        if (root is null || root.Name != "Defs") return;

        var children = root.Children;
        for (var i = 0; i < children.Count; i++) {
            var defElement = children[i];
            if (!defElement.IsOpenTagComplete || string.IsNullOrEmpty(defElement.Name)) continue;

            XmlAttribute? nameAttr = null;
            XmlAttribute? parentAttr = null;
            var isAbstract = false;

            if (defElement.HasAttributes) {
                var attrs = defElement.Attributes;
                for (var a = 0; a < attrs.Count; a++) {
                    var attr = attrs[a];
                    if (attr.Name.Equals("Name", StringComparison.OrdinalIgnoreCase)) {
                        nameAttr ??= attr;
                    } else if (attr.Name.Equals("ParentName", StringComparison.OrdinalIgnoreCase)) {
                        parentAttr ??= attr;
                    } else if (attr.Name.Equals("Abstract", StringComparison.OrdinalIgnoreCase)) {
                        isAbstract = attr.Value.Equals("true", StringComparison.OrdinalIgnoreCase);
                    }
                }
            }

            var parentName = parentAttr is not null && !string.IsNullOrWhiteSpace(parentAttr.Value)
                ? parentAttr.Value
                : null;

            if (parentRefsOut is not null && parentName is not null) {
                parentRefsOut.Add(new ParentReference(
                    parentName,
                    uri,
                    doc.Source.GetRange(parentAttr!.ValueSpan ?? parentAttr.FullSpan)));
            }

            if (nameAttr is not null && !string.IsNullOrWhiteSpace(nameAttr.Value)) {
                namedOut.Add(new NamedDefEntry(
                    Name: nameAttr.Value,
                    ParentName: parentName,
                    DefTagName: defElement.Name,
                    IsAbstract: isAbstract,
                    IsFromMod: isFromMod,
                    SourceLabel: sourceLabel,
                    Uri: uri,
                    FilePath: filePath,
                    NameRange: doc.Source.GetRange(nameAttr.ValueSpan ?? nameAttr.FullSpan),
                    Element: defElement) {
                    CachedFileName = fileName
                });
            }

            if (!isAbstract && defElement.HasChildren) {
                XmlElement? defNameElem = null;
                XmlElement? labelElem = null;
                var defChildren = defElement.Children;
                for (var c = 0; c < defChildren.Count; c++) {
                    var child = defChildren[c];
                    if (!child.IsOpenTagComplete) continue;
                    if (defNameElem is null && child.Name == "defName") {
                        defNameElem = child;
                        if (labelElem is not null) break;
                    } else if (labelElem is null && child.Name == "label") {
                        labelElem = child;
                        if (defNameElem is not null) break;
                    }
                }

                if (defNameElem is not null && !string.IsNullOrWhiteSpace(defNameElem.InnerText)) {
                    defsOut.Add(new DefEntry(
                        DefName: defNameElem.InnerText,
                        DefTagName: defElement.Name,
                        Label: string.IsNullOrWhiteSpace(labelElem?.InnerText) ? null : labelElem.InnerText,
                        IsFromMod: isFromMod,
                        SourceLabel: sourceLabel,
                        Uri: uri,
                        FilePath: filePath,
                        DefNameRange: doc.Source.GetRange(defNameElem.InnerTextSpan ?? defNameElem.NameSpan)) {
                        CachedFileName = fileName
                    });
                }
            }
        }
    }

    private static void ExtractDefReferencesInto(
        XmlDocument doc,
        string uri,
        SchemaRegistry schema,
        List<DefReference> results) {
        var root = doc.Root;
        if (root is null || root.Name != schema.RootElementName) return;

        CollectDefReferencesRecursive(root, schema.RootType, doc, uri, schema, results);
    }

    private static void CollectDefReferencesRecursive(
        XmlElement element,
        SchemaType declaredType,
        XmlDocument doc,
        string uri,
        SchemaRegistry schema,
        List<DefReference> results) {
        if (!element.IsOpenTagComplete) return;

        var effectiveType = declaredType;
        if (element.HasAttributes) {
            var classAttr = GetAttr(element, "Class");
            if (classAttr is not null && !string.IsNullOrWhiteSpace(classAttr.Value)) {
                effectiveType = schema.ResolveType(classAttr.Value) ?? SchemaType.Opaque(classAttr.Value);
            }
        }

        switch (effectiveType.Kind) {
            case SchemaTypeKind.DefRef:
                if (!element.HasChildren && !element.IsSelfClosing &&
                    !string.IsNullOrWhiteSpace(element.InnerText)) {
                    results.Add(new DefReference(
                        element.InnerText,
                        effectiveType.Name,
                        uri,
                        doc.Source.GetRange(element.InnerTextSpan ?? element.NameSpan)));
                }
                break;

            case SchemaTypeKind.Object: {
                if (!element.HasChildren) break;
                var children = element.Children;
                for (var i = 0; i < children.Count; i++) {
                    var child = children[i];
                    if (!child.IsOpenTagComplete || string.IsNullOrEmpty(child.Name)) continue;
                    if (effectiveType.TryResolveField(child.Name, out var childField, out _)) {
                        var childKind = childField.Type.Kind;
                        // Fast skip for scalar non-DefRef leaf fields that have no Class override
                        if (childKind is SchemaTypeKind.String or SchemaTypeKind.Int or SchemaTypeKind.Float or SchemaTypeKind.Bool or SchemaTypeKind.Enum or SchemaTypeKind.Opaque
                            && !child.HasAttributes) {
                            continue;
                        }
                        CollectDefReferencesRecursive(child, childField.Type, doc, uri, schema, results);
                    }
                }
                break;
            }

            case SchemaTypeKind.List when effectiveType.ItemType is not null && effectiveType.ItemType.Kind != SchemaTypeKind.Opaque: {
                if (!element.HasChildren) break;
                var itemName = effectiveType.ItemElementName;
                var itemType = effectiveType.ItemType;
                var children = element.Children;
                for (var i = 0; i < children.Count; i++) {
                    var child = children[i];
                    if (!child.IsOpenTagComplete || child.Name != itemName) continue;
                    CollectDefReferencesRecursive(child, itemType, doc, uri, schema, results);
                }
                break;
            }
        }
    }

    private static void CollectXmlFiles(
        string defsDir,
        string sourceLabel,
        List<(string FilePath, string SourceLabel)> targets) {
        if (!Directory.Exists(defsDir)) return;

        var files = Directory.GetFiles(defsDir, "*.xml", SearchOption.AllDirectories);
        Array.Sort(files, StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < files.Length; i++) {
            targets.Add((files[i], sourceLabel));
        }
    }

    private static string? FindBestVersionedDefsDir(string workspaceRoot, string? gameMajorMinor) {
        if (!string.IsNullOrWhiteSpace(gameMajorMinor)) {
            var exact = Path.Combine(workspaceRoot, gameMajorMinor, "Defs");
            if (Directory.Exists(exact)) return exact;
        }

        var versioned = new List<(Version Version, string Dir)>();
        foreach (var dir in Directory.EnumerateDirectories(workspaceRoot)) {
            var name = Path.GetFileName(dir);
            if (!VersionFolderRegex().IsMatch(name)) continue;
            if (!Version.TryParse(name, out var version)) continue;

            var defsDir = Path.Combine(dir, "Defs");
            if (Directory.Exists(defsDir)) {
                versioned.Add((version, defsDir));
            }
        }

        return versioned
            .OrderByDescending(v => v.Version)
            .Select(v => v.Dir)
            .FirstOrDefault();
    }

    private bool IsRimWorldDataPath(string filePath) {
        if (string.IsNullOrWhiteSpace(_rimWorldDataDir)) return false;
        try {
            var full = Path.GetFullPath(filePath);
            return full.StartsWith(_rimWorldDataDir, StringComparison.OrdinalIgnoreCase);
        } catch {
            return false;
        }
    }

    internal static XmlAttribute? GetAttr(XmlElement element, string name) {
        if (!element.HasAttributes) return null;
        var attrs = element.Attributes;
        for (var i = 0; i < attrs.Count; i++) {
            if (attrs[i].Name.Equals(name, StringComparison.OrdinalIgnoreCase)) {
                return attrs[i];
            }
        }
        return null;
    }

    internal static string? GetAttrValue(XmlElement element, string name) =>
        GetAttr(element, name)?.Value;

    internal static bool HasInheritFalse(XmlElement element) =>
        element.HasAttributes &&
        string.Equals(GetAttrValue(element, "Inherit"), "false", StringComparison.OrdinalIgnoreCase);

    internal static bool HasIsNullTrue(XmlElement element) =>
        element.HasAttributes &&
        string.Equals(GetAttrValue(element, "IsNull"), "true", StringComparison.OrdinalIgnoreCase);

    [GeneratedRegex(@"^\d+\.\d+$")]
    private static partial Regex VersionFolderRegex();
}
