using System.Diagnostics;
using Papyra.Server.Schema;
using Papyra.Server.Text;
using Papyra.Server.Xml;

namespace Papyra.Server.RimWorld;

internal readonly record struct LazyElementSlice(byte[] Data, int Offset, int Length, string[] Strings);

public sealed class NamedDefEntry {
    private XmlElement? _element;
    private LazyElementSlice? _lazy;

    public string Name { get; }
    public string? ParentName { get; }
    public string DefTagName { get; }
    public bool IsAbstract { get; }
    public bool IsFromMod { get; }
    public string SourceLabel { get; }
    public string Uri { get; }
    public string FilePath { get; }
    public string FileName { get; }
    public TextRange NameRange { get; }

    public XmlElement Element {
        get {
            if (Volatile.Read(ref _element) is { } el) return el;
            var slice = _lazy;
            if (slice is null) return Volatile.Read(ref _element)!;
            var built = VanillaXmlCache.DeserializeElementTree(slice.Value);
            var existing = Interlocked.CompareExchange(ref _element, built, null);
            _lazy = null;
            return existing ?? built;
        }
    }

    public NamedDefEntry(
        string name, string? parentName, string defTagName, bool isAbstract, bool isFromMod,
        string sourceLabel, string uri, string filePath, string fileName, TextRange nameRange, XmlElement element)
        : this(name, parentName, defTagName, isAbstract, isFromMod, sourceLabel, uri, filePath, fileName, nameRange) =>
        _element = element;

    internal NamedDefEntry(
        string name, string? parentName, string defTagName, bool isAbstract, bool isFromMod,
        string sourceLabel, string uri, string filePath, string fileName, TextRange nameRange, LazyElementSlice lazy)
        : this(name, parentName, defTagName, isAbstract, isFromMod, sourceLabel, uri, filePath, fileName, nameRange) =>
        _lazy = lazy;

    private NamedDefEntry(
        string name, string? parentName, string defTagName, bool isAbstract, bool isFromMod,
        string sourceLabel, string uri, string filePath, string fileName, TextRange nameRange) {
        Name = name;
        ParentName = parentName;
        DefTagName = defTagName;
        IsAbstract = isAbstract;
        IsFromMod = isFromMod;
        SourceLabel = sourceLabel;
        Uri = uri;
        FilePath = filePath;
        FileName = fileName;
        NameRange = nameRange;
    }
}

public sealed record DefEntry(
    string DefName,
    string DefTagName,
    string? Label,
    bool IsFromMod,
    string SourceLabel,
    string Uri,
    string FilePath,
    string FileName,
    TextRange DefNameRange);

public sealed record InheritedFieldValue(string Value, string SourceName, string SourceLabel);

public sealed record SourceLocation(string Uri, TextRange Range);

public sealed record ParentChainResolution(
    IReadOnlyList<NamedDefEntry> Ancestors,
    bool IsComplete,
    string? CycleTarget = null) {
    public bool HasCycle => CycleTarget is not null;
}

public sealed class DefInheritanceIndex {
    private static readonly ParentChainResolution EmptyCompleteChain = new([], IsComplete: true);

    // Read-only layer (vanilla/DLC + dependency mods) stays out of _modDocs so FindReferences scans only the current mod.
    private Dictionary<string, NamedDefEntry> _vanillaByName = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<NamedDefEntry>> _modByName = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<NamedDefEntry>> _modNamedByUri = new(StringComparer.Ordinal);

    private readonly Dictionary<string, Dictionary<string, DefEntry>> _vanillaDefsByTag = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<DefEntry>> _modDefsByTag = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<DefEntry>> _modDefsByUri = new(StringComparer.Ordinal);

    // Parsed current-mod <Defs> documents kept for FindReferences and CLI reuse.
    private readonly Dictionary<string, XmlDocument> _modDocs = new(StringComparer.Ordinal);

    private readonly List<string> _readOnlyRoots = [];

    public int VanillaNamedDefCount { get; private set; }
    public int ModNamedDefCount { get; private set; }
    public int VanillaDefCount { get; private set; }
    public int ModDefCount { get; private set; }
    public bool UsedVanillaCache { get; private set; }
    public TimeSpan LoadElapsed { get; private set; }
    public int NamedDefVersion { get; private set; }
    public int DefVersion { get; private set; }

    public static DefInheritanceIndex Load(
        RimWorldEnvironment env,
        string? workspaceRoot,
        IReadOnlyList<string>? dependencyModDirs = null,
        IReadOnlyList<string>? extraModDefDirs = null,
        string? cacheDirectory = null) {
        var sw = Stopwatch.StartNew();
        var index = new DefInheritanceIndex();

        var fullRimWorldRoot = Path.GetFullPath(env.RimWorldRoot);
        var dataDir = Path.Combine(fullRimWorldRoot, "Data");
        index._readOnlyRoots.Add(dataDir.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar);

        var expansionDirs = Directory.Exists(dataDir)
            ? Directory.EnumerateDirectories(dataDir)
                .OrderBy(d => Path.GetFileName(d).Equals("Core", StringComparison.OrdinalIgnoreCase) ? 0 : 1)
                .ThenBy(d => Path.GetFileName(d), StringComparer.OrdinalIgnoreCase)
                .ToArray()
            : [];

        var expansionNames = expansionDirs.Select(Path.GetFileName).OfType<string>().ToArray();
        var cacheDir = cacheDirectory ?? VanillaXmlCache.GetDefaultCacheDirectory();
        var cacheKey = VanillaXmlCache.BuildCacheKey(fullRimWorldRoot, expansionNames);
        var cachePath = VanillaXmlCache.GetCacheFilePath(cacheDir, fullRimWorldRoot);

        List<NamedDefEntry> vanillaNamed;
        List<DefEntry> vanillaDefs;
        if (VanillaXmlCache.TryRead(cachePath, cacheKey, out var cachedNamed, out var cachedDefs)) {
            index.UsedVanillaCache = true;
            vanillaNamed = cachedNamed;
            vanillaDefs = cachedDefs;
        } else {
            var targets = new List<(string FilePath, string SourceLabel)>(512);
            foreach (var expDir in expansionDirs) {
                CollectXmlFiles(Path.Combine(expDir, "Defs"), Path.GetFileName(expDir), targets);
            }

            (vanillaNamed, vanillaDefs) = ScanVanillaFilesInParallel(targets);
            if (vanillaNamed.Count > 0 || vanillaDefs.Count > 0) {
                VanillaXmlCache.TryWrite(cachePath, cacheKey, vanillaNamed, vanillaDefs);
            }
        }

        index._vanillaByName = new Dictionary<string, NamedDefEntry>(vanillaNamed.Count + 16, StringComparer.Ordinal);
        foreach (var entry in vanillaNamed) {
            index._vanillaByName.TryAdd(entry.Name, entry);
            index.VanillaNamedDefCount++;
        }

        foreach (var def in vanillaDefs) {
            if (index.AddVanillaDef(def)) index.VanillaDefCount++;
        }

        // Dependency mod Defs overwrite vanilla keys in the read-only layer and stay out of VanillaXmlCache.
        if (dependencyModDirs is { Count: > 0 }) {
            var depTargets = new List<(string FilePath, string SourceLabel)>();
            var seenDepDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var depModDir in dependencyModDirs) {
                if (string.IsNullOrWhiteSpace(depModDir) || !Directory.Exists(depModDir)) continue;
                var fullDep = Path.GetFullPath(depModDir);
                if (!seenDepDirs.Add(fullDep)) continue;

                index._readOnlyRoots.Add(PapyraConfig.EnsureTrailingSeparator(fullDep));
                var label = RimWorldLocator.ReadModDisplayName(fullDep);
                foreach (var defDir in RimWorldLocator.FindModDefDirs(fullDep, env.GameVersion)) {
                    CollectXmlFiles(defDir, label, depTargets);
                }
            }

            if (depTargets.Count > 0) {
                var (depNamed, depDefs) = ScanVanillaFilesInParallel(depTargets);
                foreach (var entry in depNamed) {
                    if (!index._vanillaByName.ContainsKey(entry.Name)) index.VanillaNamedDefCount++;
                    index._vanillaByName[entry.Name] = entry;
                }

                foreach (var def in depDefs) {
                    if (index.AddVanillaDef(def, overwrite: true)) index.VanillaDefCount++;
                }
            }
        }

        var modTargets = new List<(string FilePath, string SourceLabel)>();
        var seenModDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void CollectModDir(string dir) {
            if (seenModDirs.Add(Path.GetFullPath(dir))) CollectXmlFiles(dir, "Mod", modTargets);
        }

        if (!string.IsNullOrWhiteSpace(workspaceRoot) && Directory.Exists(workspaceRoot)) {
            foreach (var dir in RimWorldLocator.FindModDefDirs(workspaceRoot, env.GameVersion)) {
                CollectModDir(dir);
            }
        }

        if (extraModDefDirs is { Count: > 0 }) {
            foreach (var dir in extraModDefDirs) {
                if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir)) CollectModDir(dir);
            }
        }

        if (modTargets.Count > 0) {
            foreach (var (uri, doc, named, defs) in ParseModFilesInParallel(modTargets)) {
                index._modDocs[uri] = doc;
                foreach (var entry in named) {
                    index.AddModNamed(entry);
                    index.ModNamedDefCount++;
                }

                foreach (var def in defs) {
                    index.AddModDef(def);
                    index.ModDefCount++;
                }
            }
        }

        sw.Stop();
        index.LoadElapsed = sw.Elapsed;
        return index;
    }

    public bool UpdateDocument(string uri, XmlDocument document, bool isFromMod = true, string sourceLabel = "Mod") {
        var filePath = TryUriToLocalPath(uri);
        if (isFromMod && filePath is not null && IsReadOnlyPath(filePath)) return false;

        var displayPath = filePath ?? uri;
        var fileName = filePath is not null ? Path.GetFileName(filePath) : uri;
        var newNamed = new List<NamedDefEntry>();
        var newDefs = new List<DefEntry>();
        ExtractDocumentTopLevel(document, uri, displayPath, fileName, isFromMod, sourceLabel, newNamed, newDefs);

        if (!isFromMod) {
            foreach (var entry in newNamed) _vanillaByName.TryAdd(entry.Name, entry);
            foreach (var def in newDefs) AddVanillaDef(def);
            if (newDefs.Count > 0) DefVersion++;
            if (newNamed.Count > 0) NamedDefVersion++;
            return newNamed.Count > 0;
        }

        if (document.Root?.Name == "Defs") _modDocs[uri] = document;
        else _modDocs.Remove(uri);

        var hadDefs = RemoveModDefs(uri);
        foreach (var def in newDefs) AddModDef(def);
        if (hadDefs || newDefs.Count > 0) DefVersion++;

        var hadNamed = RemoveModNamed(uri);
        foreach (var entry in newNamed) AddModNamed(entry);
        if (!hadNamed && newNamed.Count == 0) return false;

        NamedDefVersion++;
        return true;
    }

    internal bool TryGetModDocument(string uri, out XmlDocument document) => _modDocs.TryGetValue(uri, out document!);

    internal static string? TryUriToLocalPath(string? uri) {
        if (string.IsNullOrWhiteSpace(uri)) return null;
        if (Uri.TryCreate(uri, UriKind.Absolute, out var parsed)) {
            return parsed.IsFile ? parsed.LocalPath : null;
        }

        return Path.IsPathRooted(uri) ? uri : null;
    }

    public bool RemoveDocument(string uri) {
        _modDocs.Remove(uri);
        if (RemoveModDefs(uri)) DefVersion++;
        if (!RemoveModNamed(uri)) return false;
        NamedDefVersion++;
        return true;
    }

    public NamedDefEntry? FindByName(string name) =>
        _modByName.TryGetValue(name, out var modList) && modList.Count > 0
            ? modList[0]
            : _vanillaByName.GetValueOrDefault(name);

    public IEnumerable<NamedDefEntry> GetAllNamedDefs() {
        foreach (var modList in _modByName.Values) {
            if (modList.Count > 0) yield return modList[0];
        }

        foreach (var (name, entry) in _vanillaByName) {
            if (!_modByName.ContainsKey(name)) yield return entry;
        }
    }

    public DefEntry? FindDef(string defName, IReadOnlySet<string> compatibleDefTagNames) {
        foreach (var tag in compatibleDefTagNames) {
            if (FindModDef(tag, defName) is { } modDef) return modDef;
        }

        foreach (var tag in compatibleDefTagNames) {
            if (_vanillaDefsByTag.TryGetValue(tag, out var dict) && dict.TryGetValue(defName, out var def)) return def;
        }

        return null;
    }

    public DefEntry? FindDefSingleTag(string defName, string tagName) =>
        FindModDef(tagName, defName) ??
        (_vanillaDefsByTag.TryGetValue(tagName, out var dict) ? dict.GetValueOrDefault(defName) : null);

    public IEnumerable<DefEntry> GetDefsByCompatibleTags(IReadOnlySet<string> compatibleDefTagNames) {
        HashSet<string>? seen = null;
        foreach (var tag in compatibleDefTagNames) {
            if (!_modDefsByTag.TryGetValue(tag, out var list)) continue;
            seen ??= new HashSet<string>(StringComparer.Ordinal);
            foreach (var d in list) {
                if (seen.Add(d.DefName)) yield return d;
            }
        }

        if (seen is null && compatibleDefTagNames.Count == 1) {
            foreach (var tag in compatibleDefTagNames) {
                if (_vanillaDefsByTag.TryGetValue(tag, out var dict)) {
                    foreach (var d in dict.Values) yield return d;
                }
            }

            yield break;
        }

        seen ??= new HashSet<string>(StringComparer.Ordinal);
        foreach (var tag in compatibleDefTagNames) {
            if (!_vanillaDefsByTag.TryGetValue(tag, out var dict)) continue;
            foreach (var d in dict.Values) {
                if (seen.Add(d.DefName)) yield return d;
            }
        }
    }

    public IReadOnlyList<SourceLocation> FindParentReferences(string parentName) {
        var results = new List<SourceLocation>();
        foreach (var (uri, doc) in _modDocs) {
            var root = doc.Root;
            if (root is null || root.Name != "Defs" || !root.HasChildren) continue;
            foreach (var defEl in root.Children) {
                if (!defEl.IsOpenTagComplete) continue;
                if (GetAttr(defEl, "ParentName") is { } attr && attr.Value == parentName) {
                    results.Add(new SourceLocation(uri, doc.Source.GetRange(attr.ValueSpan ?? attr.FullSpan)));
                }
            }
        }

        return results;
    }

    public IReadOnlyList<SourceLocation> FindDefReferences(
        SchemaRegistry schema, string defName, IReadOnlySet<string> compatibleExpectedTags) {
        var results = new List<SourceLocation>();
        foreach (var (uri, doc) in _modDocs) {
            var root = doc.Root;
            if (root is null || root.Name != schema.RootElementName) continue;
            CollectDefReferences(root, schema.RootType, doc, uri, schema, defName, compatibleExpectedTags, results);
        }

        return results;
    }

    public ParentChainResolution ResolveParentChain(XmlElement defElement) {
        var parentName = GetAttrValue(defElement, "ParentName");
        if (string.IsNullOrWhiteSpace(parentName)) return EmptyCompleteChain;

        var ancestors = new List<NamedDefEntry>(4);
        var visited = new HashSet<string>(StringComparer.Ordinal);
        if (GetAttrValue(defElement, "Name") is { } selfName && !string.IsNullOrWhiteSpace(selfName)) {
            visited.Add(selfName);
        }

        var cur = parentName;
        while (!string.IsNullOrWhiteSpace(cur)) {
            if (!visited.Add(cur)) return new ParentChainResolution(ancestors, IsComplete: false, CycleTarget: cur);
            if (FindByName(cur) is not { } parentEntry) return new ParentChainResolution(ancestors, IsComplete: false);
            ancestors.Add(parentEntry);
            cur = parentEntry.ParentName;
        }

        return new ParentChainResolution(ancestors, IsComplete: true);
    }

    internal InheritedFieldValue? ResolveInheritedScalarValue(
        ParentChainResolution resolution,
        bool cutOffInSelf,
        IReadOnlyList<string> fieldNames,
        out bool chainResolved) {
        chainResolved = true;
        if (cutOffInSelf) return null;
        if (resolution.HasCycle) {
            chainResolved = false;
            return null;
        }

        foreach (var ancestor in resolution.Ancestors) {
            var match = FindDescendantAlongPath(ancestor.Element, fieldNames, out var cutOff);
            if (match is not null) {
                return IsScalarXmlElement(match)
                    ? new InheritedFieldValue(match.InnerText ?? "", ancestor.Name, ancestor.SourceLabel)
                    : null;
            }

            if (cutOff) return null;
        }

        chainResolved = resolution.IsComplete;
        return null;
    }

    internal void CollectInheritedDirectScalars(
        XmlElement defElement,
        IReadOnlyList<XmlElement> parentPathFromDef,
        Dictionary<string, InheritedFieldValue?> results) {
        if (HasInheritFalse(defElement) || parentPathFromDef.Any(HasInheritFalse)) return;

        var resolution = ResolveParentChain(defElement);
        if (resolution.HasCycle || resolution.Ancestors.Count == 0) return;

        var parentFieldNames = parentPathFromDef.Count > 0
            ? parentPathFromDef.Select(e => e.Name).ToArray()
            : null;

        foreach (var ancestor in resolution.Ancestors) {
            bool cutOff;
            XmlElement? container;
            if (parentFieldNames is null) {
                container = ancestor.Element;
                cutOff = HasInheritFalse(container);
            } else {
                container = FindDescendantAlongPath(ancestor.Element, parentFieldNames, out cutOff);
            }

            if (container is { HasChildren: true }) {
                foreach (var child in container.Children) {
                    if (!child.IsOpenTagComplete || string.IsNullOrEmpty(child.Name) ||
                        results.ContainsKey(child.Name)) {
                        continue;
                    }

                    results[child.Name] = IsScalarXmlElement(child)
                        ? new InheritedFieldValue(child.InnerText ?? "", ancestor.Name, ancestor.SourceLabel)
                        : null;
                }
            }

            if (cutOff) break;
        }
    }

    private DefEntry? FindModDef(string tagName, string defName) {
        if (_modDefsByTag.TryGetValue(tagName, out var list)) {
            foreach (var d in list) {
                if (d.DefName == defName) return d;
            }
        }

        return null;
    }

    private static bool IsScalarXmlElement(XmlElement el) =>
        !el.HasChildren && !el.HasOmittedChildren && !el.IsSelfClosing && !HasIsNullTrue(el);

    private static XmlElement? FindDescendantAlongPath(XmlElement root, IReadOnlyList<string> path, out bool cutOff) {
        cutOff = HasInheritFalse(root);
        var current = root;
        foreach (var segment in path) {
            if (!current.HasChildren) return null;
            XmlElement? next = null;
            foreach (var child in current.Children) {
                if (child.IsOpenTagComplete && child.Name == segment) {
                    next = child;
                    break;
                }
            }

            if (next is null) return null;
            if (HasInheritFalse(next)) cutOff = true;
            current = next;
        }

        return current;
    }

    private bool AddVanillaDef(DefEntry def, bool overwrite = false) {
        if (!_vanillaDefsByTag.TryGetValue(def.DefTagName, out var dict)) {
            _vanillaDefsByTag[def.DefTagName] = dict = new Dictionary<string, DefEntry>(StringComparer.Ordinal);
        }

        if (overwrite) {
            var isNew = !dict.ContainsKey(def.DefName);
            dict[def.DefName] = def;
            return isNew;
        }

        return dict.TryAdd(def.DefName, def);
    }

    private void AddModNamed(NamedDefEntry entry) {
        GetOrAddList(_modByName, entry.Name).Add(entry);
        GetOrAddList(_modNamedByUri, entry.Uri).Add(entry);
    }

    private bool RemoveModNamed(string uri) {
        if (!_modNamedByUri.Remove(uri, out var oldEntries) || oldEntries.Count == 0) return false;
        foreach (var old in oldEntries) {
            if (_modByName.TryGetValue(old.Name, out var list)) {
                list.Remove(old);
                if (list.Count == 0) _modByName.Remove(old.Name);
            }
        }

        return true;
    }

    private void AddModDef(DefEntry def) {
        GetOrAddList(_modDefsByTag, def.DefTagName).Add(def);
        GetOrAddList(_modDefsByUri, def.Uri).Add(def);
    }

    private bool RemoveModDefs(string uri) {
        if (!_modDefsByUri.Remove(uri, out var oldDefs) || oldDefs.Count == 0) return false;
        foreach (var old in oldDefs) {
            if (_modDefsByTag.TryGetValue(old.DefTagName, out var list)) {
                list.Remove(old);
                if (list.Count == 0) _modDefsByTag.Remove(old.DefTagName);
            }
        }

        return true;
    }

    private static List<T> GetOrAddList<T>(Dictionary<string, List<T>> dict, string key) {
        if (!dict.TryGetValue(key, out var list)) dict[key] = list = [];
        return list;
    }

    private static (List<NamedDefEntry> NamedDefs, List<DefEntry> Defs) ScanVanillaFilesInParallel(
        List<(string FilePath, string SourceLabel)> targets) {
        var perFile = new (List<NamedDefEntry>? Named, List<DefEntry>? Defs)[targets.Count];

        Parallel.For(
            0, targets.Count,
            () => new Dictionary<string, string>(256, StringComparer.Ordinal),
            (i, _, intern) => {
                var (filePath, sourceLabel) = targets[i];
                try {
                    var text = File.ReadAllText(filePath);
                    var uri = new Uri(filePath).AbsoluteUri;
                    var fileName = Path.GetFileName(filePath);
                    var named = new List<NamedDefEntry>();
                    var defs = new List<DefEntry>();

                    XmlParser.ScanDefs(
                        text, intern,
                        (name, parent, tag, isAbs, range, elem) => named.Add(new NamedDefEntry(
                            name, parent, tag, isAbs, isFromMod: false, sourceLabel, uri, filePath, fileName, range,
                            elem)),
                        (defName, tag, label, range) => defs.Add(new DefEntry(
                            defName, tag, label, IsFromMod: false, sourceLabel, uri, filePath, fileName, range)));

                    if (named.Count > 0 || defs.Count > 0) {
                        perFile[i] = (named.Count > 0 ? named : null, defs.Count > 0 ? defs : null);
                    }
                } catch {
                    /* skip unreadable XML */
                }

                return intern;
            },
            _ => { });

        var allNamed = new List<NamedDefEntry>(1024);
        var allDefs = new List<DefEntry>(16384);
        foreach (var (named, defs) in perFile) {
            if (named is not null) allNamed.AddRange(named);
            if (defs is not null) allDefs.AddRange(defs);
        }

        return (allNamed, allDefs);
    }

    private static List<(string Uri, XmlDocument Doc, List<NamedDefEntry> Named, List<DefEntry> Defs)>
        ParseModFilesInParallel(
            List<(string FilePath, string SourceLabel)> targets) {
        var perFile = new (string Uri, XmlDocument Doc, List<NamedDefEntry> Named, List<DefEntry> Defs)?[targets.Count];

        Parallel.For(0, targets.Count, i => {
            var (filePath, sourceLabel) = targets[i];
            try {
                var text = File.ReadAllText(filePath);
                if (!text.Contains("<Defs", StringComparison.Ordinal)) return;

                var doc = XmlParser.Parse(text);
                var uri = new Uri(filePath).AbsoluteUri;
                var named = new List<NamedDefEntry>();
                var defs = new List<DefEntry>();
                ExtractDocumentTopLevel(doc, uri, filePath, Path.GetFileName(filePath), isFromMod: true, sourceLabel,
                    named, defs);
                perFile[i] = (uri, doc, named, defs);
            } catch {
                /* skip unreadable XML */
            }
        });

        var results = new List<(string, XmlDocument, List<NamedDefEntry>, List<DefEntry>)>(targets.Count);
        foreach (var item in perFile) {
            if (item is not null) results.Add(item.Value);
        }

        return results;
    }

    private static void ExtractDocumentTopLevel(
        XmlDocument doc, string uri, string filePath, string fileName, bool isFromMod, string sourceLabel,
        List<NamedDefEntry> namedOut, List<DefEntry> defsOut) {
        var root = doc.Root;
        if (root is null || root.Name != "Defs" || !root.HasChildren) return;

        foreach (var defEl in root.Children) {
            if (!defEl.IsOpenTagComplete || string.IsNullOrEmpty(defEl.Name)) continue;

            var nameAttr = GetAttr(defEl, "Name");
            var parentAttr = GetAttr(defEl, "ParentName");
            var isAbstract = string.Equals(GetAttrValue(defEl, "Abstract"), "true", StringComparison.OrdinalIgnoreCase);
            var parentName = !string.IsNullOrWhiteSpace(parentAttr?.Value) ? parentAttr.Value : null;

            if (nameAttr is not null && !string.IsNullOrWhiteSpace(nameAttr.Value)) {
                namedOut.Add(new NamedDefEntry(
                    nameAttr.Value, parentName, defEl.Name, isAbstract, isFromMod, sourceLabel, uri, filePath, fileName,
                    doc.Source.GetRange(nameAttr.ValueSpan ?? nameAttr.FullSpan), defEl));
            }

            if (!isAbstract && defEl.HasChildren) {
                XmlElement? defNameEl = null, labelEl = null;
                foreach (var child in defEl.Children) {
                    if (!child.IsOpenTagComplete) continue;
                    if (defNameEl is null && child.Name == "defName") defNameEl = child;
                    else if (labelEl is null && child.Name == "label") labelEl = child;
                    if (defNameEl is not null && labelEl is not null) break;
                }

                if (defNameEl is not null && !string.IsNullOrWhiteSpace(defNameEl.InnerText)) {
                    defsOut.Add(new DefEntry(
                        defNameEl.InnerText, defEl.Name,
                        string.IsNullOrWhiteSpace(labelEl?.InnerText) ? null : labelEl.InnerText,
                        isFromMod, sourceLabel, uri, filePath, fileName,
                        doc.Source.GetRange(defNameEl.InnerTextSpan ?? defNameEl.NameSpan)));
                }
            }
        }
    }

    private static void CollectDefReferences(
        XmlElement el, SchemaType declaredType, XmlDocument doc, string uri, SchemaRegistry schema,
        string targetDefName, IReadOnlySet<string> compatibleExpectedTags, List<SourceLocation> results) {
        if (!el.IsOpenTagComplete) return;

        var effectiveType = GetAttrValue(el, "Class") is { } cls && !string.IsNullOrWhiteSpace(cls)
            ? schema.ResolveType(cls) ?? SchemaType.Opaque(cls)
            : declaredType;

        switch (effectiveType.Kind) {
            case SchemaTypeKind.DefRef:
                if (!el.HasChildren && !el.IsSelfClosing && el.InnerText == targetDefName &&
                    compatibleExpectedTags.Contains(effectiveType.Name)) {
                    results.Add(new SourceLocation(uri, doc.Source.GetRange(el.InnerTextSpan ?? el.NameSpan)));
                }

                break;

            case SchemaTypeKind.Object when el.HasChildren:
                foreach (var child in el.Children) {
                    if (child.IsOpenTagComplete && !string.IsNullOrEmpty(child.Name) &&
                        effectiveType.TryResolveField(child.Name, out var field, out _)) {
                        CollectDefReferences(child, field.Type, doc, uri, schema, targetDefName, compatibleExpectedTags,
                            results);
                    }
                }

                break;

            case SchemaTypeKind.List
                when el.HasChildren && effectiveType.ItemType is { Kind: not SchemaTypeKind.Opaque }:
                foreach (var child in el.Children) {
                    if (child.IsOpenTagComplete && child.Name == effectiveType.ItemElementName) {
                        CollectDefReferences(child, effectiveType.ItemType, doc, uri, schema, targetDefName,
                            compatibleExpectedTags, results);
                    }
                }

                break;
        }
    }

    private static void CollectXmlFiles(string defsDir, string sourceLabel, List<(string, string)> targets) {
        if (!Directory.Exists(defsDir)) return;
        var files = Directory.GetFiles(defsDir, "*.xml", SearchOption.AllDirectories);
        Array.Sort(files, StringComparer.OrdinalIgnoreCase);
        foreach (var f in files) targets.Add((f, sourceLabel));
    }

    private bool IsReadOnlyPath(string filePath) {
        if (_readOnlyRoots.Count == 0) return false;
        try {
            var full = Path.GetFullPath(filePath);
            foreach (var root in _readOnlyRoots) {
                if (full.StartsWith(root, StringComparison.OrdinalIgnoreCase)) return true;
            }

            return false;
        } catch {
            return false;
        }
    }

    internal static XmlAttribute? GetAttr(XmlElement element, string name) {
        if (!element.HasAttributes) return null;
        foreach (var attr in element.Attributes) {
            if (attr.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) return attr;
        }

        return null;
    }

    internal static string? GetAttrValue(XmlElement element, string name) => GetAttr(element, name)?.Value;

    internal static bool HasInheritFalse(XmlElement element) =>
        string.Equals(GetAttrValue(element, "Inherit"), "false", StringComparison.OrdinalIgnoreCase);

    internal static bool HasIsNullTrue(XmlElement element) =>
        string.Equals(GetAttrValue(element, "IsNull"), "true", StringComparison.OrdinalIgnoreCase);
}