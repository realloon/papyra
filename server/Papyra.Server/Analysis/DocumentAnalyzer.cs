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
    private AnalyzerOptions _options = options ?? new AnalyzerOptions();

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

        if (inheritanceIndex is not null) {
            foreach (var defElement in root.Children) {
                if (!defElement.IsOpenTagComplete) continue;
                var parentAttr = GetAttribute(defElement, "ParentName");
                if (parentAttr is null || string.IsNullOrWhiteSpace(parentAttr.Value)) continue;

                var chain = inheritanceIndex.ResolveParentChain(defElement);
                if (chain.HasCycle) {
                    diagnostics.Add(new AnalysisDiagnostic(
                        "PAP018",
                        DiagnosticSeverity.Error,
                        parentAttr.ValueSpan ?? parentAttr.FullSpan,
                        $"Circular inheritance detected involving '{chain.CycleTarget}'."));
                }
            }
        }

        ValidateElement(root, schema.RootType, field: null, diagnostics);
        return diagnostics;
    }

    public IReadOnlyList<CodeActionCandidate> GetCodeActions(XmlDocument document, TextSpan requestedSpan) {
        var diagnostics = Diagnose(document);
        var redundantAll = diagnostics.Where(d => d.Code is "PAP020" or "PAP021").ToArray();
        if (redundantAll.Length == 0) {
            return [];
        }

        var overlapping = redundantAll.Where(d => d.Span.Overlaps(requestedSpan)).ToArray();
        if (overlapping.Length == 0) {
            return [];
        }

        var actions = new List<CodeActionCandidate>();
        foreach (var diag in overlapping) {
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

        if (redundantAll.Length >= 2) {
            var mergedSpans = MergeDeletionSpans(
                redundantAll.Select(d => document.Source.ExpandToFullLinesIfAlone(d.Span)));

            actions.Add(new CodeActionCandidate(
                $"Remove all redundant fields ({redundantAll.Length})",
                Kind: "quickfix",
                IsPreferred: false,
                Edits: mergedSpans.Select(s => new TextEdit(s, "")).ToArray(),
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
            var self = inheritanceIndex.FindDef(element.InnerText, new HashSet<string>(StringComparer.Ordinal) { defTagName });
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

        var results = new List<DefinitionResult>();
        if (includeDeclaration) {
            results.Add(new DefinitionResult(target.Uri, target.NameRange));
        }

        foreach (var reference in inheritanceIndex.FindParentReferences(targetName)
                     .OrderBy(r => r.Uri, StringComparer.OrdinalIgnoreCase)
                     .ThenBy(r => r.Range.Start.Line)
                     .ThenBy(r => r.Range.Start.Character)) {
            results.Add(new DefinitionResult(reference.Uri, reference.Range));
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
            target = inheritanceIndex!.FindDef(element.InnerText, new HashSet<string>(StringComparer.Ordinal) { defTagName });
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
        var results = new List<DefinitionResult>();
        if (includeDeclaration) {
            results.Add(new DefinitionResult(target.Uri, target.DefNameRange));
        }

        foreach (var reference in inheritanceIndex!.FindDefReferences(target.DefName, compatibleExpectedTags)
                     .OrderBy(r => r.Uri, StringComparer.OrdinalIgnoreCase)
                     .ThenBy(r => r.Range.Start.Line)
                     .ThenBy(r => r.Range.Start.Character)) {
            results.Add(new DefinitionResult(reference.Uri, reference.Range));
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
                    var hoverLines = new List<string> {
                        $"**{targetDef.DefName}** (`{targetDef.DefTagName}` · {targetDef.SourceLabel})"
                    };
                    if (targetDef.Label is not null) {
                        hoverLines.Add($"Label: `{targetDef.Label}`");
                    }
                    var lineNum = targetDef.DefNameRange.Start.Line + 1;
                    hoverLines.Add($"Defined in `{Path.GetFileName(targetDef.FilePath)}:{lineNum}`");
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
        var lines = new List<string>();
        if (field is not null) {
            var header = $"{type.Name} {field.Name}";
            if (field.DeclaringType is not null) {
                header = $"{field.DeclaringType}.{field.Name} : {type.Name}";
            }
            lines.Add($"```csharp\n{header}\n```");
            if (isAlias) {
                lines.Add($"Alias for `{field.Name}` (`[LoadAlias]`)");
            }
            if (field.DefaultValue is not null) {
                lines.Add($"Default: `{field.DefaultValue}`");
            }

            var inherited = ResolveInheritedForElement(element);
            if (inherited is not null) {
                lines.Add($"Inherited from `{inherited.SourceName}` ({inherited.SourceLabel}): `{inherited.Value}`");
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
            var attrInValue = element.Attributes.FirstOrDefault(a =>
                a.ValueSpan is { } vs && vs.ContainsInclusive(offset));

            if (attrInValue is not null) {
                return GetAttributeValueCompletions(element, attrInValue);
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
                return [
                    new CompletionCandidate("true", CompletionKind.Keyword, "bool", "Boolean true"),
                    new CompletionCandidate("false", CompletionKind.Keyword, "bool", "Boolean false")
                ];
            }

            if (type.Kind == SchemaTypeKind.Enum && type.EnumValues is not null && !hasLeadingLt) {
                return type.EnumValues
                    .Select(v => new CompletionCandidate(v, CompletionKind.EnumMember, type.Name, null))
                    .ToArray();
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
        var lines = new List<string> {
            $"**{directParent.Name}** (`{(directParent.IsAbstract ? "Abstract " : "")}{directParent.DefTagName}` · {directParent.SourceLabel})"
        };

        var chainNames = new List<string> { GetAttribute(defElement, "Name")?.Value ?? defElement.Name };
        chainNames.AddRange(chain.Ancestors.Select(a => a.Name));
        if (!chain.IsComplete && chain.Ancestors[^1].ParentName is { } unresolvedTail) {
            chainNames.Add($"{unresolvedTail} *(unresolved)*");
        }
        lines.Add($"Chain: `{string.Join("` → `", chainNames)}`");

        var locationLine = directParent.NameRange.Start.Line + 1;
        lines.Add($"Defined in `{Path.GetFileName(directParent.FilePath)}:{locationLine}`");

        return new HoverResult(string.Join("\n\n", lines), span);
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
            return [
                new CompletionCandidate("True", CompletionKind.Keyword, "bool", null),
                new CompletionCandidate("False", CompletionKind.Keyword, "bool", null)
            ];
        }

        return [];
    }

    private IReadOnlyList<CompletionCandidate> GetAttributeNameCompletions(XmlElement element, int offset) {
        // Don't offer attribute completions on the <Defs> root itself
        if (element.Parent is null) return [];

        // Allow re-completing the partial attribute currently being typed under cursor, skip others already present
        var existing = element.Attributes
            .Where(a => !a.NameSpan.ContainsInclusive(offset))
            .Select(a => a.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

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

        var results = new List<CompletionCandidate>();
        for (var i = 0; i < candidates.Length; i++) {
            var (name, detail, doc, snippet, triggerSuggest) = candidates[i];
            if (existing.Contains(name)) continue;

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
        var compatibleTags = GetAssignableDefTags(defRefType);
        return inheritanceIndex!.GetDefsByCompatibleTags(compatibleTags)
            .OrderBy(d => d.IsFromMod ? 0 : 1)
            .ThenBy(d => d.DefName, StringComparer.Ordinal)
            .Select(d => {
                var detail = $"{d.DefTagName} ({d.SourceLabel})";
                var doc = d.Label is not null
                    ? $"{d.Label} · `{Path.GetFileName(d.FilePath)}`"
                    : $"Defined in `{Path.GetFileName(d.FilePath)}`";
                var sortPrefix = d.IsFromMod ? "0_" : "1_";

                return new CompletionCandidate(
                    d.DefName,
                    CompletionKind.Reference,
                    detail,
                    doc,
                    InsertText: d.DefName,
                    IsSnippet: false,
                    SortText: sortPrefix + d.DefName);
            })
            .ToArray();
    }

    private HashSet<string> GetAssignableDefTags(SchemaType defRefType) {
        var tags = new HashSet<string>(StringComparer.Ordinal) { defRefType.Name };
        if (!string.IsNullOrWhiteSpace(defRefType.FullName)) {
            foreach (var sub in schema.FindSubclasses(defRefType.FullName)) {
                tags.Add(sub.XmlName);
            }
        }
        return tags;
    }

    private IReadOnlyList<CompletionCandidate> GetClassAttributeCompletions(XmlElement element) {
        var declared = ResolveElementSchema(element, applyTargetClassOverride: false);
        var baseFullName = declared?.Type.FullName;
        if (string.IsNullOrWhiteSpace(baseFullName)) {
            return [];
        }

        return schema.FindSubclasses(baseFullName)
            .Where(sub => !string.Equals(sub.XmlName, element.Name, StringComparison.Ordinal))
            .Select(sub => {
                var basePart = sub.BaseTypeName is not null ? $": {sub.BaseTypeName}" : "";
                var asmPart = sub.AssemblyName is not null ? $" ({sub.AssemblyName})" : "";
                var detail = $"{basePart}{asmPart}".Trim();
                var sortPrefix = sub.IsFromMod ? "0_" : "1_";

                return new CompletionCandidate(
                    sub.XmlName,
                    CompletionKind.Class,
                    detail,
                    null,
                    InsertText: sub.XmlName,
                    IsSnippet: false,
                    SortText: sortPrefix + sub.XmlName);
            })
            .ToArray();
    }

    private IReadOnlyList<CompletionCandidate> GetParentNameCompletions(XmlElement defElement) {
        var selfName = GetAttribute(defElement, "Name")?.Value;
        var compatibleTags = GetCompatibleDefTagNames(defElement.Name);

        return inheritanceIndex!.GetAllNamedDefs()
            .Where(entry =>
                !string.Equals(entry.Name, selfName, StringComparison.Ordinal) &&
                compatibleTags.Contains(entry.DefTagName))
            .OrderBy(entry => entry.IsFromMod ? 0 : 1)
            .ThenBy(entry => entry.Name, StringComparer.Ordinal)
            .Select(entry => {
                var abstractPrefix = entry.IsAbstract ? "Abstract " : "";
                var detail = $"{abstractPrefix}{entry.DefTagName} ({entry.SourceLabel})";
                var doc = entry.ParentName is not null
                    ? $"Inherits from `{entry.ParentName}` · `{Path.GetFileName(entry.FilePath)}`"
                    : $"Defined in `{Path.GetFileName(entry.FilePath)}`";
                var sortPrefix = entry.IsFromMod ? "0_" : "1_";

                return new CompletionCandidate(
                    entry.Name,
                    CompletionKind.Class,
                    detail,
                    doc,
                    InsertText: entry.Name,
                    IsSnippet: false,
                    SortText: sortPrefix + entry.Name);
            })
            .ToArray();
    }

    private HashSet<string> GetCompatibleDefTagNames(string defTagName) {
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
        return compatible;
    }

    private IReadOnlyList<CompletionCandidate> GetChildTagCompletions(
        XmlElement parent,
        bool hasLeadingOpenBracket) {
        var resolved = ResolveElementSchema(parent);
        if (resolved is null) return [];

        var (parentType, _, _) = resolved.Value;
        var results = new List<CompletionCandidate>();
        var prefix = hasLeadingOpenBracket ? "" : "<";

        if (parentType.Kind == SchemaTypeKind.List && parentType.ItemType is not null) {
            var itemTag = parentType.ItemElementName;
            var snippet = parentType.ItemType.Kind is SchemaTypeKind.Object or SchemaTypeKind.List
                ? $"{prefix}{itemTag}>\n\t$0\n</{itemTag}>"
                : $"{prefix}{itemTag}>$0</{itemTag}>";

            results.Add(new CompletionCandidate(
                itemTag,
                CompletionKind.Field,
                parentType.ItemType.Name,
                $"List item of type `{parentType.ItemType.Name}`.",
                InsertText: snippet,
                IsSnippet: true,
                TriggerSuggest: parentType.ItemType.Kind is SchemaTypeKind.Bool or SchemaTypeKind.Enum or SchemaTypeKind.DefRef));
            return results;
        }

        if (parentType.Kind != SchemaTypeKind.Object) return results;

        var existingNames = parent.Children
            .Where(c => c.IsOpenTagComplete && !string.IsNullOrEmpty(c.Name))
            .Select(c => c.Name)
            .ToHashSet(StringComparer.Ordinal);

        var isRootDefs = parent.Parent is null && parent.Name == schema.RootElementName;

        XmlElement? enclosingDef = null;
        List<XmlElement>? parentPathFromDef = null;
        if (!isRootDefs && inheritanceIndex is not null &&
            TryGetDefAndObjectPath(parent, out var defElem, out var pathFromDef, out var insideList) &&
            !insideList &&
            GetAttribute(defElem, "ParentName") is not null) {
            enclosingDef = defElem;
            parentPathFromDef = pathFromDef;
        }

        foreach (var field in parentType.Fields.Values.OrderBy(f => f.Name, StringComparer.Ordinal)) {
            if (!parentType.AllowRepeatableChildren && existingNames.Contains(field.Name)) {
                continue;
            }

            InheritedFieldValue? inherited = null;
            if (enclosingDef is not null &&
                parentPathFromDef is not null &&
                field.Type.Kind is SchemaTypeKind.String or SchemaTypeKind.Int or SchemaTypeKind.Float or SchemaTypeKind.Bool or SchemaTypeKind.Enum or SchemaTypeKind.DefRef) {
                inherited = inheritanceIndex!.ResolveInheritedScalarByFieldPath(enclosingDef, parentPathFromDef, field.Name);
            }

            var detail = BuildCompletionDetail(field, isRootDefs, inherited);
            var snippet = field.Type.Kind is SchemaTypeKind.Object or SchemaTypeKind.List
                ? $"{prefix}{field.Name}>\n\t$0\n</{field.Name}>"
                : $"{prefix}{field.Name}>$0</{field.Name}>";

            var sortPrefix = field.IsFromMod ? "0_" : "1_";

            results.Add(new CompletionCandidate(
                field.Name,
                isRootDefs ? CompletionKind.Class : CompletionKind.Field,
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
        var chain = new Stack<XmlElement>();
        for (var cur = target; cur is not null; cur = cur.Parent) {
            chain.Push(cur);
        }

        if (chain.Count == 0) return null;
        var root = chain.Pop();
        if (root.Name != schema.RootElementName) return null;

        var currentType = schema.RootType;
        SchemaField? currentField = null;
        var currentIsAlias = false;

        while (chain.Count > 0) {
            var next = chain.Pop();
            var applyClass = applyTargetClassOverride || next != target;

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
        var classAttr = GetAttribute(element, "Class");
        if (classAttr is null || string.IsNullOrWhiteSpace(classAttr.Value)) {
            return declaredType;
        }

        return schema.ResolveType(classAttr.Value) ?? SchemaType.Opaque(classAttr.Value);
    }

    private void ValidateElement(
        XmlElement element,
        SchemaType declaredType,
        SchemaField? field,
        List<AnalysisDiagnostic> diagnostics) {
        if (!element.IsOpenTagComplete) return;

        var effectiveType = declaredType;
        var classAttr = GetAttribute(element, "Class");
        if (classAttr is not null && !string.IsNullOrWhiteSpace(classAttr.Value)) {
            var resolved = schema.ResolveType(classAttr.Value);
            if (resolved is null) {
                diagnostics.Add(new AnalysisDiagnostic(
                    "PAP016",
                    DiagnosticSeverity.Warning,
                    classAttr.ValueSpan ?? classAttr.FullSpan,
                    $"Could not resolve Class='{classAttr.Value}' in loaded assemblies."));
                return;
            }
            effectiveType = resolved;
        }

        switch (effectiveType.Kind) {
            case SchemaTypeKind.Object:
                ValidateObjectElement(element, effectiveType, diagnostics);
                break;
            case SchemaTypeKind.List:
                ValidateListElement(element, effectiveType, diagnostics);
                break;
            case SchemaTypeKind.Opaque:
                break;
            default:
                ValidateScalarElement(element, effectiveType, field, diagnostics);
                break;
        }
    }

    private void ValidateObjectElement(
        XmlElement element,
        SchemaType type,
        List<AnalysisDiagnostic> diagnostics) {
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (var child in element.Children) {
            if (!child.IsOpenTagComplete || string.IsNullOrEmpty(child.Name)) continue;

            if (!type.TryResolveField(child.Name, out var childField, out _)) {
                diagnostics.Add(new AnalysisDiagnostic(
                    "PAP011",
                    DiagnosticSeverity.Error,
                    child.NameSpan,
                    $"Unknown element '<{child.Name}>' in '{type.Name}'."));
                continue;
            }

            if (!type.AllowRepeatableChildren && !seen.Add(childField.Name)) {
                diagnostics.Add(new AnalysisDiagnostic(
                    "PAP012",
                    DiagnosticSeverity.Warning,
                    child.NameSpan,
                    $"Duplicate field '<{child.Name}>' in '{type.Name}'."));
            }

            ValidateElement(child, childField.Type, childField, diagnostics);
        }
    }

    private void ValidateListElement(
        XmlElement element,
        SchemaType type,
        List<AnalysisDiagnostic> diagnostics) {
        if (type.ItemType is null) return;

        // If item type has custom XML loading (e.g. StatModifier, ThingDefCountClass),
        // RimWorld allows `<DefName>value</DefName>` directly as child tags instead of `<li>`.
        if (type.ItemType.Kind == SchemaTypeKind.Opaque) {
            return;
        }

        foreach (var child in element.Children) {
            if (!child.IsOpenTagComplete || string.IsNullOrEmpty(child.Name)) continue;

            if (child.Name != type.ItemElementName) {
                diagnostics.Add(new AnalysisDiagnostic(
                    "PAP013",
                    DiagnosticSeverity.Error,
                    child.NameSpan,
                    $"Expected '<{type.ItemElementName}>' inside list '{element.Name}', found '<{child.Name}>'."));
                continue;
            }

            ValidateElement(child, type.ItemType, field: null, diagnostics);
        }
    }

    private void ValidateScalarElement(
        XmlElement element,
        SchemaType type,
        SchemaField? field,
        List<AnalysisDiagnostic> diagnostics) {
        // [Flags] enums in RimWorld can be specified as `<li>FlagA</li>` child lists
        if (type.Kind == SchemaTypeKind.Enum && type.IsFlagsEnum && element.Children.Count > 0) {
            foreach (var child in element.Children.Where(c => c.IsOpenTagComplete)) {
                if (child.Name != "li") {
                    diagnostics.Add(new AnalysisDiagnostic(
                        "PAP013",
                        DiagnosticSeverity.Error,
                        child.NameSpan,
                        $"Expected '<li>' inside flags enum '{element.Name}', found '<{child.Name}>'."));
                    continue;
                }
                var itemVal = child.InnerText ?? "";
                if (!IsValidEnumToken(type, itemVal)) {
                    diagnostics.Add(new AnalysisDiagnostic(
                        "PAP015",
                        DiagnosticSeverity.Error,
                        child.InnerTextSpan ?? child.NameSpan,
                        $"Invalid {type.Name} value '{itemVal}'."));
                }
            }
            return;
        }

        if (element.Children.Count > 0) {
            foreach (var child in element.Children.Where(c => c.IsOpenTagComplete)) {
                diagnostics.Add(new AnalysisDiagnostic(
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

        if (!IsValidScalarValue(type, value)) {
            diagnostics.Add(new AnalysisDiagnostic(
                "PAP015",
                DiagnosticSeverity.Error,
                valueSpan,
                $"Invalid {type.Name} value '{value}' for '<{element.Name}>'."));
            return;
        }

        if (_options.RedundantDefaultSeverity is not { } redundantSeverity) {
            return;
        }

        CheckRedundantScalarValue(element, type, field, value, redundantSeverity, diagnostics);
    }

    private void CheckRedundantScalarValue(
        XmlElement element,
        SchemaType type,
        SchemaField? field,
        string value,
        DiagnosticSeverity severity,
        List<AnalysisDiagnostic> diagnostics) {
        if (!TryGetDefAndObjectPath(element, out var defElement, out var objectPath, out var insideList)) {
            return;
        }

        var hasParentName = !insideList && GetAttribute(defElement, "ParentName") is not null;
        if (!hasParentName) {
            if (field?.DefaultValue is not null && ValuesEqual(type.Kind, value, field.DefaultValue)) {
                diagnostics.Add(new AnalysisDiagnostic(
                    "PAP020",
                    severity,
                    element.FullSpan,
                    $"Redundant field '<{element.Name}>': value '{value}' matches the default value '{field.DefaultValue}'.",
                    Tags: [DiagnosticTag.Unnecessary],
                    TargetElementName: element.Name));
            }
            return;
        }

        if (inheritanceIndex is null) {
            return;
        }

        var inherited = inheritanceIndex.ResolveInheritedScalarValue(defElement, objectPath, out var chainResolved);
        if (inherited is not null) {
            if (ValuesEqual(type.Kind, value, inherited.Value)) {
                diagnostics.Add(new AnalysisDiagnostic(
                    "PAP021",
                    severity,
                    element.FullSpan,
                    $"Redundant field '<{element.Name}>': value '{value}' is already inherited from '{inherited.SourceName}'.",
                    Tags: [DiagnosticTag.Unnecessary],
                    TargetElementName: element.Name));
            }
            return;
        }

        if (chainResolved && field?.DefaultValue is not null && ValuesEqual(type.Kind, value, field.DefaultValue)) {
            diagnostics.Add(new AnalysisDiagnostic(
                "PAP020",
                severity,
                element.FullSpan,
                $"Redundant field '<{element.Name}>': value '{value}' matches the default value '{field.DefaultValue}'.",
                Tags: [DiagnosticTag.Unnecessary],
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

        var chain = new List<XmlElement>();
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

    private static List<TextSpan> MergeDeletionSpans(IEnumerable<TextSpan> spans) {
        var sorted = spans.OrderBy(s => s.Start).ThenBy(s => s.End).ToList();
        var merged = new List<TextSpan>(sorted.Count);
        foreach (var span in sorted) {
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
        var attr = GetAttribute(element, "IsNull");
        return attr is not null && attr.Value.Equals("true", StringComparison.OrdinalIgnoreCase);
    }

    private static XmlAttribute? GetAttribute(XmlElement element, string name) =>
        element.Attributes.FirstOrDefault(a => string.Equals(a.Name, name, StringComparison.OrdinalIgnoreCase));

    private static bool IsValidScalarValue(SchemaType type, string value) => type.Kind switch {
        SchemaTypeKind.String => true,
        SchemaTypeKind.DefRef => true,
        SchemaTypeKind.Int => long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out _),
        SchemaTypeKind.Float => double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out _),
        SchemaTypeKind.Bool => bool.TryParse(value, out _),
        SchemaTypeKind.Enum => IsValidEnumValue(type, value),
        _ => true
    };

    private static bool IsValidEnumValue(SchemaType type, string value) {
        if (type.EnumValues is null || type.EnumValues.Count == 0) return true;
        if (string.IsNullOrWhiteSpace(value)) return false;

        if (type.IsFlagsEnum) {
            foreach (var part in value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)) {
                if (!IsValidEnumToken(type, part)) return false;
            }
            return true;
        }

        return IsValidEnumToken(type, value);
    }

    private static bool IsValidEnumToken(SchemaType type, string token) =>
        type.EnumValues is null ||
        type.EnumValues.Any(v => string.Equals(v, token, StringComparison.OrdinalIgnoreCase)) ||
        long.TryParse(token, NumberStyles.Integer, CultureInfo.InvariantCulture, out _);

    private static bool ValuesEqual(SchemaTypeKind kind, string actual, string expected) => kind switch {
        SchemaTypeKind.String or SchemaTypeKind.DefRef => string.Equals(actual, expected, StringComparison.Ordinal),
        SchemaTypeKind.Int =>
            long.TryParse(actual, NumberStyles.Integer, CultureInfo.InvariantCulture, out var a) &&
            long.TryParse(expected, NumberStyles.Integer, CultureInfo.InvariantCulture, out var b) &&
            a == b,
        SchemaTypeKind.Float =>
            double.TryParse(actual, NumberStyles.Float, CultureInfo.InvariantCulture, out var fa) &&
            double.TryParse(expected, NumberStyles.Float, CultureInfo.InvariantCulture, out var fb) &&
            Math.Abs(fa - fb) < 1e-6,
        SchemaTypeKind.Bool =>
            bool.TryParse(actual, out var ba) &&
            bool.TryParse(expected, out var bb) &&
            ba == bb,
        SchemaTypeKind.Enum => string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase),
        _ => false
    };
}
