using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.RegularExpressions;
using Papyra.Server.Schema;
using Papyra.Server.Text;
using Papyra.Server.Xml;

namespace Papyra.Server.RimWorld;

public sealed record NamedDefEntry(
    string Name,
    string? ParentName,
    string DefTagName,
    bool IsAbstract,
    bool IsFromMod,
    string SourceLabel,
    string Uri,
    string FilePath,
    TextRange NameRange,
    XmlElement Element);

public sealed record DefEntry(
    string DefName,
    string DefTagName,
    string? Label,
    bool IsFromMod,
    string SourceLabel,
    string Uri,
    string FilePath,
    TextRange DefNameRange);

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
    private readonly Dictionary<string, List<NamedDefEntry>> _byName = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<NamedDefEntry>> _byUri = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<ParentReference>> _refsByParentName = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<ParentReference>> _refsByUri = new(StringComparer.Ordinal);

    private readonly Dictionary<string, List<DefEntry>> _defsByDefName = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<DefEntry>> _defsByTagName = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<DefEntry>> _defsByUri = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<DefReference>> _defRefsByDefName = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<DefReference>> _defRefsByUri = new(StringComparer.Ordinal);

    private string? _rimWorldDataDir;
    private SchemaRegistry? _schema;

    public int VanillaNamedDefCount { get; private set; }
    public int ModNamedDefCount { get; private set; }
    public int VanillaDefCount { get; private set; }
    public int ModDefCount { get; private set; }
    public bool UsedVanillaCache { get; private set; }
    public TimeSpan LoadElapsed { get; private set; }

    public void AttachSchema(SchemaRegistry schema) => _schema = schema;

    public static DefInheritanceIndex Load(
        RimWorldEnvironment env,
        string? workspaceRoot,
        string? cacheDirectory = null,
        SchemaRegistry? schema = null) {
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

        if (VanillaXmlCache.TryRead(cacheFilePath, cacheKey, out var cachedNamed, out var cachedDefs)) {
            index.UsedVanillaCache = true;
            foreach (var entry in cachedNamed) {
                index.AddNamedEntry(entry);
                index.VanillaNamedDefCount++;
            }

            foreach (var def in cachedDefs) {
                index.AddDefEntry(def);
                index.VanillaDefCount++;
            }
        } else {
            var vanillaTargets = new List<(string FilePath, bool IsMod, string SourceLabel)>();
            foreach (var expDir in expansionDirs) {
                var sourceLabel = Path.GetFileName(expDir);
                var defsDir = Path.Combine(expDir, "Defs");
                CollectXmlFiles(defsDir, isMod: false, sourceLabel, vanillaTargets);
            }

            var parsed = ParseFilesInParallel(vanillaTargets, extractRefs: false, schema: null);
            foreach (var entry in parsed.NamedDefs) {
                index.AddNamedEntry(entry);
                index.VanillaNamedDefCount++;
            }

            foreach (var def in parsed.Defs) {
                index.AddDefEntry(def);
                index.VanillaDefCount++;
            }

            if (parsed.NamedDefs.Count > 0 || parsed.Defs.Count > 0) {
                VanillaXmlCache.TryWrite(cacheFilePath, cacheKey, parsed.NamedDefs, parsed.Defs);
            }
        }

        // 2. Current workspace Mod Defs (always parsed fresh — small and frequently edited)
        if (!string.IsNullOrWhiteSpace(workspaceRoot) && Directory.Exists(workspaceRoot)) {
            var modTargets = new List<(string FilePath, bool IsMod, string SourceLabel)>();
            var seenDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            void CollectModDefsDir(string? dir) {
                if (dir is not null && seenDirs.Add(dir)) {
                    CollectXmlFiles(dir, isMod: true, "Mod", modTargets);
                }
            }

            CollectModDefsDir(FindBestVersionedDefsDir(workspaceRoot, env.GameVersion));
            CollectModDefsDir(Path.Combine(workspaceRoot, "Defs"));
            CollectModDefsDir(Path.Combine(workspaceRoot, "Common", "Defs"));

            var parsed = ParseFilesInParallel(modTargets, extractRefs: true, schema);
            foreach (var entry in parsed.NamedDefs) {
                index.AddNamedEntry(entry);
                index.ModNamedDefCount++;
            }

            foreach (var def in parsed.Defs) {
                index.AddDefEntry(def);
                index.ModDefCount++;
            }

            foreach (var reference in parsed.ParentRefs) {
                index.AddParentReference(reference);
            }

            foreach (var defRef in parsed.DefRefs) {
                index.AddDefReference(defRef);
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

        UpdateDocumentDefs(uri, document, filePath, isFromMod, sourceLabel);

        if (isFromMod) {
            UpdateDocumentParentReferences(uri, document);
            UpdateDocumentDefReferences(uri, document);
        }

        var newEntries = ExtractNamedDefs(document, uri, filePath, isFromMod, sourceLabel).ToList();
        var hadOld = _byUri.TryGetValue(uri, out var oldEntries) && oldEntries.Count > 0;

        if (!hadOld && newEntries.Count == 0) {
            return false;
        }

        if (hadOld && oldEntries is not null) {
            foreach (var old in oldEntries) {
                RemoveNamedEntry(old);
            }
            _byUri.Remove(uri);
        }

        foreach (var entry in newEntries) {
            AddNamedEntry(entry);
        }

        return true;
    }

    public bool RemoveDocument(string uri) {
        RemoveDocumentParentReferences(uri);
        RemoveDocumentDefReferences(uri);
        RemoveDocumentDefs(uri);

        if (!_byUri.TryGetValue(uri, out var oldEntries) || oldEntries.Count == 0) {
            return false;
        }

        foreach (var old in oldEntries) {
            RemoveNamedEntry(old);
        }

        _byUri.Remove(uri);
        return true;
    }

    public NamedDefEntry? FindByName(string name) {
        if (!_byName.TryGetValue(name, out var list) || list.Count == 0) {
            return null;
        }

        // Prefer current Mod definition over vanilla/DLC if shadowed (matches XmlInheritance.GetBestParentFor)
        return list.FirstOrDefault(e => e.IsFromMod) ?? list[0];
    }

    public IEnumerable<NamedDefEntry> GetAllNamedDefs() {
        foreach (var list in _byName.Values) {
            if (list.Count == 0) continue;
            yield return list.FirstOrDefault(e => e.IsFromMod) ?? list[0];
        }
    }

    public IReadOnlyList<ParentReference> FindParentReferences(string parentName) =>
        _refsByParentName.TryGetValue(parentName, out var list) ? list : [];

    public DefEntry? FindDef(string defName, IReadOnlySet<string> compatibleDefTagNames) {
        if (!_defsByDefName.TryGetValue(defName, out var list) || list.Count == 0) {
            return null;
        }

        DefEntry? fallback = null;
        foreach (var entry in list) {
            if (!compatibleDefTagNames.Contains(entry.DefTagName)) continue;
            if (entry.IsFromMod) return entry;
            fallback ??= entry;
        }

        return fallback;
    }

    public IEnumerable<DefEntry> GetDefsByCompatibleTags(IReadOnlySet<string> compatibleDefTagNames) {
        var seen = new HashSet<string>(StringComparer.Ordinal);

        // Emit Mod entries first so they win over shadowed vanilla defNames
        foreach (var tagName in compatibleDefTagNames) {
            if (!_defsByTagName.TryGetValue(tagName, out var list)) continue;
            foreach (var entry in list) {
                if (entry.IsFromMod && seen.Add(entry.DefName)) {
                    yield return entry;
                }
            }
        }

        foreach (var tagName in compatibleDefTagNames) {
            if (!_defsByTagName.TryGetValue(tagName, out var list)) continue;
            foreach (var entry in list) {
                if (!entry.IsFromMod && seen.Add(entry.DefName)) {
                    yield return entry;
                }
            }
        }
    }

    public IReadOnlyList<DefReference> FindDefReferences(string defName, IReadOnlySet<string> compatibleExpectedTags) {
        if (!_defRefsByDefName.TryGetValue(defName, out var list) || list.Count == 0) {
            return [];
        }

        return list.Where(r => compatibleExpectedTags.Contains(r.ExpectedDefTagName)).ToArray();
    }

    public ParentChainResolution ResolveParentChain(XmlElement defElement) {
        var parentName = GetAttrValue(defElement, "ParentName");
        if (string.IsNullOrWhiteSpace(parentName)) {
            return new ParentChainResolution([], IsComplete: true, HasCycle: false, CycleTarget: null);
        }

        var ancestors = new List<NamedDefEntry>();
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

        // If the def itself or any node on the child's own path has Inherit="False", inheritance is cut off here
        if (HasInheritFalse(defElement) || elementPathFromDef.Any(HasInheritFalse)) {
            return null;
        }

        var resolution = ResolveParentChain(defElement);
        if (resolution.HasCycle) {
            chainResolved = false;
            return null;
        }

        var fieldNames = elementPathFromDef.Select(e => e.Name).ToArray();
        foreach (var ancestor in resolution.Ancestors) {
            var match = FindDescendantAlongPath(ancestor.Element, fieldNames, out var cutOffByInheritFalse);
            if (match is not null) {
                if (match.Children.Count == 0 && !match.IsSelfClosing && !HasIsNullTrue(match)) {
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
        if (HasInheritFalse(defElement) || parentPathFromDef.Any(HasInheritFalse)) {
            return null;
        }

        var resolution = ResolveParentChain(defElement);
        if (resolution.HasCycle) return null;

        var fieldNames = new string[parentPathFromDef.Count + 1];
        for (var i = 0; i < parentPathFromDef.Count; i++) {
            fieldNames[i] = parentPathFromDef[i].Name;
        }
        fieldNames[^1] = childFieldName;

        foreach (var ancestor in resolution.Ancestors) {
            var match = FindDescendantAlongPath(ancestor.Element, fieldNames, out var cutOffByInheritFalse);
            if (match is not null) {
                if (match.Children.Count == 0 && !match.IsSelfClosing && !HasIsNullTrue(match)) {
                    return new InheritedFieldValue(
                        match.InnerText ?? "",
                        ancestor.Name,
                        ancestor.SourceLabel);
                }
                return null;
            }

            if (cutOffByInheritFalse) {
                return null;
            }
        }

        return null;
    }

    private static (List<NamedDefEntry> NamedDefs, List<DefEntry> Defs, List<ParentReference> ParentRefs, List<DefReference> DefRefs)
        ParseFilesInParallel(
            List<(string FilePath, bool IsMod, string SourceLabel)> targets,
            bool extractRefs,
            SchemaRegistry? schema) {
        var extractedNamed = new ConcurrentBag<NamedDefEntry>();
        var extractedDefs = new ConcurrentBag<DefEntry>();
        var extractedParentRefs = new ConcurrentBag<ParentReference>();
        var parsedModDocs = extractRefs && schema is not null
            ? new ConcurrentBag<(string Uri, XmlDocument Doc)>()
            : null;

        Parallel.ForEach(targets, target => {
            try {
                var text = File.ReadAllText(target.FilePath);
                if (!text.Contains("Name=", StringComparison.Ordinal) &&
                    !text.Contains("<defName>", StringComparison.Ordinal)) {
                    return;
                }

                var doc = XmlParser.Parse(text);
                var uri = new Uri(target.FilePath).AbsoluteUri;
                foreach (var entry in ExtractNamedDefs(doc, uri, target.FilePath, target.IsMod, target.SourceLabel)) {
                    extractedNamed.Add(entry);
                }

                foreach (var def in ExtractDefs(doc, uri, target.FilePath, target.IsMod, target.SourceLabel)) {
                    extractedDefs.Add(def);
                }

                if (extractRefs) {
                    foreach (var reference in ExtractParentReferences(doc, uri)) {
                        extractedParentRefs.Add(reference);
                    }

                    parsedModDocs?.Add((uri, doc));
                }
            } catch {
                // Skip unreadable XML files gracefully
            }
        });

        // Walk schema-driven DefRef extraction sequentially since LazySchemaIndex is single-threaded
        var extractedDefRefs = new List<DefReference>();
        if (parsedModDocs is not null && schema is not null) {
            foreach (var (uri, doc) in parsedModDocs) {
                extractedDefRefs.AddRange(ExtractDefReferences(doc, uri, schema));
            }
        }

        return (extractedNamed.ToList(), extractedDefs.ToList(), extractedParentRefs.ToList(), extractedDefRefs);
    }

    private static XmlElement? FindDescendantAlongPath(
        XmlElement root,
        IReadOnlyList<string> fieldNames,
        out bool cutOffByInheritFalse) {
        cutOffByInheritFalse = HasInheritFalse(root);
        var current = root;

        foreach (var segment in fieldNames) {
            XmlElement? next = null;
            foreach (var child in current.Children) {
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

    private void AddNamedEntry(NamedDefEntry entry) {
        if (!_byName.TryGetValue(entry.Name, out var nameList)) {
            nameList = [];
            _byName[entry.Name] = nameList;
        }
        nameList.Add(entry);

        if (!_byUri.TryGetValue(entry.Uri, out var uriList)) {
            uriList = [];
            _byUri[entry.Uri] = uriList;
        }
        uriList.Add(entry);
    }

    private void RemoveNamedEntry(NamedDefEntry entry) {
        if (_byName.TryGetValue(entry.Name, out var list)) {
            list.Remove(entry);
            if (list.Count == 0) {
                _byName.Remove(entry.Name);
            }
        }
    }

    private void UpdateDocumentDefs(string uri, XmlDocument document, string filePath, bool isFromMod, string sourceLabel) {
        RemoveDocumentDefs(uri);
        foreach (var def in ExtractDefs(document, uri, filePath, isFromMod, sourceLabel)) {
            AddDefEntry(def);
        }
    }

    private void RemoveDocumentDefs(string uri) {
        if (!_defsByUri.TryGetValue(uri, out var oldDefs)) return;

        foreach (var old in oldDefs) {
            if (_defsByDefName.TryGetValue(old.DefName, out var byName)) {
                byName.Remove(old);
                if (byName.Count == 0) _defsByDefName.Remove(old.DefName);
            }

            if (_defsByTagName.TryGetValue(old.DefTagName, out var byTag)) {
                byTag.Remove(old);
                if (byTag.Count == 0) _defsByTagName.Remove(old.DefTagName);
            }
        }

        _defsByUri.Remove(uri);
    }

    private void AddDefEntry(DefEntry def) {
        if (!_defsByDefName.TryGetValue(def.DefName, out var byName)) {
            byName = [];
            _defsByDefName[def.DefName] = byName;
        }
        byName.Add(def);

        if (!_defsByTagName.TryGetValue(def.DefTagName, out var byTag)) {
            byTag = [];
            _defsByTagName[def.DefTagName] = byTag;
        }
        byTag.Add(def);

        if (!_defsByUri.TryGetValue(def.Uri, out var byUri)) {
            byUri = [];
            _defsByUri[def.Uri] = byUri;
        }
        byUri.Add(def);
    }

    private void UpdateDocumentParentReferences(string uri, XmlDocument document) {
        RemoveDocumentParentReferences(uri);

        foreach (var reference in ExtractParentReferences(document, uri)) {
            AddParentReference(reference);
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

        foreach (var reference in ExtractDefReferences(document, uri, _schema)) {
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

    private static IEnumerable<NamedDefEntry> ExtractNamedDefs(
        XmlDocument doc,
        string uri,
        string filePath,
        bool isFromMod,
        string sourceLabel) {
        var root = doc.Root;
        if (root is null || root.Name != "Defs") yield break;

        foreach (var defElement in root.Children) {
            if (!defElement.IsOpenTagComplete || string.IsNullOrEmpty(defElement.Name)) continue;

            var nameAttr = GetAttr(defElement, "Name");
            if (nameAttr is null || string.IsNullOrWhiteSpace(nameAttr.Value)) continue;

            var parentName = GetAttrValue(defElement, "ParentName");
            var isAbstract = string.Equals(GetAttrValue(defElement, "Abstract"), "true", StringComparison.OrdinalIgnoreCase);

            yield return new NamedDefEntry(
                Name: nameAttr.Value,
                ParentName: string.IsNullOrWhiteSpace(parentName) ? null : parentName,
                DefTagName: defElement.Name,
                IsAbstract: isAbstract,
                IsFromMod: isFromMod,
                SourceLabel: sourceLabel,
                Uri: uri,
                FilePath: filePath,
                NameRange: doc.Source.GetRange(nameAttr.ValueSpan ?? nameAttr.FullSpan),
                Element: defElement);
        }
    }

    private static IEnumerable<DefEntry> ExtractDefs(
        XmlDocument doc,
        string uri,
        string filePath,
        bool isFromMod,
        string sourceLabel) {
        var root = doc.Root;
        if (root is null || root.Name != "Defs") yield break;

        foreach (var defElement in root.Children) {
            if (!defElement.IsOpenTagComplete || string.IsNullOrEmpty(defElement.Name)) continue;

            var isAbstract = string.Equals(GetAttrValue(defElement, "Abstract"), "true", StringComparison.OrdinalIgnoreCase);
            if (isAbstract) continue;

            XmlElement? defNameElem = null;
            XmlElement? labelElem = null;
            foreach (var child in defElement.Children) {
                if (!child.IsOpenTagComplete) continue;
                if (defNameElem is null && child.Name == "defName") defNameElem = child;
                else if (labelElem is null && child.Name == "label") labelElem = child;
            }

            if (defNameElem is null || string.IsNullOrWhiteSpace(defNameElem.InnerText)) continue;

            yield return new DefEntry(
                DefName: defNameElem.InnerText,
                DefTagName: defElement.Name,
                Label: string.IsNullOrWhiteSpace(labelElem?.InnerText) ? null : labelElem.InnerText,
                IsFromMod: isFromMod,
                SourceLabel: sourceLabel,
                Uri: uri,
                FilePath: filePath,
                DefNameRange: doc.Source.GetRange(defNameElem.InnerTextSpan ?? defNameElem.NameSpan));
        }
    }

    private static IEnumerable<ParentReference> ExtractParentReferences(XmlDocument doc, string uri) {
        var root = doc.Root;
        if (root is null || root.Name != "Defs") yield break;

        foreach (var defElement in root.Children) {
            if (!defElement.IsOpenTagComplete || string.IsNullOrEmpty(defElement.Name)) continue;

            var parentAttr = GetAttr(defElement, "ParentName");
            if (parentAttr is null || string.IsNullOrWhiteSpace(parentAttr.Value)) continue;

            yield return new ParentReference(
                parentAttr.Value,
                uri,
                doc.Source.GetRange(parentAttr.ValueSpan ?? parentAttr.FullSpan));
        }
    }

    private static IEnumerable<DefReference> ExtractDefReferences(XmlDocument doc, string uri, SchemaRegistry schema) {
        var root = doc.Root;
        if (root is null || root.Name != schema.RootElementName) yield break;

        var results = new List<DefReference>();
        CollectDefReferencesRecursive(root, schema.RootType, doc, uri, schema, results);
        foreach (var item in results) {
            yield return item;
        }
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
        var classAttr = GetAttr(element, "Class");
        if (classAttr is not null && !string.IsNullOrWhiteSpace(classAttr.Value)) {
            effectiveType = schema.ResolveType(classAttr.Value) ?? SchemaType.Opaque(classAttr.Value);
        }

        switch (effectiveType.Kind) {
            case SchemaTypeKind.DefRef:
                if (element.Children.Count == 0 && !element.IsSelfClosing &&
                    !string.IsNullOrWhiteSpace(element.InnerText)) {
                    results.Add(new DefReference(
                        element.InnerText,
                        effectiveType.Name,
                        uri,
                        doc.Source.GetRange(element.InnerTextSpan ?? element.NameSpan)));
                }
                break;

            case SchemaTypeKind.Object:
                foreach (var child in element.Children) {
                    if (!child.IsOpenTagComplete || string.IsNullOrEmpty(child.Name)) continue;
                    if (effectiveType.TryResolveField(child.Name, out var childField, out _)) {
                        CollectDefReferencesRecursive(child, childField.Type, doc, uri, schema, results);
                    }
                }
                break;

            case SchemaTypeKind.List when effectiveType.ItemType is not null && effectiveType.ItemType.Kind != SchemaTypeKind.Opaque:
                foreach (var child in element.Children) {
                    if (!child.IsOpenTagComplete || child.Name != effectiveType.ItemElementName) continue;
                    CollectDefReferencesRecursive(child, effectiveType.ItemType, doc, uri, schema, results);
                }
                break;
        }
    }

    private static void CollectXmlFiles(
        string defsDir,
        bool isMod,
        string sourceLabel,
        List<(string FilePath, bool IsMod, string SourceLabel)> targets) {
        if (!Directory.Exists(defsDir)) return;

        foreach (var file in Directory.EnumerateFiles(defsDir, "*.xml", SearchOption.AllDirectories)) {
            targets.Add((file, isMod, sourceLabel));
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

    private static XmlAttribute? GetAttr(XmlElement element, string name) =>
        element.Attributes.FirstOrDefault(a => string.Equals(a.Name, name, StringComparison.OrdinalIgnoreCase));

    private static string? GetAttrValue(XmlElement element, string name) =>
        GetAttr(element, name)?.Value;

    private static bool HasInheritFalse(XmlElement element) =>
        string.Equals(GetAttrValue(element, "Inherit"), "false", StringComparison.OrdinalIgnoreCase);

    private static bool HasIsNullTrue(XmlElement element) =>
        string.Equals(GetAttrValue(element, "IsNull"), "true", StringComparison.OrdinalIgnoreCase);

    [GeneratedRegex(@"^\d+\.\d+$")]
    private static partial Regex VersionFolderRegex();
}
