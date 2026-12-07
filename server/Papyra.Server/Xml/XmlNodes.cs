using Papyra.Server.Text;

namespace Papyra.Server.Xml;

public sealed record XmlAttribute(
    string Name,
    TextSpan NameSpan,
    string Value,
    TextSpan? ValueSpan,
    TextSpan FullSpan);

public sealed class XmlElement {
    private List<XmlAttribute>? _attributes;
    private List<XmlElement>? _children;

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
    public bool HasOmittedChildren { get; set; }
    public XmlElement? Parent { get; init; }

    public bool HasAttributes => _attributes is { Count: > 0 };
    public bool HasChildren => _children is { Count: > 0 };
    public List<XmlAttribute> Attributes => _attributes ??= [];
    public List<XmlElement> Children => _children ??= [];

    public TextSpan? InnerTextSpan { get; set; }
    public string? InnerText { get; set; }
}

public sealed class XmlDocument {
    public required SourceText Source { get; init; }
    public List<XmlElement> Roots { get; } = [];

    public XmlElement? Root => Roots.Count > 0 ? Roots[0] : null;

    public XmlElement? FindElementAt(int offset) {
        for (var i = 0; i < Roots.Count; i++) {
            var match = FindElementRecursive(Roots[i], offset);
            if (match is not null) return match;
        }
        return null;
    }

    private static XmlElement? FindElementRecursive(XmlElement element, int offset) {
        if (!element.FullSpan.ContainsInclusive(offset)) {
            return null;
        }

        if (!element.HasChildren) {
            return element;
        }

        var children = element.Children;
        var count = children.Count;
        if (count <= 8) {
            for (var i = 0; i < count; i++) {
                var child = children[i];
                if (child.FullSpan.ContainsInclusive(offset)) {
                    return FindElementRecursive(child, offset);
                }
            }
            return element;
        }

        // Binary search for the rightmost child with OpenTagSpan.Start <= offset
        int lo = 0, hi = count - 1, candidate = -1;
        while (lo <= hi) {
            var mid = lo + ((hi - lo) >> 1);
            if (children[mid].OpenTagSpan.Start <= offset) {
                candidate = mid;
                lo = mid + 1;
            } else {
                hi = mid - 1;
            }
        }

        if (candidate >= 0) {
            if (candidate > 0 && children[candidate - 1].FullSpan.ContainsInclusive(offset)) {
                return FindElementRecursive(children[candidate - 1], offset);
            }
            if (children[candidate].FullSpan.ContainsInclusive(offset)) {
                return FindElementRecursive(children[candidate], offset);
            }
        }

        return element;
    }
}
