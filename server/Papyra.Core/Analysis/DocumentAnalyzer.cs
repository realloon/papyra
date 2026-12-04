using System.Globalization;
using Papyra.Core.Schema;
using Papyra.Core.Text;
using Papyra.Core.Xml;

namespace Papyra.Core.Analysis;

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
    EnumMember = 20,
    Keyword = 14
}

public sealed record CompletionCandidate(
    string Label,
    CompletionKind Kind,
    string? Detail,
    string? Documentation,
    string? InsertText = null,
    bool IsSnippet = false,
    string? SortText = null);

public sealed record HoverResult(string Markdown, TextSpan Span);

public sealed record AnalyzerOptions {
    public DiagnosticSeverity? RedundantDefaultSeverity { get; init; } = DiagnosticSeverity.Hint;
}

public sealed class DocumentAnalyzer(SchemaRegistry schema, AnalyzerOptions? options = null) {
    private AnalyzerOptions _options = options ?? new AnalyzerOptions();

    public AnalyzerOptions Options {
        get => _options;
        set => _options = value;
    }

    public IReadOnlyList<AnalysisDiagnostic> Diagnose(XmlDocument document) {
        var diagnostics = new List<AnalysisDiagnostic>();

        var root = document.Root;
        if (root is not null &&
            !string.IsNullOrEmpty(root.Name) &&
            root.Name != schema.RootElementName) {
            if (schema.IgnoreUnrecognizedRoots) {
                return diagnostics;
            }
        }

        foreach (var error in document.Errors) {
            diagnostics.Add(new AnalysisDiagnostic(
                "PAP001",
                DiagnosticSeverity.Error,
                error.Span,
                error.Message));
        }

        if (document.Roots.Count > 1) {
            for (var i = 1; i < document.Roots.Count; i++) {
                diagnostics.Add(new AnalysisDiagnostic(
                    "PAP002",
                    DiagnosticSeverity.Error,
                    document.Roots[i].NameSpan,
                    "XML document can only have a single root element."));
            }
        }

        if (root is null || string.IsNullOrEmpty(root.Name)) {
            return diagnostics;
        }

        if (root.Name != schema.RootElementName) {
            diagnostics.Add(new AnalysisDiagnostic(
                "PAP010",
                DiagnosticSeverity.Error,
                root.NameSpan,
                $"Unknown root element '<{root.Name}>'. Expected '<{schema.RootElementName}>'."));
            return diagnostics;
        }

        ValidateElement(root, schema.RootType, field: null, diagnostics);
        return diagnostics;
    }

    public IReadOnlyList<CodeActionCandidate> GetCodeActions(XmlDocument document, TextSpan requestedSpan) {
        var diagnostics = Diagnose(document);
        var redundantAll = diagnostics.Where(d => d.Code == "PAP020").ToArray();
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
                : "Remove redundant default field";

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
                $"Remove all redundant default fields ({redundantAll.Length})",
                Kind: "quickfix",
                IsPreferred: false,
                Edits: mergedSpans.Select(s => new TextEdit(s, "")).ToArray(),
                Diagnostics: redundantAll));
        }

        return actions;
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

    public HoverResult? Hover(XmlDocument document, TextPosition position) {
        var offset = document.Source.GetOffset(position);
        var element = document.FindElementAt(offset);
        if (element is null) return null;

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

            if (type.Kind is SchemaTypeKind.Object or SchemaTypeKind.List) {
                return GetChildTagCompletions(element, hasLeadingOpenBracket: hasLeadingLt);
            }
        }

        return [];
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
                IsSnippet: true));
            return results;
        }

        if (parentType.Kind != SchemaTypeKind.Object) return results;

        var existingNames = parent.Children
            .Where(c => c.IsOpenTagComplete && !string.IsNullOrEmpty(c.Name))
            .Select(c => c.Name)
            .ToHashSet(StringComparer.Ordinal);

        var isRootDefs = parent.Parent is null && parent.Name == schema.RootElementName;

        foreach (var field in parentType.Fields.Values.OrderBy(f => f.Name, StringComparer.Ordinal)) {
            if (!parentType.AllowRepeatableChildren && existingNames.Contains(field.Name)) {
                continue;
            }

            var detail = BuildCompletionDetail(field, isRootDefs);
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
                SortText: sortPrefix + field.Name));
        }

        return results;
    }

    private static string BuildCompletionDetail(SchemaField field, bool isRootDefs) {
        if (isRootDefs) {
            var basePart = field.Type.BaseTypeName is not null ? $": {field.Type.BaseTypeName}" : "";
            var asmPart = field.Type.AssemblyName is not null ? $" ({field.Type.AssemblyName})" : "";
            return $"{basePart}{asmPart}".Trim();
        }

        return field.DefaultValue is not null
            ? $"{field.Type.Name} = {field.DefaultValue}"
            : field.Type.Name;
    }

    private (SchemaType Type, SchemaField? Field, bool IsAlias)? ResolveElementSchema(XmlElement target) {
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
            if (currentType.Kind == SchemaTypeKind.Object) {
                if (!currentType.TryResolveField(next.Name, out var field, out _, out var isAlias)) {
                    return null;
                }

                currentField = field;
                currentIsAlias = isAlias;
                currentType = ApplyClassOverride(next, field.Type);
            } else if (currentType.Kind == SchemaTypeKind.List &&
                       currentType.ItemType is not null &&
                       next.Name == currentType.ItemElementName) {
                currentField = null;
                currentIsAlias = false;
                currentType = ApplyClassOverride(next, currentType.ItemType);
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
                    classAttr.ValueSpan,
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

            if (!type.TryResolveField(child.Name, out var childField, out var isCaseMismatch, out _)) {
                if (IsIgnoredMissingField(child, type)) {
                    continue;
                }

                diagnostics.Add(new AnalysisDiagnostic(
                    "PAP011",
                    DiagnosticSeverity.Error,
                    child.NameSpan,
                    $"Unknown element '<{child.Name}>' in '{type.Name}'."));
                continue;
            }

            if (isCaseMismatch) {
                diagnostics.Add(new AnalysisDiagnostic(
                    "PAP017",
                    DiagnosticSeverity.Error,
                    child.NameSpan,
                    $"Tag '<{child.Name}>' has incorrect casing; expected '<{childField.Name}>' in '{type.Name}'."));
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

        // Skip redundant-default diagnostics when the parent Def inherits from ParentName
        // (until inheritance resolution is added, the parent might have overridden the default!)
        if (_options.RedundantDefaultSeverity is { } redundantSeverity &&
            field?.DefaultValue is not null &&
            !HasAncestorWithParentName(element) &&
            ValuesEqual(type.Kind, value, field.DefaultValue)) {
            diagnostics.Add(new AnalysisDiagnostic(
                "PAP020",
                redundantSeverity,
                element.FullSpan,
                $"Redundant field '<{element.Name}>': value '{value}' matches the default value '{field.DefaultValue}'.",
                Tags: [DiagnosticTag.Unnecessary],
                TargetElementName: element.Name));
        }
    }

    private static bool IsIgnoredMissingField(XmlElement element, SchemaType parentType) {
        if (parentType.IgnoredElements.Contains(element.Name)) {
            return true;
        }

        var attr = GetAttribute(element, "IgnoreIfNoMatchingField");
        return attr is not null && attr.Value.Equals("true", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsNullMarker(XmlElement element) {
        var attr = GetAttribute(element, "IsNull");
        return attr is not null && attr.Value.Equals("true", StringComparison.OrdinalIgnoreCase);
    }

    private static bool HasAncestorWithParentName(XmlElement element) {
        for (var cur = element.Parent; cur is not null; cur = cur.Parent) {
            if (GetAttribute(cur, "ParentName") is not null) {
                return true;
            }
        }

        return false;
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
            foreach (var part in value.Split(',',
                         StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)) {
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
        SchemaTypeKind.String => string.Equals(actual, expected, StringComparison.Ordinal),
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