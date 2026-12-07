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
    string Message,
    IReadOnlyList<DiagnosticTag>? Tags = null,
    string? TargetElementName = null);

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
        new CompletionCandidate("true", CompletionKind.Keyword, "bool", "Boolean true"),
        new CompletionCandidate("false", CompletionKind.Keyword, "bool", "Boolean false")
    ];
    private static readonly CompletionCandidate[] BoolAttrCompletions = [
        new CompletionCandidate("True", CompletionKind.Keyword, "bool", null),
        new CompletionCandidate("False", CompletionKind.Keyword, "bool", null)
    ];

    private AnalyzerOptions _options = options ?? new AnalyzerOptions();

    // Schema-derived caches (immutable for lifetime of SchemaRegistry)
    private readonly Dictionary<string, HashSet<string>> _assignableDefTagsCache = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HashSet<string>> _compatibleDefTagsCache = new(StringComparer.Ordinal);
    private readonly Dictionary<string, CompletionCandidate[]> _classCompletionsCache = new(StringComparer.Ordinal);

    // Index-versioned completion caches (automatically invalidated on DefInheritanceIndex mutation)
    private int _cachedDefVersion = -1;
    private readonly Dictionary<string, CompletionCandidate[]> _defRefCompletionsCache = new(StringComparer.Ordinal);

    private int _cachedNamedDefVersion = -1;
    private readonly Dictionary<string, CompletionCandidate[]> _parentNameCompletionsCache = new(StringComparer.Ordinal);

    // Last-diagnosed cache for GetCodeActions (avoids re-diagnosing on cursor move right after didChange)
    private XmlDocument? _lastDiagnosedDoc;
    private AnalyzerOptions? _lastDiagnosedOptions;
    private int _lastDiagnosedNamedDefVersion = -1;
    private IReadOnlyList<AnalysisDiagnostic>? _lastDiagnostics;

    public AnalyzerOptions Options {
        get => _options;
        set => _options = value;
    }

    public DefInheritanceIndex? InheritanceIndex => inheritanceIndex;

    public IReadOnlyList<AnalysisDiagnostic> Diagnose(XmlDocument document) {
        var diagnostics = new List<AnalysisDiagnostic>();

        var root = document.Root;
        if (root is null || string.IsNullOrEmpty(root.Name)) {
            return diagnostics;
        }

        if (root.Name != schema.RootElementName) {
            if (!schema.IgnoreUnrecognizedRoots) {
                diagnostics.Add(new AnalysisDiagnostic(
                    "PAP010",
                    DiagnosticSeverity.Error,
                    root.NameSpan,
                    $"Unknown root element '<{root.Name}>'. Expected '<{schema.RootElementName}>'."));
            }
            return diagnostics;
        }

        var state = new ValidationState(diagnostics, _options.RedundantDefaultSeverity);
        if (root.HasChildren) {
            var rootType = schema.RootType;
            var children = root.Children;
            for (var i = 0; i < children.Count; i++) {
                var defElement = children[i];
                if (!defElement.IsOpenTagComplete || string.IsNullOrEmpty(defElement.Name)) continue;

                // Resolve parent chain ONCE per top-level Def (used for both cycle check and all descendant scalar checks!)
                ParentChainResolution? parentChain = null;
                var hasParentName = false;
                var defInheritFalse = false;

                if (defElement.HasAttributes) {
                    var parentAttr = GetAttribute(defElement, "ParentName");
                    if (parentAttr is not null && !string.IsNullOrWhiteSpace(parentAttr.Value)) {
                        hasParentName = true;
                        if (inheritanceIndex is not null) {
                            parentChain = inheritanceIndex.ResolveParentChain(defElement);
                            if (parentChain.HasCycle) {
                                diagnostics.Add(new AnalysisDiagnostic(
                                    "PAP018",
                                    DiagnosticSeverity.Error,
                                    parentAttr.ValueSpan ?? parentAttr.FullSpan,
                                    $"Circular inheritance detected involving '{parentChain.CycleTarget}'."));
                            }
                        }
                    }

                    defInheritFalse = DefInheritanceIndex.HasInheritFalse(defElement);
                }

                if (!rootType.TryResolveField(defElement.Name, out var defField, out _)) {
                    diagnostics.Add(new AnalysisDiagnostic(
                        "PAP011",
                        DiagnosticSeverity.Error,
                        defElement.NameSpan,
                        $"Unknown element '<{defElement.Name}>' in '{rootType.Name}'."));
                    continue;
                }

                state.BeginTopLevelDef(hasParentName, parentChain, defInheritFalse);
                ValidateElement(defElement, defField.Type, defField, ref state, depth: 0);
                state.EndTopLevelDef();
            }
        }

        _lastDiagnosedDoc = document;
        _lastDiagnosedOptions = _options;
        _lastDiagnosedNamedDefVersion = inheritanceIndex?.NamedDefVersion ?? 0;
        _lastDiagnostics = diagnostics;

        return diagnostics;
    }

    public IReadOnlyList<CodeActionCandidate> GetCodeActions(XmlDocument document, TextSpan requestedSpan) {
        var currentVersion = inheritanceIndex?.NamedDefVersion ?? 0;
        IReadOnlyList<AnalysisDiagnostic> diagnostics;
        if (ReferenceEquals(_lastDiagnosedDoc, document) &&
            Equals(_lastDiagnosedOptions, _options) &&
            _lastDiagnosedNamedDefVersion == currentVersion &&
            _lastDiagnostics is not null) {
            diagnostics = _lastDiagnostics;
        } else {
            diagnostics = Diagnose(document);
        }

        List<AnalysisDiagnostic>? redundantAll = null;
        for (var i = 0; i < diagnostics.Count; i++) {
            var d = diagnostics[i];
            if (d.Code is "PAP020" or "PAP021") {
                redundantAll ??= [];
                redundantAll.Add(d);
            }
        }

        if (redundantAll is null || redundantAll.Count == 0) {
            return [];
        }

        List<AnalysisDiagnostic>? overlapping = null;
        for (var i = 0; i < redundantAll.Count; i++) {
            var d = redundantAll[i];
            if (d.Span.Overlaps(requestedSpan)) {
                overlapping ??= [];
                overlapping.Add(d);
            }
        }

        if (overlapping is null || overlapping.Count == 0) {
            return [];
        }

        var actions = new List<CodeActionCandidate>(overlapping.Count + 1);
        for (var i = 0; i < overlapping.Count; i++) {
            var diag = overlapping[i];
            var deleteSpan = document.Source.ExpandToFullLinesIfAlone(diag.Span);
            var title = diag.TargetElementName is not null
                ? $"Remove redundant '<{diag.TargetElementName}>'"
                : "Remove redundant field";

            actions.Add(new CodeActionCandidate(
                title,
                Kind: "quickfix",
                IsPreferred: true,
                Edits: [new TextEdit(deleteSpan, "")],
                Diagnostics: [diag]));
        }

        if (redundantAll.Count >= 2) {
            var expanded = new TextSpan[redundantAll.Count];
            for (var i = 0; i < redundantAll.Count; i++) {
                expanded[i] = document.Source.ExpandToFullLinesIfAlone(redundantAll[i].Span);
            }
            var mergedSpans = MergeDeletionSpans(expanded);
            var edits = new TextEdit[mergedSpans.Count];
            for (var i = 0; i < mergedSpans.Count; i++) {
                edits[i] = new TextEdit(mergedSpans[i], "");
            }

            actions.Add(new CodeActionCandidate(
                $"Remove all redundant fields ({redundantAll.Count})",
                Kind: "quickfix",
                IsPreferred: false,
                Edits: edits,
                Diagnostics: redundantAll));
        }

        return actions;
    }

    public DefinitionResult? GoToDefinition(XmlDocument document, TextPosition position) {
        if (inheritanceIndex is null) return null;

        var offset = document.Source.GetOffset(position);
        var element = document.FindElementAt(offset);
        if (element is null) return null;

        if (IsTopLevelDef(element)) {
            var parentAttr = GetAttribute(element, "ParentName");
            if (parentAttr is not null &&
                !string.IsNullOrWhiteSpace(parentAttr.Value) &&
                parentAttr.FullSpan.ContainsInclusive(offset)) {
                var target = inheritanceIndex.FindByName(parentAttr.Value);
                return target is not null ? new DefinitionResult(target.Uri, target.NameRange) : null;
            }

            // Clicking on a Mod-registered `Name="..."` returns its own location so VS Code triggers Peek References
            var nameAttr = GetAttribute(element, "Name");
            if (nameAttr is not null &&
                !string.IsNullOrWhiteSpace(nameAttr.Value) &&
                nameAttr.FullSpan.ContainsInclusive(offset)) {
                var self = inheritanceIndex.FindByName(nameAttr.Value);
                return self is { IsFromMod: true } ? new DefinitionResult(self.Uri, self.NameRange) : null;
            }

            return null;
        }

        // Clicking on `<defName>Foo</defName>` of a Mod Def returns itself so VS Code triggers Peek References
        if (IsDefNameElement(element) &&
            element.InnerTextSpan is { } defNameSpan &&
            defNameSpan.ContainsInclusive(offset) &&
            !string.IsNullOrWhiteSpace(element.InnerText)) {
            var defTagName = element.Parent!.Name;
            var self = inheritanceIndex.FindDefSingleTag(element.InnerText, defTagName);
            return self is { IsFromMod: true } ? new DefinitionResult(self.Uri, self.DefNameRange) : null;
        }

        // Clicking on a DefRef element's value (e.g. `<workSkill>Crafting</workSkill>` or `<li>CWF_Workbench</li>`)
        if (element.InnerTextSpan is { } valSpan &&
            valSpan.ContainsInclusive(offset) &&
            !string.IsNullOrWhiteSpace(element.InnerText)) {
            var resolved = ResolveElementSchema(element);
            if (resolved is { Type.Kind: SchemaTypeKind.DefRef } r) {
                var compatibleTags = GetAssignableDefTags(r.Type);
                var target = inheritanceIndex.FindDef(element.InnerText, compatibleTags);
                return target is not null ? new DefinitionResult(target.Uri, target.DefNameRange) : null;
            }
        }

        return null;
    }

    public IReadOnlyList<DefinitionResult> FindReferences(
        XmlDocument document,
        TextPosition position,
        bool includeDeclaration = true) {
        if (inheritanceIndex is null) return [];

        var offset = document.Source.GetOffset(position);
        var element = document.FindElementAt(offset);
        if (element is null) return [];

        if (IsTopLevelDef(element)) {
            return FindParentNameReferences(element, offset, includeDeclaration);
        }

        return FindDefNameReferences(element, offset, includeDeclaration);
    }

    private IReadOnlyList<DefinitionResult> FindParentNameReferences(
        XmlElement element,
        int offset,
        bool includeDeclaration) {
        string? targetName = null;
        var nameAttr = GetAttribute(element, "Name");
        if (nameAttr is not null &&
            !string.IsNullOrWhiteSpace(nameAttr.Value) &&
            nameAttr.FullSpan.ContainsInclusive(offset)) {
            targetName = nameAttr.Value;
        } else {
            var parentAttr = GetAttribute(element, "ParentName");
            if (parentAttr is not null &&
                !string.IsNullOrWhiteSpace(parentAttr.Value) &&
                parentAttr.FullSpan.ContainsInclusive(offset)) {
                targetName = parentAttr.Value;
            }
        }

        if (targetName is null) return [];

        var target = inheritanceIndex!.FindByName(targetName);
        if (target is not { IsFromMod: true }) {
            return [];
        }

        var refs = inheritanceIndex.FindParentReferences(targetName);
        var results = new List<DefinitionResult>(refs.Count + (includeDeclaration ? 1 : 0));
        if (includeDeclaration) {
            results.Add(new DefinitionResult(target.Uri, target.NameRange));
        }

        if (refs.Count > 0) {
            var sorted = new List<ParentReference>(refs);
            sorted.Sort(static (a, b) => {
                var c = StringComparer.OrdinalIgnoreCase.Compare(a.Uri, b.Uri);
                if (c != 0) return c;
                c = a.Range.Start.Line.CompareTo(b.Range.Start.Line);
                return c != 0 ? c : a.Range.Start.Character.CompareTo(b.Range.Start.Character);
            });
            for (var i = 0; i < sorted.Count; i++) {
                results.Add(new DefinitionResult(sorted[i].Uri, sorted[i].Range));
            }
        }

        return results;
    }

    private IReadOnlyList<DefinitionResult> FindDefNameReferences(
        XmlElement element,
        int offset,
        bool includeDeclaration) {
        if (element.InnerTextSpan is not { } valSpan ||
            !valSpan.ContainsInclusive(offset) ||
            string.IsNullOrWhiteSpace(element.InnerText)) {
            return [];
        }

        DefEntry? target = null;
        if (IsDefNameElement(element)) {
            var defTagName = element.Parent!.Name;
            target = inheritanceIndex!.FindDefSingleTag(element.InnerText, defTagName);
        } else {
            var resolved = ResolveElementSchema(element);
            if (resolved is { Type.Kind: SchemaTypeKind.DefRef } r) {
                target = inheritanceIndex!.FindDef(element.InnerText, GetAssignableDefTags(r.Type));
            }
        }

        if (target is not { IsFromMod: true }) {
            return [];
        }

        var compatibleExpectedTags = GetCompatibleDefTagNames(target.DefTagName);
        var refs = inheritanceIndex!.FindDefReferences(target.DefName, compatibleExpectedTags);
        var results = new List<DefinitionResult>(refs.Count + (includeDeclaration ? 1 : 0));
        if (includeDeclaration) {
            results.Add(new DefinitionResult(target.Uri, target.DefNameRange));
        }

        if (refs.Count > 0) {
            var sorted = new List<DefReference>(refs);
            sorted.Sort(static (a, b) => {
                var c = StringComparer.OrdinalIgnoreCase.Compare(a.Uri, b.Uri);
                if (c != 0) return c;
                c = a.Range.Start.Line.CompareTo(b.Range.Start.Line);
                return c != 0 ? c : a.Range.Start.Character.CompareTo(b.Range.Start.Character);
            });
            for (var i = 0; i < sorted.Count; i++) {
                results.Add(new DefinitionResult(sorted[i].Uri, sorted[i].Range));
            }
        }

        return results;
    }

    public HoverResult? Hover(XmlDocument document, TextPosition position) {
        var offset = document.Source.GetOffset(position);
        var element = document.FindElementAt(offset);
        if (element is null) return null;

        // Hover on ParentName attribute of a top-level Def
        if (inheritanceIndex is not null && IsTopLevelDef(element)) {
            var parentAttr = GetAttribute(element, "ParentName");
            if (parentAttr is not null &&
                !string.IsNullOrWhiteSpace(parentAttr.Value) &&
                parentAttr.FullSpan.ContainsInclusive(offset)) {
                return BuildParentNameHover(element, parentAttr);
            }
        }

        // Hover on DefRef value text (e.g. `<li>CWF_Workbench</li>` or `<workSkill>Crafting</workSkill>`)
        if (inheritanceIndex is not null &&
            element.InnerTextSpan is { } valueSpan &&
            valueSpan.ContainsInclusive(offset) &&
            !string.IsNullOrWhiteSpace(element.InnerText)) {
            var valueSchema = ResolveElementSchema(element);
            if (valueSchema is { Type.Kind: SchemaTypeKind.DefRef } vr) {
                var targetDef = inheritanceIndex.FindDef(element.InnerText, GetAssignableDefTags(vr.Type));
                if (targetDef is not null) {
                    var hoverLines = new List<string>(3) {
                        $"**{targetDef.DefName}** — `{targetDef.DefTagName}`"
                    };
                    if (targetDef.Label is not null) {
                        hoverLines.Add($"Label: `{targetDef.Label}`");
                    }
                    var lineNum = targetDef.DefNameRange.Start.Line + 1;
                    hoverLines.Add($"Defined in {targetDef.SourceLabel} (`{targetDef.FileName}:{lineNum}`)");
                    return new HoverResult(string.Join("\n\n", hoverLines), valueSpan);
                }
            }
        }

        TextSpan? hoveredSpan = null;
        if (element.NameSpan.ContainsInclusive(offset)) {
            hoveredSpan = element.NameSpan;
        } else if (element.CloseNameSpan is { } closeSpan && closeSpan.ContainsInclusive(offset)) {
            hoveredSpan = closeSpan;
        }

        if (hoveredSpan is null) return null;

        var resolved = ResolveElementSchema(element);
        if (resolved is null) return null;

        var (type, field, isAlias) = resolved.Value;
        var lines = new List<string>(5);
        if (field is not null && !IsTopLevelDef(element)) {
            var header = field.DeclaringType is not null
                ? $"{type.Name} {field.DeclaringType}.{field.Name}"
                : $"{type.Name} {field.Name}";
            lines.Add($"```csharp\n{header}\n```");
            if (isAlias) {
                lines.Add($"Alias for `{field.Name}` (`[LoadAlias]`)");
            }
            if (field.DefaultValue is not null) {
                lines.Add($"Default: `{field.DefaultValue}`");
            }

            if (type.Kind is SchemaTypeKind.String or SchemaTypeKind.Int or SchemaTypeKind.Float
                or SchemaTypeKind.Bool or SchemaTypeKind.Enum or SchemaTypeKind.DefRef) {
                var inherited = ResolveInheritedForElement(element);
                if (inherited is not null) {
                    lines.Add($"Inherited from `{inherited.SourceName}` ({inherited.SourceLabel}): `{inherited.Value}`");
                }
            }

            if (!string.IsNullOrWhiteSpace(field.Description)) {
                lines.Add(field.Description);
            } else if (!string.IsNullOrWhiteSpace(type.Description)) {
                lines.Add(type.Description);
            }
        } else {
            var header = type.BaseTypeName is not null
                ? $"{type.FullName ?? type.Name} : {type.BaseTypeName}"
                : type.FullName ?? type.Name;
            lines.Add($"```csharp\n{header}\n```");
            if (type.AssemblyName is not null) {
                lines.Add($"Assembly: `{type.AssemblyName}`");
            }
            if (!string.IsNullOrWhiteSpace(type.Description)) {
                lines.Add(type.Description);
            }
        }

        return new HoverResult(string.Join("\n\n", lines), hoveredSpan.Value);
    }

    public IReadOnlyList<CompletionCandidate> Complete(XmlDocument document, TextPosition position) {
        var offset = document.Source.GetOffset(position);
        var content = document.Source.Content;

        // Root completion when document is empty or user is typing root tag
        if (document.Root is null ||
            (!document.Root.IsOpenTagComplete && document.Root.OpenTagSpan.ContainsInclusive(offset))) {
            var hasLeadingLt = document.Root is not null || (offset > 0 && content[offset - 1] == '<');
            var prefix = hasLeadingLt ? "" : "<";
            return [
                new CompletionCandidate(
                    schema.RootElementName,
                    CompletionKind.Class,
                    schema.RootType.Name,
                    schema.RootType.Description,
                    InsertText: $"{prefix}{schema.RootElementName}>\n\t$0\n</{schema.RootElementName}>",
                    IsSnippet: true)
            ];
        }

        if (schema.IgnoreUnrecognizedRoots && document.Root.Name != schema.RootElementName) {
            return [];
        }

        var element = document.FindElementAt(offset);
        if (element is null) return [];

        // Attribute value & attribute name completions inside an element's open tag
        if (IsInsideOpenTagAttributes(element, offset)) {
            if (element.HasAttributes) {
                var attrs = element.Attributes;
                for (var i = 0; i < attrs.Count; i++) {
                    var attr = attrs[i];
                    if (attr.ValueSpan is { } vs && vs.ContainsInclusive(offset)) {
                        return GetAttributeValueCompletions(element, attr);
                    }
                }
            }

            return GetAttributeNameCompletions(element, offset);
        }

        // Case 1: Cursor is inside an incomplete tag name like `<` or `<ti`
        if (!element.IsOpenTagComplete && element.OpenTagSpan.ContainsInclusive(offset)) {
            var parent = element.Parent;
            return parent is null ? [] : GetChildTagCompletions(parent, hasLeadingOpenBracket: true);
        }

        // Case 2: Cursor is inside an open element's body
        if (element.IsOpenTagComplete && !element.IsSelfClosing &&
            offset >= element.ContentStartOffset && offset <= element.ContentEndOffset) {
            var resolved = ResolveElementSchema(element);
            if (resolved is null) return [];

            var (type, _, _) = resolved.Value;
            var hasLeadingLt = offset > 0 && content[offset - 1] == '<';

            if (type.Kind == SchemaTypeKind.Bool && !hasLeadingLt) {
                return BoolCompletions;
            }

            if (type.Kind == SchemaTypeKind.Enum && type.EnumValues is not null && !hasLeadingLt) {
                var vals = type.EnumValues;
                var items = new CompletionCandidate[vals.Count];
                for (var i = 0; i < vals.Count; i++) {
                    items[i] = new CompletionCandidate(vals[i], CompletionKind.EnumMember, type.Name, null);
                }
                return items;
            }

            if (type.Kind == SchemaTypeKind.DefRef && inheritanceIndex is not null && !hasLeadingLt) {
                return GetDefRefValueCompletions(type);
            }

            if (type.Kind is SchemaTypeKind.Object or SchemaTypeKind.List) {
                return GetChildTagCompletions(element, hasLeadingOpenBracket: hasLeadingLt);
            }
        }

        return [];
    }

    private HoverResult BuildParentNameHover(XmlElement defElement, XmlAttribute parentAttr) {
        var chain = inheritanceIndex!.ResolveParentChain(defElement);
        var span = parentAttr.ValueSpan is { Length: > 0 } vs ? vs : parentAttr.FullSpan;

        if (chain.HasCycle) {
            return new HoverResult($"Circular inheritance detected involving `{chain.CycleTarget}`.", span);
        }

        if (chain.Ancestors.Count == 0) {
            return new HoverResult($"Parent `{parentAttr.Value}` was not found in loaded RimWorld/Mod Defs.", span);
        }

        var directParent = chain.Ancestors[0];
        var lines = new List<string>(3) {
            $"**{directParent.Name}** — `{(directParent.IsAbstract ? "Abstract " : "")}{directParent.DefTagName}`"
        };

        var chainNames = new List<string>(chain.Ancestors.Count + 2) {
            GetDefDisplayLabel(defElement)
        };
        for (var i = 0; i < chain.Ancestors.Count; i++) {
            chainNames.Add(chain.Ancestors[i].Name);
        }
        if (!chain.IsComplete && chain.Ancestors[^1].ParentName is { } unresolvedTail) {
            chainNames.Add($"{unresolvedTail} *(unresolved)*");
        }
        lines.Add($"Chain: `{string.Join("` → `", chainNames)}`");

        var locationLine = directParent.NameRange.Start.Line + 1;
        lines.Add($"Defined in {directParent.SourceLabel} (`{directParent.FileName}:{locationLine}`)");

        return new HoverResult(string.Join("\n\n", lines), span);
    }

    private static string GetDefDisplayLabel(XmlElement defElement) {
        var name = GetAttribute(defElement, "Name")?.Value;
        if (!string.IsNullOrWhiteSpace(name)) {
            return name;
        }

        if (defElement.HasChildren) {
            foreach (var child in defElement.Children) {
                if (child.IsOpenTagComplete && child.Name == "defName" && !string.IsNullOrWhiteSpace(child.InnerText)) {
                    return child.InnerText;
                }
            }
        }

        return defElement.Name;
    }

    private static bool IsInsideOpenTagAttributes(XmlElement element, int offset) {
        if (string.IsNullOrEmpty(element.Name)) return false;
        if (offset <= element.NameSpan.End) return false;

        var openEnd = element.IsOpenTagComplete
            ? element.OpenTagSpan.End - (element.IsSelfClosing ? 2 : 1)
            : element.OpenTagSpan.End;

        return offset <= openEnd;
    }

    private IReadOnlyList<CompletionCandidate> GetAttributeValueCompletions(
        XmlElement element,
        XmlAttribute attr) {
        if (string.Equals(attr.Name, "ParentName", StringComparison.OrdinalIgnoreCase) &&
            inheritanceIndex is not null &&
            IsTopLevelDef(element)) {
            return GetParentNameCompletions(element);
        }

        if (string.Equals(attr.Name, "Class", StringComparison.OrdinalIgnoreCase)) {
            return GetClassAttributeCompletions(element);
        }

        if (attr.Name.Equals("Abstract", StringComparison.OrdinalIgnoreCase) ||
            attr.Name.Equals("Inherit", StringComparison.OrdinalIgnoreCase) ||
            attr.Name.Equals("IsNull", StringComparison.OrdinalIgnoreCase)) {
            return BoolAttrCompletions;
        }

        return [];
    }

    private IReadOnlyList<CompletionCandidate> GetAttributeNameCompletions(XmlElement element, int offset) {
        if (element.Parent is null) return [];

        HashSet<string>? existing = null;
        if (element.HasAttributes) {
            var attrs = element.Attributes;
            for (var i = 0; i < attrs.Count; i++) {
                var a = attrs[i];
                if (!a.NameSpan.ContainsInclusive(offset)) {
                    existing ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    existing.Add(a.Name);
                }
            }
        }

        var isDef = IsTopLevelDef(element);

        (string Name, string Detail, string Doc, string Snippet, bool TriggerSuggest)[] candidates = isDef
            ? [
                ("ParentName", "RimWorld inheritance", "Inherit fields from a base Def defined with `Name=\"...\"`.", "ParentName=\"$1\"$0", true),
                ("Name", "RimWorld inheritance", "Register this Def as an inheritable base name.", "Name=\"$1\"$0", false),
                ("Abstract", "RimWorld inheritance", "Mark as abstract template (not instantiated as a live Def).", "Abstract=\"$1\"$0", true),
                ("Class", "RimWorld polymorphism", "Override the concrete C# class instantiated for this element.", "Class=\"$1\"$0", true),
                ("Inherit", "RimWorld inheritance", "Set to `False` to stop inheriting from `ParentName`.", "Inherit=\"False\"$0", false),
                ("MayRequire", "RimWorld conditional", "Load only when the specified packageId is active.", "MayRequire=\"$1\"$0", false),
                ("MayRequireAnyOf", "RimWorld conditional", "Load when any of the comma-separated packageIds are active.", "MayRequireAnyOf=\"$1\"$0", false)
            ]
            : [
                ("Class", "RimWorld polymorphism", "Override the concrete C# class instantiated for this element.", "Class=\"$1\"$0", true),
                ("Inherit", "RimWorld inheritance", "Set to `False` to stop inheriting this subtree from parent.", "Inherit=\"False\"$0", false),
                ("IsNull", "RimWorld null marker", "Explicitly set this field to `null`.", "IsNull=\"True\"$0", false),
                ("MayRequire", "RimWorld conditional", "Load only when the specified packageId is active.", "MayRequire=\"$1\"$0", false),
                ("MayRequireAnyOf", "RimWorld conditional", "Load when any of the comma-separated packageIds are active.", "MayRequireAnyOf=\"$1\"$0", false)
            ];

        var results = new List<CompletionCandidate>(candidates.Length);
        for (var i = 0; i < candidates.Length; i++) {
            var (name, detail, doc, snippet, triggerSuggest) = candidates[i];
            if (existing is not null && existing.Contains(name)) continue;

            results.Add(new CompletionCandidate(
                name,
                CompletionKind.Property,
                detail,
                doc,
                InsertText: snippet,
                IsSnippet: true,
                SortText: $"{i:D2}_{name}",
                TriggerSuggest: triggerSuggest));
        }

        return results;
    }

    private IReadOnlyList<CompletionCandidate> GetDefRefValueCompletions(SchemaType defRefType) {
        var ver = inheritanceIndex!.DefVersion;
        if (_cachedDefVersion != ver) {
            _defRefCompletionsCache.Clear();
            _cachedDefVersion = ver;
        }

        var cacheKey = defRefType.FullName ?? defRefType.Name;
        if (_defRefCompletionsCache.TryGetValue(cacheKey, out var cached)) {
            return cached;
        }

        var compatibleTags = GetAssignableDefTags(defRefType);
        var entries = new List<DefEntry>(256);
        foreach (var d in inheritanceIndex.GetDefsByCompatibleTags(compatibleTags)) {
            entries.Add(d);
        }

        entries.Sort(static (a, b) => {
            var modCmp = (a.IsFromMod ? 0 : 1).CompareTo(b.IsFromMod ? 0 : 1);
            return modCmp != 0 ? modCmp : string.CompareOrdinal(a.DefName, b.DefName);
        });

        var items = new CompletionCandidate[entries.Count];
        for (var i = 0; i < entries.Count; i++) {
            var d = entries[i];
            var detail = $"[{d.SourceLabel}] {d.DefTagName}";
            var doc = d.Label is not null
                ? $"{d.Label}\n\nDefined in {d.SourceLabel} (`{d.FileName}`)"
                : $"Defined in {d.SourceLabel} (`{d.FileName}`)";
            var sortPrefix = d.IsFromMod ? "0_" : "1_";

            items[i] = new CompletionCandidate(
                d.DefName,
                CompletionKind.Reference,
                detail,
                doc,
                InsertText: d.DefName,
                IsSnippet: false,
                SortText: sortPrefix + d.DefName);
        }

        _defRefCompletionsCache[cacheKey] = items;
        return items;
    }

    private HashSet<string> GetAssignableDefTags(SchemaType defRefType) {
        var key = defRefType.FullName ?? defRefType.Name;
        if (_assignableDefTagsCache.TryGetValue(key, out var cached)) {
            return cached;
        }

        var tags = new HashSet<string>(StringComparer.Ordinal) { defRefType.Name };
        if (!string.IsNullOrWhiteSpace(defRefType.FullName)) {
            var subs = schema.FindSubclasses(defRefType.FullName);
            for (var i = 0; i < subs.Count; i++) {
                tags.Add(subs[i].XmlName);
            }
        }
        _assignableDefTagsCache[key] = tags;
        return tags;
    }

    private IReadOnlyList<CompletionCandidate> GetClassAttributeCompletions(XmlElement element) {
        var declared = ResolveElementSchema(element, applyTargetClassOverride: false);
        var baseFullName = declared?.Type.FullName;
        if (string.IsNullOrWhiteSpace(baseFullName)) {
            return [];
        }

        if (!_classCompletionsCache.TryGetValue(baseFullName, out var allItems)) {
            var subs = schema.FindSubclasses(baseFullName);
            allItems = new CompletionCandidate[subs.Count];
            for (var i = 0; i < subs.Count; i++) {
                var sub = subs[i];
                var basePart = sub.BaseTypeName is not null ? $": {sub.BaseTypeName}" : "";
                var asmPart = sub.AssemblyName is not null ? $" ({sub.AssemblyName})" : "";
                var detail = $"{basePart}{asmPart}".Trim();
                var sortPrefix = sub.IsFromMod ? "0_" : "1_";

                allItems[i] = new CompletionCandidate(
                    sub.XmlName,
                    CompletionKind.Class,
                    detail,
                    null,
                    InsertText: sub.XmlName,
                    IsSnippet: false,
                    SortText: sortPrefix + sub.XmlName);
            }
            _classCompletionsCache[baseFullName] = allItems;
        }

        // Check if element.Name appears in allItems; if not, return cached array directly!
        var excludeIdx = -1;
        for (var i = 0; i < allItems.Length; i++) {
            if (string.Equals(allItems[i].Label, element.Name, StringComparison.Ordinal)) {
                excludeIdx = i;
                break;
            }
        }

        if (excludeIdx < 0) return allItems;

        var filtered = new CompletionCandidate[allItems.Length - 1];
        if (excludeIdx > 0) Array.Copy(allItems, 0, filtered, 0, excludeIdx);
        if (excludeIdx < allItems.Length - 1) Array.Copy(allItems, excludeIdx + 1, filtered, excludeIdx, allItems.Length - excludeIdx - 1);
        return filtered;
    }

    private IReadOnlyList<CompletionCandidate> GetParentNameCompletions(XmlElement defElement) {
        var ver = inheritanceIndex!.NamedDefVersion;
        if (_cachedNamedDefVersion != ver) {
            _parentNameCompletionsCache.Clear();
            _cachedNamedDefVersion = ver;
        }

        var defTagName = defElement.Name;
        if (!_parentNameCompletionsCache.TryGetValue(defTagName, out var allItems)) {
            var compatibleTags = GetCompatibleDefTagNames(defTagName);
            var matched = new List<NamedDefEntry>(128);
            foreach (var entry in inheritanceIndex.GetAllNamedDefs()) {
                if (compatibleTags.Contains(entry.DefTagName)) {
                    matched.Add(entry);
                }
            }

            matched.Sort(static (a, b) => {
                var modCmp = (a.IsFromMod ? 0 : 1).CompareTo(b.IsFromMod ? 0 : 1);
                return modCmp != 0 ? modCmp : string.CompareOrdinal(a.Name, b.Name);
            });

            allItems = new CompletionCandidate[matched.Count];
            for (var i = 0; i < matched.Count; i++) {
                var entry = matched[i];
                var abstractPrefix = entry.IsAbstract ? "Abstract " : "";
                var detail = $"[{entry.SourceLabel}] {abstractPrefix}{entry.DefTagName}";
                var doc = entry.ParentName is not null
                    ? $"Inherits from `{entry.ParentName}`\n\nDefined in {entry.SourceLabel} (`{entry.FileName}`)"
                    : $"Defined in {entry.SourceLabel} (`{entry.FileName}`)";
                var sortPrefix = entry.IsFromMod ? "0_" : "1_";

                allItems[i] = new CompletionCandidate(
                    entry.Name,
                    CompletionKind.Class,
                    detail,
                    doc,
                    InsertText: entry.Name,
                    IsSnippet: false,
                    SortText: sortPrefix + entry.Name);
            }

            _parentNameCompletionsCache[defTagName] = allItems;
        }

        var selfName = GetAttribute(defElement, "Name")?.Value;
        if (string.IsNullOrEmpty(selfName)) {
            return allItems;
        }

        var excludeIdx = -1;
        for (var i = 0; i < allItems.Length; i++) {
            if (string.Equals(allItems[i].Label, selfName, StringComparison.Ordinal)) {
                excludeIdx = i;
                break;
            }
        }

        if (excludeIdx < 0) return allItems;

        var filtered = new CompletionCandidate[allItems.Length - 1];
        if (excludeIdx > 0) Array.Copy(allItems, 0, filtered, 0, excludeIdx);
        if (excludeIdx < allItems.Length - 1) Array.Copy(allItems, excludeIdx + 1, filtered, excludeIdx, allItems.Length - excludeIdx - 1);
        return filtered;
    }

    private HashSet<string> GetCompatibleDefTagNames(string defTagName) {
        if (_compatibleDefTagsCache.TryGetValue(defTagName, out var cached)) {
            return cached;
        }

        var compatible = new HashSet<string>(StringComparer.Ordinal) { defTagName };
        if (schema.RootType.Fields.TryGetValue(defTagName, out var defField)) {
            var currentBase = defField.Type.BaseTypeName;
            var guard = 0;
            while (!string.IsNullOrWhiteSpace(currentBase) && guard++ < 16) {
                compatible.Add(currentBase);
                var resolved = schema.ResolveType(currentBase);
                currentBase = resolved?.BaseTypeName;
            }
        }

        _compatibleDefTagsCache[defTagName] = compatible;
        return compatible;
    }

    private IReadOnlyList<CompletionCandidate> GetChildTagCompletions(
        XmlElement parent,
        bool hasLeadingOpenBracket) {
        var resolved = ResolveElementSchema(parent);
        if (resolved is null) return [];

        var (parentType, _, _) = resolved.Value;
        var prefix = hasLeadingOpenBracket ? "" : "<";

        if (parentType.Kind == SchemaTypeKind.List && parentType.ItemType is not null) {
            var itemTag = parentType.ItemElementName;
            var snippet = parentType.ItemType.Kind is SchemaTypeKind.Object or SchemaTypeKind.List
                ? $"{prefix}{itemTag}>\n\t$0\n</{itemTag}>"
                : $"{prefix}{itemTag}>$0</{itemTag}>";

            return [
                new CompletionCandidate(
                    itemTag,
                    CompletionKind.Field,
                    parentType.ItemType.Name,
                    $"List item of type `{parentType.ItemType.Name}`.",
                    InsertText: snippet,
                    IsSnippet: true,
                    TriggerSuggest: parentType.ItemType.Kind is SchemaTypeKind.Bool or SchemaTypeKind.Enum or SchemaTypeKind.DefRef)
            ];
        }

        if (parentType.Kind != SchemaTypeKind.Object) return [];

        HashSet<string>? existingNames = null;
        if (!parentType.AllowRepeatableChildren && parent.HasChildren) {
            var children = parent.Children;
            existingNames = new HashSet<string>(children.Count, StringComparer.Ordinal);
            for (var i = 0; i < children.Count; i++) {
                var c = children[i];
                if (c.IsOpenTagComplete && !string.IsNullOrEmpty(c.Name)) {
                    existingNames.Add(c.Name);
                }
            }
        }

        var isRootDefs = parent.Parent is null && parent.Name == schema.RootElementName;

        // Collect all inherited direct scalar children in ONE ancestor walk instead of 150x walks!
        Dictionary<string, InheritedFieldValue?>? inheritedScalars = null;
        if (!isRootDefs && inheritanceIndex is not null &&
            TryGetDefAndObjectPath(parent, out var defElem, out var pathFromDef, out var insideList) &&
            !insideList &&
            GetAttribute(defElem, "ParentName") is not null) {
            inheritedScalars = new Dictionary<string, InheritedFieldValue?>(StringComparer.Ordinal);
            inheritanceIndex.CollectInheritedDirectScalars(defElem, pathFromDef, inheritedScalars);
        }

        var sortedFields = parentType.GetSortedFields();
        var results = new List<CompletionCandidate>(sortedFields.Length);
        var kind = isRootDefs ? CompletionKind.Class : CompletionKind.Field;

        for (var i = 0; i < sortedFields.Length; i++) {
            var field = sortedFields[i];
            if (existingNames is not null && existingNames.Contains(field.Name)) {
                continue;
            }

            InheritedFieldValue? inherited = null;
            if (inheritedScalars is not null &&
                field.Type.Kind is SchemaTypeKind.String or SchemaTypeKind.Int or SchemaTypeKind.Float or SchemaTypeKind.Bool or SchemaTypeKind.Enum or SchemaTypeKind.DefRef) {
                inheritedScalars.TryGetValue(field.Name, out inherited);
            }

            var detail = BuildCompletionDetail(field, isRootDefs, inherited);
            var snippet = field.Type.Kind is SchemaTypeKind.Object or SchemaTypeKind.List
                ? $"{prefix}{field.Name}>\n\t$0\n</{field.Name}>"
                : $"{prefix}{field.Name}>$0</{field.Name}>";

            var sortPrefix = field.IsFromMod ? "0_" : "1_";

            results.Add(new CompletionCandidate(
                field.Name,
                kind,
                detail,
                field.Description ?? field.Type.Description,
                InsertText: snippet,
                IsSnippet: true,
                SortText: sortPrefix + field.Name,
                TriggerSuggest: !isRootDefs && field.Type.Kind is SchemaTypeKind.Bool or SchemaTypeKind.Enum or SchemaTypeKind.DefRef));
        }

        return results;
    }

    private static string BuildCompletionDetail(SchemaField field, bool isRootDefs, InheritedFieldValue? inherited) {
        if (isRootDefs) {
            var basePart = field.Type.BaseTypeName is not null ? $": {field.Type.BaseTypeName}" : "";
            var asmPart = field.Type.AssemblyName is not null ? $" ({field.Type.AssemblyName})" : "";
            return $"{basePart}{asmPart}".Trim();
        }

        if (inherited is not null) {
            return $"{field.Type.Name} (inherited: {inherited.Value})";
        }

        return field.DefaultValue is not null
            ? $"{field.Type.Name} = {field.DefaultValue}"
            : field.Type.Name;
    }

    private (SchemaType Type, SchemaField? Field, bool IsAlias)? ResolveElementSchema(
        XmlElement target,
        bool applyTargetClassOverride = true) {
        var chain = new List<XmlElement>(8);
        for (var cur = target; cur is not null; cur = cur.Parent) {
            chain.Add(cur);
        }

        if (chain.Count == 0) return null;
        var root = chain[^1];
        if (root.Name != schema.RootElementName) return null;

        var currentType = schema.RootType;
        SchemaField? currentField = null;
        var currentIsAlias = false;

        for (var i = chain.Count - 2; i >= 0; i--) {
            var next = chain[i];
            var applyClass = applyTargetClassOverride || i > 0;

            if (currentType.Kind == SchemaTypeKind.Object) {
                if (!currentType.TryResolveField(next.Name, out var field, out var isAlias)) {
                    return null;
                }
                currentField = field;
                currentIsAlias = isAlias;
                currentType = applyClass ? ApplyClassOverride(next, field.Type) : field.Type;
            } else if (currentType.Kind == SchemaTypeKind.List &&
                       currentType.ItemType is not null &&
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

    private SchemaType ApplyClassOverride(XmlElement element, SchemaType declaredType) {
        if (!element.HasAttributes) return declaredType;
        var classAttr = GetAttribute(element, "Class");
        if (classAttr is null || string.IsNullOrWhiteSpace(classAttr.Value)) {
            return declaredType;
        }

        return schema.ResolveType(classAttr.Value) ?? SchemaType.Opaque(classAttr.Value);
    }

    private struct ValidationState(List<AnalysisDiagnostic> diagnostics, DiagnosticSeverity? redundantSeverity) {
        public readonly List<AnalysisDiagnostic> Diagnostics = diagnostics;
        public readonly DiagnosticSeverity? RedundantSeverity = redundantSeverity;
        public readonly List<string> PathSegments = new(8);
        private readonly List<HashSet<string>> _seenPool = new(8);

        public bool HasParentName;
        public ParentChainResolution? ParentChain;
        public int InheritFalseDepth;
        public int InsideListDepth;

        public void BeginTopLevelDef(bool hasParentName, ParentChainResolution? parentChain, bool defInheritFalse) {
            HasParentName = hasParentName;
            ParentChain = parentChain;
            InheritFalseDepth = defInheritFalse ? 1 : 0;
            InsideListDepth = 0;
            PathSegments.Clear();
        }

        public void EndTopLevelDef() {
            PathSegments.Clear();
            HasParentName = false;
            ParentChain = null;
            InheritFalseDepth = 0;
            InsideListDepth = 0;
        }

        public HashSet<string> RentSeenSet(int depth) {
            while (_seenPool.Count <= depth) {
                _seenPool.Add(new HashSet<string>(StringComparer.Ordinal));
            }
            var set = _seenPool[depth];
            set.Clear();
            return set;
        }
    }

    private void ValidateElement(
        XmlElement element,
        SchemaType declaredType,
        SchemaField? field,
        ref ValidationState state,
        int depth) {
        if (!element.IsOpenTagComplete) return;

        var effectiveType = declaredType;
        if (element.HasAttributes) {
            var classAttr = GetAttribute(element, "Class");
            if (classAttr is not null && !string.IsNullOrWhiteSpace(classAttr.Value)) {
                var resolved = schema.ResolveType(classAttr.Value);
                if (resolved is null) {
                    state.Diagnostics.Add(new AnalysisDiagnostic(
                        "PAP016",
                        DiagnosticSeverity.Warning,
                        classAttr.ValueSpan ?? classAttr.FullSpan,
                        $"Could not resolve Class='{classAttr.Value}' in loaded assemblies."));
                    return;
                }
                effectiveType = resolved;
            }
        }

        switch (effectiveType.Kind) {
            case SchemaTypeKind.Object:
                ValidateObjectElement(element, effectiveType, ref state, depth);
                break;
            case SchemaTypeKind.List:
                ValidateListElement(element, effectiveType, ref state, depth);
                break;
            case SchemaTypeKind.Opaque:
                break;
            default:
                ValidateScalarElement(element, effectiveType, field, ref state);
                break;
        }
    }

    private void ValidateObjectElement(
        XmlElement element,
        SchemaType type,
        ref ValidationState state,
        int depth) {
        if (!element.HasChildren) return;

        var children = element.Children;
        var count = children.Count;
        var checkDuplicates = !type.AllowRepeatableChildren && count > 1;
        HashSet<string>? seen = checkDuplicates ? state.RentSeenSet(depth) : null;

        for (var i = 0; i < count; i++) {
            var child = children[i];
            if (!child.IsOpenTagComplete || string.IsNullOrEmpty(child.Name)) continue;

            if (!type.TryResolveField(child.Name, out var childField, out _)) {
                state.Diagnostics.Add(new AnalysisDiagnostic(
                    "PAP011",
                    DiagnosticSeverity.Error,
                    child.NameSpan,
                    $"Unknown element '<{child.Name}>' in '{type.Name}'."));
                continue;
            }

            if (seen is not null && !seen.Add(childField.Name)) {
                state.Diagnostics.Add(new AnalysisDiagnostic(
                    "PAP012",
                    DiagnosticSeverity.Warning,
                    child.NameSpan,
                    $"Duplicate field '<{child.Name}>' in '{type.Name}'."));
            }

            var isLi = child.Name == "li";
            var childInheritFalse = DefInheritanceIndex.HasInheritFalse(child);

            state.PathSegments.Add(child.Name);
            if (isLi) state.InsideListDepth++;
            if (childInheritFalse) state.InheritFalseDepth++;

            ValidateElement(child, childField.Type, childField, ref state, depth + 1);

            if (childInheritFalse) state.InheritFalseDepth--;
            if (isLi) state.InsideListDepth--;
            state.PathSegments.RemoveAt(state.PathSegments.Count - 1);
        }
    }

    private void ValidateListElement(
        XmlElement element,
        SchemaType type,
        ref ValidationState state,
        int depth) {
        if (type.ItemType is null || type.ItemType.Kind == SchemaTypeKind.Opaque || !element.HasChildren) {
            return;
        }

        var itemElementName = type.ItemElementName;
        var itemType = type.ItemType;
        var children = element.Children;

        for (var i = 0; i < children.Count; i++) {
            var child = children[i];
            if (!child.IsOpenTagComplete || string.IsNullOrEmpty(child.Name)) continue;

            if (child.Name != itemElementName) {
                state.Diagnostics.Add(new AnalysisDiagnostic(
                    "PAP013",
                    DiagnosticSeverity.Error,
                    child.NameSpan,
                    $"Expected '<{itemElementName}>' inside list '{element.Name}', found '<{child.Name}>'."));
                continue;
            }

            var isLi = child.Name == "li";
            var childInheritFalse = DefInheritanceIndex.HasInheritFalse(child);

            state.PathSegments.Add(child.Name);
            if (isLi) state.InsideListDepth++;
            if (childInheritFalse) state.InheritFalseDepth++;

            ValidateElement(child, itemType, field: null, ref state, depth + 1);

            if (childInheritFalse) state.InheritFalseDepth--;
            if (isLi) state.InsideListDepth--;
            state.PathSegments.RemoveAt(state.PathSegments.Count - 1);
        }
    }

    private void ValidateScalarElement(
        XmlElement element,
        SchemaType type,
        SchemaField? field,
        ref ValidationState state) {
        if (element.HasChildren) {
            var children = element.Children;
            // [Flags] enums in RimWorld can be specified as `<li>FlagA</li>` child lists
            if (type.Kind == SchemaTypeKind.Enum && type.IsFlagsEnum) {
                for (var i = 0; i < children.Count; i++) {
                    var child = children[i];
                    if (!child.IsOpenTagComplete) continue;
                    if (child.Name != "li") {
                        state.Diagnostics.Add(new AnalysisDiagnostic(
                            "PAP013",
                            DiagnosticSeverity.Error,
                            child.NameSpan,
                            $"Expected '<li>' inside flags enum '{element.Name}', found '<{child.Name}>'."));
                        continue;
                    }
                    var itemVal = child.InnerText ?? "";
                    if (!IsValidEnumToken(type, itemVal)) {
                        state.Diagnostics.Add(new AnalysisDiagnostic(
                            "PAP015",
                            DiagnosticSeverity.Error,
                            child.InnerTextSpan ?? child.NameSpan,
                            $"Invalid {type.Name} value '{itemVal}'."));
                    }
                }
                return;
            }

            for (var i = 0; i < children.Count; i++) {
                var child = children[i];
                if (!child.IsOpenTagComplete) continue;
                state.Diagnostics.Add(new AnalysisDiagnostic(
                    "PAP014",
                    DiagnosticSeverity.Error,
                    child.NameSpan,
                    $"Scalar field '<{element.Name}>' ({type.Name}) cannot contain child element '<{child.Name}>'."));
            }
            return;
        }

        // Self-closing or `IsNull="True"` tags are valid empty/null markers in RimWorld
        if (element.IsSelfClosing || IsNullMarker(element)) {
            return;
        }

        var value = element.InnerText ?? "";
        var valueSpan = element.InnerTextSpan ?? element.NameSpan;

        // Parse & validate in one shot so we don't parse int/float/bool twice when checking redundancy
        long parsedLong = 0;
        double parsedDouble = 0;
        bool parsedBool = false;

        var isValid = type.Kind switch {
            SchemaTypeKind.String or SchemaTypeKind.DefRef => true,
            SchemaTypeKind.Int => long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out parsedLong),
            SchemaTypeKind.Float => double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out parsedDouble),
            SchemaTypeKind.Bool => bool.TryParse(value, out parsedBool),
            SchemaTypeKind.Enum => IsValidEnumValue(type, value),
            _ => true
        };

        if (!isValid) {
            state.Diagnostics.Add(new AnalysisDiagnostic(
                "PAP015",
                DiagnosticSeverity.Error,
                valueSpan,
                $"Invalid {type.Name} value '{value}' for '<{element.Name}>'."));
            return;
        }

        if (state.RedundantSeverity is not { } redundantSeverity) {
            return;
        }

        CheckRedundantScalarValue(element, type, field, value, parsedLong, parsedDouble, parsedBool, redundantSeverity, ref state);
    }

    private void CheckRedundantScalarValue(
        XmlElement element,
        SchemaType type,
        SchemaField? field,
        string value,
        long parsedLong,
        double parsedDouble,
        bool parsedBool,
        DiagnosticSeverity severity,
        ref ValidationState state) {
        var effectiveHasParent = state.HasParentName && state.InsideListDepth == 0;
        if (!effectiveHasParent) {
            if (field?.DefaultValue is not null &&
                ValuesEqualParsed(type.Kind, value, parsedLong, parsedDouble, parsedBool, field.DefaultValue)) {
                state.Diagnostics.Add(new AnalysisDiagnostic(
                    "PAP020",
                    severity,
                    element.FullSpan,
                    $"Redundant field '<{element.Name}>': value '{value}' matches the default value '{field.DefaultValue}'.",
                    Tags: UnnecessaryTags,
                    TargetElementName: element.Name));
            }
            return;
        }

        if (inheritanceIndex is null || state.ParentChain is null) {
            return;
        }

        var inherited = inheritanceIndex.ResolveInheritedScalarValue(
            state.ParentChain,
            cutOffInSelf: state.InheritFalseDepth > 0,
            state.PathSegments,
            out var chainResolved);

        if (inherited is not null) {
            if (ValuesEqualParsed(type.Kind, value, parsedLong, parsedDouble, parsedBool, inherited.Value)) {
                state.Diagnostics.Add(new AnalysisDiagnostic(
                    "PAP021",
                    severity,
                    element.FullSpan,
                    $"Redundant field '<{element.Name}>': value '{value}' is already inherited from '{inherited.SourceName}'.",
                    Tags: UnnecessaryTags,
                    TargetElementName: element.Name));
            }
            return;
        }

        if (chainResolved && field?.DefaultValue is not null &&
            ValuesEqualParsed(type.Kind, value, parsedLong, parsedDouble, parsedBool, field.DefaultValue)) {
            state.Diagnostics.Add(new AnalysisDiagnostic(
                "PAP020",
                severity,
                element.FullSpan,
                $"Redundant field '<{element.Name}>': value '{value}' matches the default value '{field.DefaultValue}'.",
                Tags: UnnecessaryTags,
                TargetElementName: element.Name));
        }
    }

    private InheritedFieldValue? ResolveInheritedForElement(XmlElement element) {
        if (inheritanceIndex is null) return null;
        if (!TryGetDefAndObjectPath(element, out var defElement, out var objectPath, out var insideList)) {
            return null;
        }

        if (insideList || objectPath.Count == 0 || GetAttribute(defElement, "ParentName") is null) {
            return null;
        }

        return inheritanceIndex.ResolveInheritedScalarValue(defElement, objectPath, out _);
    }

    private bool IsTopLevelDef(XmlElement element) =>
        element.Parent is not null &&
        element.Parent.Parent is null &&
        element.Parent.Name == schema.RootElementName;

    private bool IsDefNameElement(XmlElement element) =>
        element.Name == "defName" &&
        element.Parent is not null &&
        IsTopLevelDef(element.Parent);

    private bool TryGetDefAndObjectPath(
        XmlElement element,
        out XmlElement defElement,
        out List<XmlElement> objectPath,
        out bool insideList) {
        objectPath = [];
        insideList = false;
        defElement = null!;

        var chain = new List<XmlElement>(8);
        for (var cur = element; cur is not null; cur = cur.Parent) {
            chain.Add(cur);
        }

        // chain[^1] is <Defs>, chain[^2] is the top-level *Def element
        if (chain.Count < 2 || chain[^1].Name != schema.RootElementName) {
            return false;
        }

        defElement = chain[^2];
        for (var i = chain.Count - 3; i >= 0; i--) {
            var node = chain[i];
            if (node.Name == "li") {
                insideList = true;
            }
            objectPath.Add(node);
        }

        return true;
    }

    private static List<TextSpan> MergeDeletionSpans(TextSpan[] spans) {
        Array.Sort(spans, static (a, b) => {
            var c = a.Start.CompareTo(b.Start);
            return c != 0 ? c : a.End.CompareTo(b.End);
        });
        var merged = new List<TextSpan>(spans.Length);
        for (var i = 0; i < spans.Length; i++) {
            var span = spans[i];
            if (merged.Count > 0 && span.Start <= merged[^1].End) {
                var prev = merged[^1];
                merged[^1] = new TextSpan(prev.Start, Math.Max(prev.End, span.End));
            } else {
                merged.Add(span);
            }
        }
        return merged;
    }

    private static bool IsNullMarker(XmlElement element) {
        if (!element.HasAttributes) return false;
        var attr = GetAttribute(element, "IsNull");
        return attr is not null && attr.Value.Equals("true", StringComparison.OrdinalIgnoreCase);
    }

    private static XmlAttribute? GetAttribute(XmlElement element, string name) =>
        DefInheritanceIndex.GetAttr(element, name);

    private static bool IsValidEnumValue(SchemaType type, string value) {
        if (type.EnumValues is null || type.EnumValues.Count == 0) return true;
        if (string.IsNullOrWhiteSpace(value)) return false;

        if (type.IsFlagsEnum) {
            var hasToken = false;
            var span = value.AsSpan();
            while (!span.IsEmpty) {
                var comma = span.IndexOf(',');
                ReadOnlySpan<char> part;
                if (comma < 0) {
                    part = span.Trim();
                    span = default;
                } else {
                    part = span[..comma].Trim();
                    span = span[(comma + 1)..];
                }

                if (part.IsEmpty) continue;
                hasToken = true;
                if (!IsValidEnumToken(type, part)) return false;
            }
            return hasToken;
        }

        return IsValidEnumToken(type, value.AsSpan());
    }

    private static bool IsValidEnumToken(SchemaType type, string token) =>
        IsValidEnumToken(type, token.AsSpan());

    private static bool IsValidEnumToken(SchemaType type, ReadOnlySpan<char> token) =>
        type.ContainsEnumValue(token) ||
        long.TryParse(token, NumberStyles.Integer, CultureInfo.InvariantCulture, out _);

    private static bool ValuesEqualParsed(
        SchemaTypeKind kind,
        string actual,
        long actualLong,
        double actualDouble,
        bool actualBool,
        string expected) => kind switch {
        SchemaTypeKind.String or SchemaTypeKind.DefRef => string.Equals(actual, expected, StringComparison.Ordinal),
        SchemaTypeKind.Int =>
            long.TryParse(expected, NumberStyles.Integer, CultureInfo.InvariantCulture, out var b) &&
            actualLong == b,
        SchemaTypeKind.Float =>
            double.TryParse(expected, NumberStyles.Float, CultureInfo.InvariantCulture, out var fb) &&
            Math.Abs(actualDouble - fb) < 1e-6,
        SchemaTypeKind.Bool =>
            bool.TryParse(expected, out var bb) &&
            actualBool == bb,
        SchemaTypeKind.Enum => string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase),
        _ => false
    };
}
