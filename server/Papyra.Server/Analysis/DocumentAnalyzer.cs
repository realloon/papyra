using System.Globalization;
using Papyra.Server.RimWorld;
using Papyra.Server.Schema;
using Papyra.Server.Text;
using Papyra.Server.Xml;

namespace Papyra.Server.Analysis;

public enum DiagnosticSeverity {
    Error = 1,
    Warning = 2,
    Information = 3,
    Hint = 4
}

public enum DiagnosticTag {
    Unnecessary = 1,
    Deprecated = 2
}

public sealed record AnalysisDiagnostic(
    string Code,
    DiagnosticSeverity Severity,
    TextSpan Span,
    string Message) {
    public IReadOnlyList<DiagnosticTag> Tags { get; init; } = [];
    public string? TargetElementName { get; init; }
}

public sealed record TextEdit(TextSpan Span, string NewText);

public sealed record CodeActionCandidate(
    string Title,
    string Kind,
    bool IsPreferred,
    IReadOnlyList<TextEdit> Edits,
    IReadOnlyList<AnalysisDiagnostic> Diagnostics);

public enum CompletionKind {
    Field = 5,
    Class = 7,
    Property = 10,
    Keyword = 14,
    Reference = 18,
    EnumMember = 20
}

public sealed record CompletionCandidate(
    string Label,
    CompletionKind Kind,
    string? Detail,
    string? Documentation,
    string? InsertText = null,
    bool IsSnippet = false,
    string? SortText = null,
    bool TriggerSuggest = false);

public sealed record HoverResult(string Markdown, TextSpan Span);

public sealed record DefinitionResult(string Uri, TextRange TargetRange);

public sealed record AnalyzerOptions {
    public DiagnosticSeverity? RedundantDefaultSeverity { get; init; } = DiagnosticSeverity.Hint;
}

public sealed class DocumentAnalyzer(
    SchemaRegistry schema,
    AnalyzerOptions? options = null,
    DefInheritanceIndex? inheritanceIndex = null) {
    private static readonly DiagnosticTag[] UnnecessaryTags = [DiagnosticTag.Unnecessary];

    private static readonly CompletionCandidate[] BoolCompletions = [
        new("true", CompletionKind.Keyword, "bool", "Boolean true"),
        new("false", CompletionKind.Keyword, "bool", "Boolean false")
    ];

    private static readonly CompletionCandidate[] BoolAttrCompletions = [
        new("True", CompletionKind.Keyword, "bool", null),
        new("False", CompletionKind.Keyword, "bool", null)
    ];

    private static readonly (string Name, string Detail, string Doc, string Snippet, bool TriggerSuggest)
        AttrParentName = ("ParentName", "RimWorld inheritance",
            "Inherit fields from a base Def defined with `Name=\"...\"`.", "ParentName=\"$1\"$0", true),
        AttrName = ("Name", "RimWorld inheritance", "Register this Def as an inheritable base name.", "Name=\"$1\"$0",
            false),
        AttrAbstract = ("Abstract", "RimWorld inheritance",
            "Mark as abstract template (not instantiated as a live Def).", "Abstract=\"$1\"$0", true),
        AttrClass = ("Class", "RimWorld polymorphism",
            "Override the concrete C# class instantiated for this element.", "Class=\"$1\"$0", true),
        AttrTopLevelInherit = ("Inherit", "RimWorld inheritance",
            "Set to `False` to stop inheriting from `ParentName`.", "Inherit=\"False\"$0", false),
        AttrChildInherit = ("Inherit", "RimWorld inheritance",
            "Set to `False` to stop inheriting this subtree from parent.", "Inherit=\"False\"$0", false),
        AttrIsNull = ("IsNull", "RimWorld null marker", "Explicitly set this field to `null`.", "IsNull=\"True\"$0",
            false),
        AttrMayRequire = ("MayRequire", "RimWorld conditional",
            "Load only when the specified packageId is active.", "MayRequire=\"$1\"$0", false),
        AttrMayRequireAnyOf = ("MayRequireAnyOf", "RimWorld conditional",
            "Load when any of the comma-separated packageIds are active.", "MayRequireAnyOf=\"$1\"$0", false);

    private static readonly CompletionCandidate[] TopLevelAttrCandidates = BuildAttrCandidates(
        AttrParentName, AttrName, AttrAbstract, AttrClass, AttrTopLevelInherit, AttrMayRequire, AttrMayRequireAnyOf);

    private static readonly CompletionCandidate[] ChildAttrCandidates = BuildAttrCandidates(
        AttrClass, AttrChildInherit, AttrIsNull, AttrMayRequire, AttrMayRequireAnyOf);

    private static readonly CompletionCandidate[] PatchAttrCandidates = BuildAttrCandidates(
        AttrClass, AttrIsNull, AttrMayRequire, AttrMayRequireAnyOf);

    private static CompletionCandidate[] BuildAttrCandidates(
        params (string Name, string Detail, string Doc, string Snippet, bool TriggerSuggest)[] attrs) =>
        attrs.Select((c, i) => new CompletionCandidate(
            c.Name, CompletionKind.Property, c.Detail, c.Doc,
            InsertText: c.Snippet, IsSnippet: true, SortText: $"{i:D2}_{c.Name}",
            TriggerSuggest: c.TriggerSuggest)).ToArray();

    private readonly Dictionary<string, HashSet<string>> _assignableDefTagsCache = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HashSet<string>> _compatibleDefTagsCache = new(StringComparer.Ordinal);
    private int _cachedDefVersion = -1;
    private readonly Dictionary<string, CompletionCandidate[]> _defRefCompletionsCache = new(StringComparer.Ordinal);
    private int _cachedNamedDefVersion = -1;

    private readonly Dictionary<string, CompletionCandidate[]>
        _parentNameCompletionsCache = new(StringComparer.Ordinal);

    private XmlDocument? _lastDiagnosedDoc;
    private AnalyzerOptions? _lastDiagnosedOptions;
    private int _lastDiagnosedNamedDefVersion = -1;
    private IReadOnlyList<AnalysisDiagnostic>? _lastDiagnostics;

    public SchemaRegistry Schema => schema;
    public AnalyzerOptions Options { get; set; } = options ?? new AnalyzerOptions();
    public DefInheritanceIndex InheritanceIndex { get; } = inheritanceIndex ?? new DefInheritanceIndex();

    public IReadOnlyList<AnalysisDiagnostic> Diagnose(XmlDocument document) {
        var diagnostics = new List<AnalysisDiagnostic>();
        var root = document.Root;
        if (root is null || string.IsNullOrEmpty(root.Name)) return diagnostics;

        if (!schema.TryGetRoot(root.Name, out var rootType)) {
            if (!schema.IgnoreUnrecognizedRoots) {
                var expected = string.Join(", ", schema.GetAllRoots().Select(r => $"'<{r.ElementName}>'"));
                diagnostics.Add(new AnalysisDiagnostic("PAP010", DiagnosticSeverity.Error, root.NameSpan,
                    $"Unknown root element '<{root.Name}>'. Expected {expected}."));
            }

            return diagnostics;
        }

        if (root.HasChildren) {
            var state = new ValidationState(diagnostics, Options.RedundantDefaultSeverity);
            if (root.Name == schema.RootElementName) {
                foreach (var defEl in root.Children) {
                    if (!defEl.IsOpenTagComplete || string.IsNullOrEmpty(defEl.Name)) continue;

                    ParentChainResolution? parentChain = null;
                    if (GetAttr(defEl, "ParentName") is { } parentAttr &&
                        !string.IsNullOrWhiteSpace(parentAttr.Value)) {
                        parentChain = InheritanceIndex.ResolveParentChain(defEl);
                        if (parentChain.HasCycle) {
                            diagnostics.Add(new AnalysisDiagnostic("PAP018", DiagnosticSeverity.Error,
                                parentAttr.ValueSpan ?? parentAttr.FullSpan,
                                $"Circular inheritance detected involving '{parentChain.CycleTarget}'."));
                        }
                    }

                    if (!rootType.TryResolveField(defEl.Name, out var defField, out _)) {
                        diagnostics.Add(new AnalysisDiagnostic("PAP011", DiagnosticSeverity.Error, defEl.NameSpan,
                            $"Unknown element '<{defEl.Name}>' in '{rootType.Name}'."));
                        continue;
                    }

                    state.ResetForDef(parentChain, DefInheritanceIndex.HasInheritFalse(defEl));
                    ValidateElement(defEl, defField.Type, defField, ref state);
                }
            } else {
                ValidateElement(root, rootType, field: null, ref state);
            }
        }

        _lastDiagnosedDoc = document;
        _lastDiagnosedOptions = Options;
        _lastDiagnosedNamedDefVersion = InheritanceIndex.NamedDefVersion;
        _lastDiagnostics = diagnostics;
        return diagnostics;
    }

    public IReadOnlyList<CodeActionCandidate> GetCodeActions(XmlDocument document, TextSpan requestedSpan) {
        var diagnostics = ReferenceEquals(_lastDiagnosedDoc, document) &&
                          Equals(_lastDiagnosedOptions, Options) &&
                          _lastDiagnosedNamedDefVersion == InheritanceIndex.NamedDefVersion &&
                          _lastDiagnostics is not null
            ? _lastDiagnostics
            : Diagnose(document);

        var redundantAll = diagnostics.Where(d => d.Code is "PAP020" or "PAP021").ToList();
        if (redundantAll.Count == 0) return [];

        var overlapping = redundantAll.Where(d => d.Span.Overlaps(requestedSpan)).ToList();
        if (overlapping.Count == 0) return [];

        var actions = overlapping.Select(diag => new CodeActionCandidate(
            Title: $"Remove redundant '<{diag.TargetElementName}>'",
            Kind: "quickfix",
            IsPreferred: true,
            Edits: [new TextEdit(document.Source.ExpandToFullLinesIfAlone(diag.Span), "")],
            Diagnostics: [diag])).ToList();

        if (redundantAll.Count >= 2) {
            var merged = MergeDeletionSpans(redundantAll.Select(d => document.Source.ExpandToFullLinesIfAlone(d.Span))
                .ToArray());
            actions.Add(new CodeActionCandidate(
                Title: $"Remove all redundant fields ({redundantAll.Count})",
                Kind: "quickfix",
                IsPreferred: false,
                Edits: merged.Select(s => new TextEdit(s, "")).ToArray(),
                Diagnostics: redundantAll));
        }

        return actions;
    }

    public DefinitionResult? GoToDefinition(XmlDocument document, TextPosition position) {
        var offset = document.Source.GetOffset(position);
        var element = document.FindElementAt(offset);
        if (element is null) return null;

        if (IsTopLevelDef(element)) {
            if (GetAttrAtOffset(element, "ParentName", offset) is { } parentAttr) {
                return InheritanceIndex.FindByName(parentAttr.Value) is { } target
                    ? new DefinitionResult(target.Uri, target.NameRange)
                    : null;
            }

            // Clicking on Mod-registered Name="..." returns itself so VS Code triggers Peek References
            if (GetAttrAtOffset(element, "Name", offset) is { } nameAttr) {
                return InheritanceIndex.FindByName(nameAttr.Value) is { IsFromMod: true } self
                    ? new DefinitionResult(self.Uri, self.NameRange)
                    : null;
            }

            return null;
        }

        if (element.InnerTextSpan is not { } valSpan || !valSpan.ContainsInclusive(offset) ||
            string.IsNullOrWhiteSpace(element.InnerText)) {
            return null;
        }

        if (IsDefNameElement(element)) {
            return InheritanceIndex.FindDefSingleTag(element.InnerText, element.Parent!.Name) is
                { IsFromMod: true } self
                ? new DefinitionResult(self.Uri, self.DefNameRange)
                : null;
        }

        if (ResolveElementSchema(element) is { Type.Kind: SchemaTypeKind.DefRef } r) {
            return InheritanceIndex.FindDef(element.InnerText, GetAssignableDefTags(r.Type)) is { } target
                ? new DefinitionResult(target.Uri, target.DefNameRange)
                : null;
        }

        return null;
    }

    public IReadOnlyList<DefinitionResult> FindReferences(XmlDocument document, TextPosition position,
        bool includeDeclaration = true) {
        var offset = document.Source.GetOffset(position);
        var element = document.FindElementAt(offset);
        if (element is null) return [];

        if (IsTopLevelDef(element)) {
            var targetName =
                (GetAttrAtOffset(element, "Name", offset) ?? GetAttrAtOffset(element, "ParentName", offset))?.Value;
            if (targetName is null || InheritanceIndex.FindByName(targetName) is not
                    { IsFromMod: true } target) return [];

            return BuildReferenceList(
                includeDeclaration ? new DefinitionResult(target.Uri, target.NameRange) : null,
                InheritanceIndex.FindParentReferences(targetName)
                    .Select(loc => new DefinitionResult(loc.Uri, loc.Range)));
        }

        if (element.InnerTextSpan is not { } valSpan || !valSpan.ContainsInclusive(offset) ||
            string.IsNullOrWhiteSpace(element.InnerText)) {
            return [];
        }

        var defTarget = IsDefNameElement(element)
            ? InheritanceIndex.FindDefSingleTag(element.InnerText, element.Parent!.Name)
            : ResolveElementSchema(element) is { Type.Kind: SchemaTypeKind.DefRef } r
                ? InheritanceIndex.FindDef(element.InnerText, GetAssignableDefTags(r.Type))
                : null;

        if (defTarget is not { IsFromMod: true }) return [];

        var refs = InheritanceIndex.FindDefReferences(schema, defTarget.DefName,
            GetCompatibleDefTagNames(defTarget.DefTagName));
        return BuildReferenceList(
            includeDeclaration ? new DefinitionResult(defTarget.Uri, defTarget.DefNameRange) : null,
            refs.Select(loc => new DefinitionResult(loc.Uri, loc.Range)));
    }

    public HoverResult? Hover(XmlDocument document, TextPosition position) {
        var offset = document.Source.GetOffset(position);
        var element = document.FindElementAt(offset);
        if (element is null) return null;

        if (IsTopLevelDef(element) && GetAttrAtOffset(element, "ParentName", offset) is { } parentAttr) {
            return BuildParentNameHover(element, parentAttr);
        }

        if (element.InnerTextSpan is { } valueSpan && valueSpan.ContainsInclusive(offset) &&
            !string.IsNullOrWhiteSpace(element.InnerText) &&
            ResolveElementSchema(element) is { Type.Kind: SchemaTypeKind.DefRef } vr &&
            InheritanceIndex.FindDef(element.InnerText, GetAssignableDefTags(vr.Type)) is { } targetDef) {
            var defLines = new List<string>(3) { $"**{targetDef.DefName}** — `{targetDef.DefTagName}`" };
            if (targetDef.Label is not null) defLines.Add($"Label: `{targetDef.Label}`");
            defLines.Add(
                $"Defined in {targetDef.SourceLabel} (`{targetDef.FileName}:{targetDef.DefNameRange.Start.Line + 1}`)");
            return new HoverResult(string.Join("\n\n", defLines), valueSpan);
        }

        var hoveredSpan = element.NameSpan.ContainsInclusive(offset) ? element.NameSpan
            : element.CloseNameSpan is { } closeSpan && closeSpan.ContainsInclusive(offset) ? closeSpan
            : (TextSpan?)null;
        if (hoveredSpan is null || ResolveElementSchema(element) is not { } resolved) return null;

        var (type, field, isAlias) = resolved;
        var lines = new List<string>(5);
        if (field is not null && !IsRootRepeatableChild(element)) {
            var header = field.DeclaringType is not null
                ? $"{type.Name} {field.DeclaringType}.{field.Name}"
                : $"{type.Name} {field.Name}";
            lines.Add($"```csharp\n{header}\n```");
            if (isAlias) lines.Add($"Alias for `{field.Name}` (`[LoadAlias]`)");
            if (field.DefaultValue is not null) lines.Add($"Default: `{field.DefaultValue}`");
            if (IsScalarKind(type.Kind) && ResolveInheritedForElement(element) is { } inherited) {
                lines.Add($"Inherited from `{inherited.SourceName}` ({inherited.SourceLabel}): `{inherited.Value}`");
            }

            if ((field.Description ?? type.Description) is { } desc && !string.IsNullOrWhiteSpace(desc))
                lines.Add(desc);
        } else {
            var header = type.BaseTypeName is not null ? $"{type.FullName} : {type.BaseTypeName}" : type.FullName;
            lines.Add($"```csharp\n{header}\n```");
            if (type.AssemblyName is not null) lines.Add($"Assembly: `{type.AssemblyName}`");
            if (!string.IsNullOrWhiteSpace(type.Description)) lines.Add(type.Description);
        }

        return new HoverResult(string.Join("\n\n", lines), hoveredSpan.Value);
    }

    public IReadOnlyList<CompletionCandidate> Complete(XmlDocument document, TextPosition position) {
        var offset = document.Source.GetOffset(position);
        var content = document.Source.Content;

        if (document.Root is null ||
            (!document.Root.IsOpenTagComplete && document.Root.OpenTagSpan.ContainsInclusive(offset))) {
            var prefix = document.Root is not null || (offset > 0 && content[offset - 1] == '<') ? "" : "<";
            return schema.GetAllRoots()
                .Select(r => new CompletionCandidate(
                    r.ElementName, CompletionKind.Class, r.Type.Name, r.Type.Description,
                    InsertText: BuildTagSnippet(prefix, r.ElementName, r.Type), IsSnippet: true))
                .ToArray();
        }

        if (!schema.TryGetRoot(document.Root.Name, out _)) return [];
        var element = document.FindElementAt(offset);
        if (element is null) return [];

        if (IsInsideOpenTagAttributes(element, offset)) {
            if (element.HasAttributes) {
                foreach (var attr in element.Attributes) {
                    if (attr.ValueSpan is { } vs && vs.ContainsInclusive(offset)) {
                        return GetAttributeValueCompletions(element, attr);
                    }
                }
            }

            return GetAttributeNameCompletions(element, offset, document.Root.Name);
        }

        if (!element.IsOpenTagComplete && element.OpenTagSpan.ContainsInclusive(offset)) {
            return element.Parent is null ? [] : GetChildTagCompletions(element.Parent, hasLeadingOpenBracket: true);
        }

        if (element.IsOpenTagComplete && !element.IsSelfClosing &&
            offset >= element.ContentStartOffset && offset <= element.ContentEndOffset &&
            ResolveElementSchema(element) is { } resolved) {
            var type = resolved.Type;
            var hasLeadingLt = offset > 0 && content[offset - 1] == '<';
            if (type.Kind == SchemaTypeKind.Bool && !hasLeadingLt) return BoolCompletions;
            if (type.Kind == SchemaTypeKind.Enum && type.EnumValues.Count > 0 && !hasLeadingLt) {
                return type.EnumValues
                    .Select(v => new CompletionCandidate(v, CompletionKind.EnumMember, type.Name, null)).ToArray();
            }

            if (type.Kind == SchemaTypeKind.DefRef && !hasLeadingLt) return GetDefRefValueCompletions(type);
            if (type.Kind is SchemaTypeKind.Object or SchemaTypeKind.List) {
                return GetChildTagCompletions(element, hasLeadingOpenBracket: hasLeadingLt);
            }
        }

        return [];
    }

    private HoverResult BuildParentNameHover(XmlElement defElement, XmlAttribute parentAttr) {
        var chain = InheritanceIndex.ResolveParentChain(defElement);
        var span = parentAttr.ValueSpan is { Length: > 0 } vs ? vs : parentAttr.FullSpan;

        if (chain.HasCycle)
            return new HoverResult($"Circular inheritance detected involving `{chain.CycleTarget}`.", span);
        if (chain.Ancestors.Count == 0)
            return new HoverResult($"Parent `{parentAttr.Value}` was not found in loaded RimWorld/Mod Defs.", span);

        var directParent = chain.Ancestors[0];
        var chainNames = new List<string>(chain.Ancestors.Count + 2) { GetDefDisplayLabel(defElement) };
        chainNames.AddRange(chain.Ancestors.Select(a => a.Name));
        if (!chain.IsComplete && chain.Ancestors[^1].ParentName is { } tail) chainNames.Add($"{tail} *(unresolved)*");

        var markdown = string.Join("\n\n", [
            $"**{directParent.Name}** — `{(directParent.IsAbstract ? "Abstract " : "")}{directParent.DefTagName}`",
            $"Chain: `{string.Join("` → `", chainNames)}`",
            $"Defined in {directParent.SourceLabel} (`{directParent.FileName}:{directParent.NameRange.Start.Line + 1}`)"
        ]);
        return new HoverResult(markdown, span);
    }

    private static string GetDefDisplayLabel(XmlElement defElement) =>
        GetAttr(defElement, "Name")?.Value is { } name && !string.IsNullOrWhiteSpace(name)
            ? name
            : defElement.HasChildren && defElement.Children.FirstOrDefault(c =>
                c.IsOpenTagComplete && c.Name == "defName" && !string.IsNullOrWhiteSpace(c.InnerText)) is { } defNameEl
                ? defNameEl.InnerText!
                : defElement.Name;

    private static bool IsInsideOpenTagAttributes(XmlElement element, int offset) {
        if (string.IsNullOrEmpty(element.Name) || offset <= element.NameSpan.End) return false;
        var openEnd = element.IsOpenTagComplete
            ? element.OpenTagSpan.End - (element.IsSelfClosing ? 2 : 1)
            : element.OpenTagSpan.End;
        return offset <= openEnd;
    }

    private IReadOnlyList<CompletionCandidate> GetAttributeValueCompletions(XmlElement element, XmlAttribute attr) {
        if (attr.Name.Equals("ParentName", StringComparison.OrdinalIgnoreCase) && IsTopLevelDef(element)) {
            return GetParentNameCompletions(element);
        }

        if (attr.Name.Equals("Class", StringComparison.OrdinalIgnoreCase)) return GetClassAttributeCompletions(element);
        if (attr.Name.Equals("Abstract", StringComparison.OrdinalIgnoreCase) ||
            attr.Name.Equals("Inherit", StringComparison.OrdinalIgnoreCase) ||
            attr.Name.Equals("IsNull", StringComparison.OrdinalIgnoreCase)) {
            return BoolAttrCompletions;
        }

        return [];
    }

    private IReadOnlyList<CompletionCandidate> GetAttributeNameCompletions(XmlElement element, int offset,
        string rootName) {
        if (element.Parent is null) return [];
        var candidates = rootName == schema.RootElementName
            ? (IsTopLevelDef(element) ? TopLevelAttrCandidates : ChildAttrCandidates)
            : rootName == "Patch"
                ? PatchAttrCandidates
                : null;
        if (candidates is null) return [];

        if (!element.HasAttributes) return candidates;
        var existing = element.Attributes
            .Where(a => !a.NameSpan.ContainsInclusive(offset))
            .Select(a => a.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        return existing.Count == 0
            ? candidates
            : candidates.Where(c => !existing.Contains(c.Label)).ToArray();
    }

    private IReadOnlyList<CompletionCandidate> GetDefRefValueCompletions(SchemaType defRefType) {
        var ver = InheritanceIndex.DefVersion;
        if (_cachedDefVersion != ver) {
            _defRefCompletionsCache.Clear();
            _cachedDefVersion = ver;
        }

        if (_defRefCompletionsCache.TryGetValue(defRefType.FullName, out var cached)) return cached;

        var items = InheritanceIndex.GetDefsByCompatibleTags(GetAssignableDefTags(defRefType))
            .OrderBy(d => d.IsFromMod ? 0 : 1)
            .ThenBy(d => d.DefName, StringComparer.Ordinal)
            .Select(d => new CompletionCandidate(
                d.DefName,
                CompletionKind.Reference,
                $"[{d.SourceLabel}] {d.DefTagName}",
                d.Label is not null
                    ? $"{d.Label}\n\nDefined in {d.SourceLabel} (`{d.FileName}`)"
                    : $"Defined in {d.SourceLabel} (`{d.FileName}`)",
                InsertText: d.DefName,
                SortText: (d.IsFromMod ? "0_" : "1_") + d.DefName))
            .ToArray();

        return _defRefCompletionsCache[defRefType.FullName] = items;
    }

    private IReadOnlyList<CompletionCandidate> GetClassAttributeCompletions(XmlElement element) {
        if (ResolveElementSchema(element, applyTargetClassOverride: false) is not { } declared) return [];

        return schema.FindSubclasses(declared.Type.FullName)
            .Where(sub => sub.XmlName != element.Name)
            .Select(sub => new CompletionCandidate(
                sub.XmlName,
                CompletionKind.Class,
                FormatTypeDetail(sub.BaseTypeName, sub.AssemblyName),
                null,
                InsertText: sub.XmlName,
                SortText: (sub.IsFromMod ? "0_" : "1_") + sub.XmlName))
            .ToArray();
    }

    private IReadOnlyList<CompletionCandidate> GetParentNameCompletions(XmlElement defElement) {
        var ver = InheritanceIndex.NamedDefVersion;
        if (_cachedNamedDefVersion != ver) {
            _parentNameCompletionsCache.Clear();
            _cachedNamedDefVersion = ver;
        }

        if (!_parentNameCompletionsCache.TryGetValue(defElement.Name, out var allItems)) {
            var compatible = GetCompatibleDefTagNames(defElement.Name);
            allItems = InheritanceIndex.GetAllNamedDefs()
                .Where(e => compatible.Contains(e.DefTagName))
                .OrderBy(e => e.IsFromMod ? 0 : 1)
                .ThenBy(e => e.Name, StringComparer.Ordinal)
                .Select(e => new CompletionCandidate(
                    e.Name,
                    CompletionKind.Class,
                    $"[{e.SourceLabel}] {(e.IsAbstract ? "Abstract " : "")}{e.DefTagName}",
                    e.ParentName is not null
                        ? $"Inherits from `{e.ParentName}`\n\nDefined in {e.SourceLabel} (`{e.FileName}`)"
                        : $"Defined in {e.SourceLabel} (`{e.FileName}`)",
                    InsertText: e.Name,
                    SortText: (e.IsFromMod ? "0_" : "1_") + e.Name))
                .ToArray();
            _parentNameCompletionsCache[defElement.Name] = allItems;
        }

        var selfName = GetAttr(defElement, "Name")?.Value;
        return string.IsNullOrEmpty(selfName) ? allItems : allItems.Where(i => i.Label != selfName).ToArray();
    }

    private IReadOnlyList<CompletionCandidate> GetChildTagCompletions(XmlElement parent, bool hasLeadingOpenBracket) {
        if (ResolveElementSchema(parent) is not { } resolved) return [];
        var parentType = resolved.Type;
        var prefix = hasLeadingOpenBracket ? "" : "<";

        if (parentType.Kind == SchemaTypeKind.List && parentType.ItemType is { } itemType) {
            return [
                new(parentType.ItemElementName, CompletionKind.Field, itemType.Name,
                    $"List item of type `{itemType.Name}`.",
                    InsertText: BuildTagSnippet(prefix, parentType.ItemElementName, itemType), IsSnippet: true,
                    TriggerSuggest: TriggersTagOrValueSuggest(itemType))
            ];
        }

        if (parentType.Kind != SchemaTypeKind.Object) return [];

        var existingNames = !parentType.AllowRepeatableChildren && parent.HasChildren
            ? parent.Children.Where(c => c.IsOpenTagComplete && !string.IsNullOrEmpty(c.Name)).Select(c => c.Name)
                .ToHashSet(StringComparer.Ordinal)
            : null;
        var isRootDefs = parent.Parent is null && parent.Name == schema.RootElementName;

        Dictionary<string, InheritedFieldValue?>? inheritedScalars = null;
        if (!isRootDefs &&
            TryGetDefAndObjectPath(parent, out var defElem, out var pathFromDef, out var insideList) &&
            !insideList && GetAttr(defElem, "ParentName") is not null) {
            inheritedScalars = new Dictionary<string, InheritedFieldValue?>(StringComparer.Ordinal);
            InheritanceIndex.CollectInheritedDirectScalars(defElem, pathFromDef, inheritedScalars);
        }

        var sortedFields = parentType.GetSortedFields();
        var results = new List<CompletionCandidate>(sortedFields.Length);
        var kind = isRootDefs ? CompletionKind.Class : CompletionKind.Field;

        foreach (var field in sortedFields) {
            if (existingNames is not null && existingNames.Contains(field.Name)) continue;

            InheritedFieldValue? inherited = null;
            if (inheritedScalars is not null && IsScalarKind(field.Type.Kind)) {
                inheritedScalars.TryGetValue(field.Name, out inherited);
            }

            var detail = isRootDefs ? FormatTypeDetail(field.Type.BaseTypeName, field.Type.AssemblyName)
                : inherited is not null ? $"{field.Type.Name} (inherited: {inherited.Value})"
                : field.DefaultValue is not null ? $"{field.Type.Name} = {field.DefaultValue}"
                : field.Type.Name;

            results.Add(new CompletionCandidate(
                field.Name, kind, detail, field.Description ?? field.Type.Description,
                InsertText: BuildTagSnippet(prefix, field.Name, field.Type), IsSnippet: true,
                SortText: (field.IsFromMod ? "0_" : "1_") + field.Name,
                TriggerSuggest: !isRootDefs && TriggersTagOrValueSuggest(field.Type)));
        }

        return results;
    }

    private HashSet<string> GetAssignableDefTags(SchemaType defRefType) {
        if (_assignableDefTagsCache.TryGetValue(defRefType.FullName, out var cached)) return cached;

        var tags = new HashSet<string>(StringComparer.Ordinal) { defRefType.Name };
        foreach (var sub in schema.FindSubclasses(defRefType.FullName)) tags.Add(sub.XmlName);
        return _assignableDefTagsCache[defRefType.FullName] = tags;
    }

    private HashSet<string> GetCompatibleDefTagNames(string defTagName) {
        if (_compatibleDefTagsCache.TryGetValue(defTagName, out var cached)) return cached;

        var compatible = new HashSet<string>(StringComparer.Ordinal) { defTagName };
        if (schema.RootType.Fields.TryGetValue(defTagName, out var defField)) {
            var cur = defField.Type.BaseTypeName;
            for (var guard = 0; !string.IsNullOrWhiteSpace(cur) && guard < 16; guard++) {
                compatible.Add(cur);
                cur = schema.ResolveType(cur)?.BaseTypeName;
            }
        }

        return _compatibleDefTagsCache[defTagName] = compatible;
    }

    private (SchemaType Type, SchemaField? Field, bool IsAlias)? ResolveElementSchema(XmlElement target,
        bool applyTargetClassOverride = true) {
        var chain = GetAncestorChain(target);
        if (chain.Count == 0 || !schema.TryGetRoot(chain[^1].Name, out var currentType)) return null;

        SchemaField? currentField = null;
        var currentIsAlias = false;

        for (var i = chain.Count - 2; i >= 0; i--) {
            var next = chain[i];
            var applyClass = applyTargetClassOverride || i > 0;
            if (currentType.Kind == SchemaTypeKind.Object) {
                if (!currentType.TryResolveField(next.Name, out var field, out var isAlias)) return null;
                currentField = field;
                currentIsAlias = isAlias;
                currentType = applyClass ? ApplyClassOverride(next, field.Type) : field.Type;
            } else if (currentType.Kind == SchemaTypeKind.List && currentType.ItemType is not null &&
                       next.Name == currentType.ItemElementName) {
                currentField = null;
                currentIsAlias = false;
                currentType = applyClass ? ApplyClassOverride(next, currentType.ItemType) : currentType.ItemType;
            } else {
                return null;
            }
        }

        return (currentType, currentField, currentIsAlias);
    }

    private SchemaType ApplyClassOverride(XmlElement element, SchemaType declaredType) =>
        GetAttr(element, "Class")?.Value is { } cls && !string.IsNullOrWhiteSpace(cls)
            ? schema.ResolveType(cls) ?? SchemaType.Opaque(cls)
            : declaredType;

    private struct ValidationState(List<AnalysisDiagnostic> diagnostics, DiagnosticSeverity? redundantSeverity) {
        public readonly List<AnalysisDiagnostic> Diagnostics = diagnostics;
        public readonly DiagnosticSeverity? RedundantSeverity = redundantSeverity;
        public readonly List<string> PathSegments = new(8);
        public ParentChainResolution? ParentChain;
        public int InheritFalseDepth;
        public int InsideListDepth;

        public void ResetForDef(ParentChainResolution? parentChain, bool defInheritFalse) {
            PathSegments.Clear();
            ParentChain = parentChain;
            InheritFalseDepth = defInheritFalse ? 1 : 0;
            InsideListDepth = 0;
        }
    }

    private void ValidateElement(XmlElement element, SchemaType declaredType, SchemaField? field,
        ref ValidationState state) {
        if (!element.IsOpenTagComplete) return;

        var effectiveType = declaredType;
        if (GetAttr(element, "Class") is { } classAttr && !string.IsNullOrWhiteSpace(classAttr.Value)) {
            var resolved = schema.ResolveType(classAttr.Value);
            if (resolved is null) {
                state.Diagnostics.Add(new AnalysisDiagnostic("PAP016", DiagnosticSeverity.Warning,
                    classAttr.ValueSpan ?? classAttr.FullSpan,
                    $"Could not resolve Class='{classAttr.Value}' in loaded assemblies."));
                return;
            }

            effectiveType = resolved;
        }

        switch (effectiveType.Kind) {
            case SchemaTypeKind.Object: ValidateObjectElement(element, effectiveType, ref state); break;
            case SchemaTypeKind.List: ValidateListElement(element, effectiveType, ref state); break;
            case SchemaTypeKind.Opaque: break;
            default: ValidateScalarElement(element, effectiveType, field, ref state); break;
        }
    }

    private void ValidateObjectElement(XmlElement element, SchemaType type, ref ValidationState state) {
        if (!element.HasChildren) return;
        var seen = !type.AllowRepeatableChildren && element.Children.Count > 1
            ? new HashSet<string>(StringComparer.Ordinal)
            : null;

        foreach (var child in element.Children) {
            if (!child.IsOpenTagComplete || string.IsNullOrEmpty(child.Name)) continue;
            if (!type.TryResolveField(child.Name, out var childField, out _)) {
                state.Diagnostics.Add(new AnalysisDiagnostic("PAP011", DiagnosticSeverity.Error, child.NameSpan,
                    $"Unknown element '<{child.Name}>' in '{type.Name}'."));
                continue;
            }

            if (seen is not null && !seen.Add(childField.Name)) {
                state.Diagnostics.Add(new AnalysisDiagnostic("PAP012", DiagnosticSeverity.Warning, child.NameSpan,
                    $"Duplicate field '<{child.Name}>' in '{type.Name}'."));
            }

            ValidateChildInPath(child, childField.Type, childField, ref state);
        }
    }

    private void ValidateListElement(XmlElement element, SchemaType type, ref ValidationState state) {
        if (type.ItemType is null or { Kind: SchemaTypeKind.Opaque } || !element.HasChildren) return;
        foreach (var child in element.Children) {
            if (!child.IsOpenTagComplete || string.IsNullOrEmpty(child.Name)) continue;
            if (child.Name != type.ItemElementName) {
                state.Diagnostics.Add(new AnalysisDiagnostic("PAP013", DiagnosticSeverity.Error, child.NameSpan,
                    $"Expected '<{type.ItemElementName}>' inside list '{element.Name}', found '<{child.Name}>'."));
                continue;
            }

            ValidateChildInPath(child, type.ItemType, field: null, ref state);
        }
    }

    private void ValidateChildInPath(XmlElement child, SchemaType childType, SchemaField? field,
        ref ValidationState state) {
        var isLi = child.Name == "li";
        var inheritFalse = DefInheritanceIndex.HasInheritFalse(child);
        state.PathSegments.Add(child.Name);
        if (isLi) state.InsideListDepth++;
        if (inheritFalse) state.InheritFalseDepth++;

        ValidateElement(child, childType, field, ref state);

        if (inheritFalse) state.InheritFalseDepth--;
        if (isLi) state.InsideListDepth--;
        state.PathSegments.RemoveAt(state.PathSegments.Count - 1);
    }

    private void ValidateScalarElement(XmlElement element, SchemaType type, SchemaField? field,
        ref ValidationState state) {
        if (element.HasChildren) {
            // [Flags] enums in RimWorld can be specified as `<li>FlagA</li>` child lists
            if (type is { Kind: SchemaTypeKind.Enum, IsFlagsEnum: true }) {
                foreach (var child in element.Children) {
                    if (!child.IsOpenTagComplete) continue;
                    if (child.Name != "li") {
                        state.Diagnostics.Add(new AnalysisDiagnostic("PAP013", DiagnosticSeverity.Error, child.NameSpan,
                            $"Expected '<li>' inside flags enum '{element.Name}', found '<{child.Name}>'."));
                    } else if (!IsValidEnumToken(type, child.InnerText ?? "")) {
                        state.Diagnostics.Add(new AnalysisDiagnostic("PAP015", DiagnosticSeverity.Error,
                            child.InnerTextSpan ?? child.NameSpan,
                            $"Invalid {type.Name} value '{child.InnerText ?? ""}'."));
                    }
                }

                return;
            }

            foreach (var child in element.Children) {
                if (child.IsOpenTagComplete) {
                    state.Diagnostics.Add(new AnalysisDiagnostic("PAP014", DiagnosticSeverity.Error, child.NameSpan,
                        $"Scalar field '<{element.Name}>' ({type.Name}) cannot contain child element '<{child.Name}>'."));
                }
            }

            return;
        }

        if (element.IsSelfClosing || DefInheritanceIndex.HasIsNullTrue(element)) return;

        var value = element.InnerText ?? "";
        var isValid = type.Kind switch {
            SchemaTypeKind.Int => long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out _),
            SchemaTypeKind.Float => double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out _),
            SchemaTypeKind.Bool => bool.TryParse(value, out _),
            SchemaTypeKind.Enum => IsValidEnumValue(type, value),
            _ => true
        };

        if (!isValid) {
            state.Diagnostics.Add(new AnalysisDiagnostic("PAP015", DiagnosticSeverity.Error,
                element.InnerTextSpan ?? element.NameSpan,
                $"Invalid {type.Name} value '{value}' for '<{element.Name}>'."));
            return;
        }

        if (state.RedundantSeverity is not { } severity) return;

        if (state.ParentChain is null || state.InsideListDepth > 0) {
            AddRedundantDefaultIfMatch(element, type.Kind, field, value, severity, state.Diagnostics);
            return;
        }

        var inherited = InheritanceIndex.ResolveInheritedScalarValue(
            state.ParentChain, state.InheritFalseDepth > 0, state.PathSegments, out var chainResolved);

        if (inherited is not null) {
            if (ValuesEqual(type.Kind, value, inherited.Value)) {
                state.Diagnostics.Add(new AnalysisDiagnostic("PAP021", severity, element.FullSpan,
                    $"Redundant field '<{element.Name}>': value '{value}' is already inherited from '{inherited.SourceName}'.") {
                    Tags = UnnecessaryTags,
                    TargetElementName = element.Name
                });
            }

            return;
        }

        if (chainResolved) AddRedundantDefaultIfMatch(element, type.Kind, field, value, severity, state.Diagnostics);
    }

    private static void AddRedundantDefaultIfMatch(
        XmlElement element, SchemaTypeKind kind, SchemaField? field, string value,
        DiagnosticSeverity severity, List<AnalysisDiagnostic> diagnostics) {
        if (field?.DefaultValue is not null && ValuesEqual(kind, value, field.DefaultValue)) {
            diagnostics.Add(new AnalysisDiagnostic("PAP020", severity, element.FullSpan,
                $"Redundant field '<{element.Name}>': value '{value}' matches the default value '{field.DefaultValue}'.") {
                Tags = UnnecessaryTags,
                TargetElementName = element.Name
            });
        }
    }

    private InheritedFieldValue? ResolveInheritedForElement(XmlElement element) {
        if (!TryGetDefAndObjectPath(element, out var defElement, out var objectPath, out var insideList) ||
            insideList || objectPath.Count == 0 || GetAttr(defElement, "ParentName") is null) {
            return null;
        }

        var cutOff = DefInheritanceIndex.HasInheritFalse(defElement) ||
                     objectPath.Any(DefInheritanceIndex.HasInheritFalse);
        return InheritanceIndex.ResolveInheritedScalarValue(
            InheritanceIndex.ResolveParentChain(defElement), cutOff, objectPath.Select(e => e.Name).ToArray(), out _);
    }

    private bool IsTopLevelDef(XmlElement element) =>
        element.Parent is { Parent: null } p && p.Name == schema.RootElementName;

    private bool IsRootRepeatableChild(XmlElement element) =>
        element.Parent is { Parent: null } p &&
        schema.TryGetRoot(p.Name, out var rootType) &&
        rootType.AllowRepeatableChildren;

    private bool IsDefNameElement(XmlElement element) =>
        element.Name == "defName" && element.Parent is not null && IsTopLevelDef(element.Parent);

    private bool TryGetDefAndObjectPath(XmlElement element, out XmlElement defElement, out List<XmlElement> objectPath,
        out bool insideList) {
        objectPath = [];
        insideList = false;
        defElement = null!;
        var chain = GetAncestorChain(element);
        if (chain.Count < 2 || chain[^1].Name != schema.RootElementName) return false;

        defElement = chain[^2];
        for (var i = chain.Count - 3; i >= 0; i--) {
            if (chain[i].Name == "li") insideList = true;
            objectPath.Add(chain[i]);
        }

        return true;
    }

    private static List<XmlElement> GetAncestorChain(XmlElement element) {
        var chain = new List<XmlElement>(8);
        for (var cur = element; cur is not null; cur = cur.Parent) chain.Add(cur);
        return chain;
    }

    private static List<DefinitionResult> BuildReferenceList(DefinitionResult? declaration,
        IEnumerable<DefinitionResult> references) {
        var results = new List<DefinitionResult>();
        if (declaration is not null) results.Add(declaration);
        results.AddRange(references
            .OrderBy(r => r.Uri, StringComparer.OrdinalIgnoreCase)
            .ThenBy(r => r.TargetRange.Start.Line)
            .ThenBy(r => r.TargetRange.Start.Character));
        return results;
    }

    private static List<TextSpan> MergeDeletionSpans(TextSpan[] spans) {
        Array.Sort(spans, static (a, b) => a.Start != b.Start ? a.Start.CompareTo(b.Start) : a.End.CompareTo(b.End));
        var merged = new List<TextSpan>(spans.Length);
        foreach (var span in spans) {
            if (merged.Count > 0 && span.Start <= merged[^1].End) {
                merged[^1] = new TextSpan(merged[^1].Start, Math.Max(merged[^1].End, span.End));
            } else {
                merged.Add(span);
            }
        }

        return merged;
    }

    private static string FormatTypeDetail(string? baseTypeName, string? assemblyName) =>
        $"{(baseTypeName is not null ? $": {baseTypeName}" : "")}{(assemblyName is not null ? $" ({assemblyName})" : "")}"
            .Trim();

    private static string BuildTagSnippet(string prefix, string tagName, SchemaType type) =>
        type.RequiresClassAttribute
            ? $"{prefix}{tagName} Class=\"$1\">\n\t$0\n</{tagName}>"
            : type.Kind is SchemaTypeKind.Object or SchemaTypeKind.List
                ? $"{prefix}{tagName}>\n\t$0\n</{tagName}>"
                : $"{prefix}{tagName}>$0</{tagName}>";

    private static bool TriggersTagOrValueSuggest(SchemaType type) =>
        type.RequiresClassAttribute ||
        type.Kind is SchemaTypeKind.Bool or SchemaTypeKind.Enum or SchemaTypeKind.DefRef;

    private static XmlAttribute? GetAttr(XmlElement element, string name) => DefInheritanceIndex.GetAttr(element, name);

    private static XmlAttribute? GetAttrAtOffset(XmlElement element, string name, int offset) =>
        GetAttr(element, name) is { } attr && !string.IsNullOrWhiteSpace(attr.Value) &&
        attr.FullSpan.ContainsInclusive(offset)
            ? attr
            : null;

    private static bool IsScalarKind(SchemaTypeKind kind) =>
        kind is SchemaTypeKind.String or SchemaTypeKind.Int or SchemaTypeKind.Float or SchemaTypeKind.Bool
            or SchemaTypeKind.Enum or SchemaTypeKind.DefRef;

    private static bool IsValidEnumValue(SchemaType type, string value) {
        if (type.EnumValues.Count == 0) return true;
        if (string.IsNullOrWhiteSpace(value)) return false;
        if (!type.IsFlagsEnum) return IsValidEnumToken(type, value);

        var parts = value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return parts.Length > 0 && parts.All(p => IsValidEnumToken(type, p));
    }

    private static bool IsValidEnumToken(SchemaType type, string token) =>
        type.ContainsEnumValue(token) ||
        long.TryParse(token, NumberStyles.Integer, CultureInfo.InvariantCulture, out _);

    private static bool ValuesEqual(SchemaTypeKind kind, string actual, string expected) => kind switch {
        SchemaTypeKind.String or SchemaTypeKind.DefRef => string.Equals(actual, expected, StringComparison.Ordinal),
        SchemaTypeKind.Int => long.TryParse(actual, NumberStyles.Integer, CultureInfo.InvariantCulture, out var a) &&
                              long.TryParse(expected, NumberStyles.Integer, CultureInfo.InvariantCulture, out var b) &&
                              a == b,
        SchemaTypeKind.Float => double.TryParse(actual, NumberStyles.Float, CultureInfo.InvariantCulture, out var fa) &&
                                double.TryParse(expected, NumberStyles.Float, CultureInfo.InvariantCulture,
                                    out var fb) && Math.Abs(fa - fb) < 1e-6,
        SchemaTypeKind.Bool => bool.TryParse(actual, out var ba) && bool.TryParse(expected, out var bb) && ba == bb,
        SchemaTypeKind.Enum => string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase),
        _ => false
    };
}