using Papyra.Core.Text;

namespace Papyra.Core.Xml;

public sealed record XmlSyntaxError(TextSpan Span, string Message);

public sealed record XmlAttribute(
    string Name,
    TextSpan NameSpan,
    string Value,
    TextSpan ValueSpan,
    TextSpan FullSpan);

public sealed class XmlElement {
    public required string Name { get; init; }
    public required TextSpan NameSpan { get; init; }
    public required TextSpan OpenTagSpan { get; set; }
    public TextSpan? CloseTagSpan { get; set; }
    public TextSpan? CloseNameSpan { get; set; }
    public TextSpan FullSpan => new(OpenTagSpan.Start, CloseTagSpan?.End ?? ContentEndOffset);
    public int ContentStartOffset { get; set; }
    public int ContentEndOffset { get; set; }
    public bool IsSelfClosing { get; set; }
    public bool IsOpenTagComplete { get; set; }
    public bool IsClosed { get; set; }
    public XmlElement? Parent { get; init; }
    public List<XmlAttribute> Attributes { get; } = [];
    public List<XmlElement> Children { get; } = [];
    public TextSpan? InnerTextSpan { get; set; }
    public string? InnerText { get; set; }
}

public sealed class XmlDocument {
    public required SourceText Source { get; init; }
    public List<XmlElement> Roots { get; } = [];
    public List<XmlSyntaxError> Errors { get; } = [];

    public XmlElement? Root => Roots.FirstOrDefault();

    public XmlElement? FindElementAt(int offset) {
        foreach (var root in Roots) {
            var match = FindElementRecursive(root, offset);
            if (match is not null) return match;
        }

        return null;
    }

    private static XmlElement? FindElementRecursive(XmlElement element, int offset) {
        if (!element.FullSpan.ContainsInclusive(offset)) {
            return null;
        }

        foreach (var child in element.Children) {
            var match = FindElementRecursive(child, offset);
            if (match is not null) return match;
        }

        return element;
    }
}