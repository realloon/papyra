using System.Runtime.CompilerServices;
using Papyra.Server.Text;

namespace Papyra.Server.Xml;

public static class XmlParser {
    public static XmlDocument Parse(string text) {
        var doc = new XmlDocument { Source = new SourceText(text) };
        var scanner = new Scanner(text, new Dictionary<string, string>(64, StringComparer.Ordinal));
        scanner.ParseDocument(doc);
        return doc;
    }

    /// <summary>
    /// Fast streaming scan for immutable vanilla/DLC &lt;Defs&gt; files.
    /// Avoids allocating SourceText and skips XmlElement trees for unnamed Defs and &lt;li&gt; subtrees.
    /// </summary>
    public static void ScanDefs(
        string text,
        Dictionary<string, string> intern,
        Action<string, string?, string, bool, TextRange, XmlElement> onNamedDef,
        Action<string, string, string?, TextRange> onDef) {
        var span = text.AsSpan();
        if (span.IndexOf("<Defs", StringComparison.Ordinal) < 0) return;
        if (span.IndexOf("<defName", StringComparison.Ordinal) < 0 &&
            span.IndexOf("Name", StringComparison.OrdinalIgnoreCase) < 0) {
            return;
        }

        var scanner = new Scanner(text, intern);
        scanner.ScanDefs(onNamedDef, onDef);
    }

    private enum TagClose {
        Incomplete,
        Open,
        SelfClosing
    }

    private ref struct Scanner(string text, Dictionary<string, string> intern) {
        private readonly string _text = text;
        private readonly ReadOnlySpan<char> _span = text.AsSpan();
        private readonly Dictionary<string, string> _intern = intern;
        private int _pos;
        private int _trackedPos;
        private int _line;
        private int _lineStart;

        public void ParseDocument(XmlDocument doc) {
            var openStack = new List<XmlElement>(16);

            while (_pos < _span.Length) {
                var rel = _span[_pos..].IndexOf('<');
                if (rel < 0) {
                    if (openStack.Count > 0)
                        RecordInnerText(openStack[^1], _pos, _span.Length, captureRange: false, out _);
                    _pos = _span.Length;
                    break;
                }

                if (rel > 0) {
                    if (openStack.Count > 0)
                        RecordInnerText(openStack[^1], _pos, _pos + rel, captureRange: false, out _);
                    _pos += rel;
                }

                if (TrySkipNonElementTag(openStack.Count > 0 ? openStack[^1] : null)) continue;

                if (_pos + 1 < _span.Length && _span[_pos + 1] == '/') {
                    ParseCloseTag(openStack);
                } else {
                    ParseOpenTag(doc, openStack);
                }
            }

            foreach (var open in openStack) open.ContentEndOffset = _span.Length;
        }

        private void ParseOpenTag(XmlDocument doc, List<XmlElement> openStack) {
            var tagStart = _pos++; // skip '<'
            var nameStart = _pos;
            var name = InternSpan(ReadName());
            var nameEnd = _pos;

            var parent = openStack.Count > 0 ? openStack[^1] : null;
            var element = new XmlElement {
                Name = name,
                NameSpan = new TextSpan(nameStart, nameEnd),
                OpenTagSpan = new TextSpan(tagStart, nameEnd),
                Parent = parent
            };

            if (parent is not null) parent.Children.Add(element);
            else doc.Roots.Add(element);

            TagClose close;
            while (TryReadNextAttr(out var attrStart, out var attrNameEnd, out var hasVal, out var valStart,
                       out var valEnd, out close)) {
                var attrValue = hasVal && valEnd > valStart ? _text[valStart..valEnd] : "";
                TextSpan? valueSpan = hasVal ? new TextSpan(valStart, valEnd) : null;
                element.Attributes.Add(new XmlAttribute(
                    InternSpan(_span[attrStart..attrNameEnd]),
                    new TextSpan(attrStart, attrNameEnd),
                    attrValue,
                    valueSpan,
                    new TextSpan(attrStart, _pos)));
            }

            if (close != TagClose.Incomplete) {
                var selfClosing = close == TagClose.SelfClosing;
                element.OpenTagSpan = new TextSpan(tagStart, _pos);
                element.ContentStartOffset = _pos;
                element.ContentEndOffset = _pos;
                element.IsOpenTagComplete = true;
                element.IsSelfClosing = selfClosing;
                element.IsClosed = selfClosing;
                if (!selfClosing && name.Length > 0) openStack.Add(element);
                return;
            }

            // Incomplete open tag while typing (e.g. `<ThingDef ` or `<st`)
            var incompleteEnd = element.HasAttributes ? element.Attributes[^1].FullSpan.End : nameEnd;
            while (incompleteEnd < _span.Length && _span[incompleteEnd] is ' ' or '\t') incompleteEnd++;
            element.OpenTagSpan = new TextSpan(tagStart, incompleteEnd);
            element.ContentStartOffset = incompleteEnd;
            element.ContentEndOffset = incompleteEnd;
        }

        private void ParseCloseTag(List<XmlElement> openStack) {
            var tagStart = _pos;
            _pos += 2; // skip "</"
            SkipWhitespace();
            var nameStart = _pos;
            var nameSpan = ReadName();
            var nameEnd = _pos;
            SkipWhitespace();
            if (_pos < _span.Length && _span[_pos] == '>') _pos++;

            var matchIdx = FindMatchingOpenIndex(openStack, nameSpan);
            if (matchIdx < 0) return;

            for (var i = openStack.Count - 1; i > matchIdx; i--) openStack[i].ContentEndOffset = tagStart;

            var matched = openStack[matchIdx];
            matched.ContentEndOffset = tagStart;
            matched.CloseTagSpan = new TextSpan(tagStart, _pos);
            matched.CloseNameSpan = new TextSpan(nameStart, nameEnd);
            matched.IsClosed = true;
            openStack.RemoveRange(matchIdx, openStack.Count - matchIdx);
        }

        // --- Fast Vanilla <Defs> Streaming Scanner ---

        public void ScanDefs(
            Action<string, string?, string, bool, TextRange, XmlElement> onNamedDef,
            Action<string, string, string?, TextRange> onDef) {
            while (AdvanceToNextLt()) {
                if (TrySkipNonElementTag(null)) continue;
                if (_pos + 1 < _span.Length && _span[_pos + 1] == '/') {
                    SkipUntilGt();
                    continue;
                }

                _pos++; // skip '<'
                var rootName = ReadName();
                if (rootName.SequenceEqual("Defs") && !SkipOpenTagRemainder()) {
                    ScanDefsChildren(onNamedDef, onDef);
                }

                return;
            }
        }

        private void ScanDefsChildren(
            Action<string, string?, string, bool, TextRange, XmlElement> onNamedDef,
            Action<string, string, string?, TextRange> onDef) {
            while (AdvanceToNextLt()) {
                if (TrySkipNonElementTag(null)) continue;
                if (_pos + 1 < _span.Length && _span[_pos + 1] == '/') {
                    _pos += 2;
                    SkipWhitespace();
                    var isDefsClose = ReadName().SequenceEqual("Defs");
                    SkipUntilGt();
                    if (isDefsClose) return;
                    continue;
                }

                ScanTopLevelDef(onNamedDef, onDef);
            }
        }

        private void ScanTopLevelDef(
            Action<string, string?, string, bool, TextRange, XmlElement> onNamedDef,
            Action<string, string, string?, TextRange> onDef) {
            _pos++; // skip '<'
            var tagSpan = ReadName();
            if (tagSpan.IsEmpty) {
                SkipUntilGt();
                return;
            }

            string? nameAttr = null, parentAttr = null;
            TextRange nameRange = default;
            bool isAbstract = false, inheritFalse = false, isNullTrue = false;

            TagClose close;
            while (TryReadNextAttr(out var attrStart, out var attrEnd, out var hasVal, out var vs, out var ve,
                       out close)) {
                if (!hasVal) continue;
                var attrName = _span[attrStart..attrEnd];
                var val = _span[vs..ve];

                if (attrName.Equals("Name", StringComparison.OrdinalIgnoreCase)) {
                    if (!val.IsWhiteSpace()) {
                        nameAttr = _text[vs..ve];
                        nameRange = GetRange(vs, ve);
                    }
                } else if (attrName.Equals("ParentName", StringComparison.OrdinalIgnoreCase)) {
                    if (!val.IsWhiteSpace()) parentAttr = _text[vs..ve];
                } else if (attrName.Equals("Abstract", StringComparison.OrdinalIgnoreCase)) {
                    isAbstract = val.Equals("true", StringComparison.OrdinalIgnoreCase);
                } else if (attrName.Equals("Inherit", StringComparison.OrdinalIgnoreCase)) {
                    inheritFalse = val.Equals("false", StringComparison.OrdinalIgnoreCase);
                } else if (attrName.Equals("IsNull", StringComparison.OrdinalIgnoreCase)) {
                    isNullTrue = val.Equals("true", StringComparison.OrdinalIgnoreCase);
                }
            }

            if (close == TagClose.Incomplete) return;
            var selfClosing = close == TagClose.SelfClosing;
            var defTagName = InternSpan(tagSpan);

            if (nameAttr is not null) {
                var defElem = CreateMinimalElement(defTagName, parent: null, selfClosing);
                defElem.Attributes.Add(new XmlAttribute("Name", default, nameAttr, default, default));
                if (parentAttr is not null)
                    defElem.Attributes.Add(new XmlAttribute("ParentName", default, parentAttr, default, default));
                if (inheritFalse)
                    defElem.Attributes.Add(new XmlAttribute("Inherit", default, "False", default, default));
                if (isNullTrue) defElem.Attributes.Add(new XmlAttribute("IsNull", default, "True", default, default));

                string? defName = null, label = null;
                TextRange defNameRange = default;
                if (!selfClosing)
                    ParseNamedDefChildren(defElem, tagSpan, !isAbstract, ref defName, ref defNameRange, ref label);

                onNamedDef(nameAttr, parentAttr, defTagName, isAbstract, nameRange, defElem);
                if (!isAbstract && !string.IsNullOrWhiteSpace(defName)) {
                    onDef(defName, defTagName, string.IsNullOrWhiteSpace(label) ? null : label, defNameRange);
                }

                return;
            }

            if (selfClosing) return;
            if (isAbstract) {
                SkipSubtree();
                return;
            }

            // Fast path (~94% of vanilla Defs): zero XmlElement allocations, read only <defName> and <label>
            string? concreteDefName = null, concreteLabel = null;
            TextRange concreteRange = default;
            ScanUnnamedConcreteDef(tagSpan, ref concreteDefName, ref concreteRange, ref concreteLabel);
            if (!string.IsNullOrWhiteSpace(concreteDefName)) {
                onDef(concreteDefName, defTagName, string.IsNullOrWhiteSpace(concreteLabel) ? null : concreteLabel,
                    concreteRange);
            }
        }

        private void ScanUnnamedConcreteDef(
            ReadOnlySpan<char> defTag, ref string? defName, ref TextRange defNameRange, ref string? label) {
            while (AdvanceToNextLt()) {
                if (TrySkipNonElementTag(null)) continue;
                if (_pos + 1 < _span.Length && _span[_pos + 1] == '/') {
                    _pos += 2;
                    SkipWhitespace();
                    var closeName = ReadName();
                    SkipUntilGt();
                    if (closeName.SequenceEqual(defTag) || closeName.SequenceEqual("Defs")) return;
                    continue;
                }

                _pos++; // skip '<'
                var childName = ReadName();
                if (SkipOpenTagRemainder() || childName.IsEmpty) continue;

                if (defName is null && childName.SequenceEqual("defName")) {
                    defName = ReadLeafText(captureRange: true, out defNameRange);
                } else if (label is null && childName.SequenceEqual("label")) {
                    label = ReadLeafText(captureRange: false, out _);
                } else {
                    SkipSubtree();
                }
            }
        }

        private void ParseNamedDefChildren(
            XmlElement defElem, ReadOnlySpan<char> defTag, bool captureDefInfo,
            ref string? defName, ref TextRange defNameRange, ref string? label) {
            var stack = new List<XmlElement>(8) { defElem };

            while (_pos < _span.Length) {
                var lt = _span[_pos..].IndexOf('<');
                if (lt < 0) {
                    _pos = _span.Length;
                    return;
                }

                if (lt > 0) {
                    var capture = captureDefInfo && stack.Count == 2 && defName is null && stack[^1].Name == "defName";
                    if (RecordInnerText(stack[^1], _pos, _pos + lt, capture, out var range) && capture)
                        defNameRange = range;
                    _pos += lt;
                }

                if (TrySkipNonElementTag(stack[^1])) continue;

                if (_pos + 1 < _span.Length && _span[_pos + 1] == '/') {
                    _pos += 2;
                    SkipWhitespace();
                    var closeName = ReadName();
                    SkipUntilGt();

                    if (stack.Count == 1 && closeName.SequenceEqual(defTag)) return;

                    var matchIdx = FindMatchingOpenIndex(stack, closeName);
                    if (matchIdx < 0) continue;

                    if (captureDefInfo && matchIdx == 1) {
                        if (defName is null && stack[1].Name == "defName") defName = stack[1].InnerText;
                        else if (label is null && stack[1].Name == "label") label = stack[1].InnerText;
                    }

                    stack.RemoveRange(matchIdx, stack.Count - matchIdx);
                    if (stack.Count == 0) return;
                    continue;
                }

                _pos++; // skip '<'
                var childNameSpan = ReadName();
                if (childNameSpan.SequenceEqual("li")) {
                    stack[^1].HasOmittedChildren = true;
                    if (!SkipOpenTagRemainder()) SkipSubtree();
                    continue;
                }

                var childName = InternSpan(childNameSpan);
                var childElem = CreateMinimalElement(childName, stack[^1], selfClosing: false);

                TagClose close;
                while (TryReadNextAttr(out var attrStart, out var attrEnd, out var hasVal, out var vs, out var ve,
                           out close)) {
                    if (!hasVal) continue;
                    var attrName = _span[attrStart..attrEnd];
                    if (attrName.Equals("Inherit", StringComparison.OrdinalIgnoreCase)) {
                        childElem.Attributes.Add(new XmlAttribute("Inherit", default, InternSpan(_span[vs..ve]),
                            default, default));
                    } else if (attrName.Equals("IsNull", StringComparison.OrdinalIgnoreCase)) {
                        childElem.Attributes.Add(new XmlAttribute("IsNull", default, InternSpan(_span[vs..ve]), default,
                            default));
                    }
                }

                childElem.IsSelfClosing = close == TagClose.SelfClosing;
                stack[^1].Children.Add(childElem);
                if (!childElem.IsSelfClosing && childName.Length > 0) stack.Add(childElem);
            }
        }

        private string? ReadLeafText(bool captureRange, out TextRange range) {
            range = default;
            string? result = null;
            var depth = 1;

            while (_pos < _span.Length) {
                var lt = _span[_pos..].IndexOf('<');
                if (lt < 0) {
                    _pos = _span.Length;
                    return result;
                }

                if (depth == 1 && lt > 0) {
                    var (ts, te) = TrimBounds(_pos, _pos + lt);
                    if (ts < te) {
                        var part = _text[ts..te];
                        if (result is null) {
                            result = part;
                            if (captureRange) range = GetRange(ts, te);
                        } else {
                            result = string.Concat(result, " ", part);
                        }
                    }
                }

                _pos += lt;

                if (TrySkipNonElementTag(null)) continue;
                if (_pos + 1 < _span.Length && _span[_pos + 1] == '/') {
                    SkipUntilGt();
                    if (--depth <= 0) return result;
                    continue;
                }

                _pos++;
                ReadName();
                if (!SkipOpenTagRemainder()) depth++;
            }

            return result;
        }

        private void SkipSubtree() {
            var depth = 1;
            while (AdvanceToNextLt()) {
                if (TrySkipNonElementTag(null)) continue;
                if (_pos + 1 < _span.Length && _span[_pos + 1] == '/') {
                    SkipUntilGt();
                    if (--depth <= 0) return;
                    continue;
                }

                _pos++;
                ReadName();
                if (!SkipOpenTagRemainder()) depth++;
            }
        }

        // --- Shared Tokenization Primitives ---

        private bool TryReadNextAttr(
            out int nameStart, out int nameEnd, out bool hasVal, out int valStart, out int valEnd, out TagClose close) {
            nameStart = nameEnd = valStart = valEnd = 0;
            hasVal = false;
            close = TagClose.Incomplete;

            while (_pos < _span.Length) {
                SkipWhitespace();
                if (_pos >= _span.Length) return false;
                var ch = _span[_pos];
                if (ch == '>') {
                    _pos++;
                    close = TagClose.Open;
                    return false;
                }

                if (ch == '/' && _pos + 1 < _span.Length && _span[_pos + 1] == '>') {
                    _pos += 2;
                    close = TagClose.SelfClosing;
                    return false;
                }

                if (ch == '<') return false;

                nameStart = _pos;
                var attrName = ReadName();
                nameEnd = _pos;
                if (attrName.IsEmpty) {
                    _pos++;
                    continue;
                }

                SkipWhitespace();
                if (_pos < _span.Length && _span[_pos] == '=') {
                    _pos++;
                    SkipWhitespace();
                    if (_pos < _span.Length && _span[_pos] is '"' or '\'') {
                        var quote = _span[_pos++];
                        valStart = _pos;
                        while (_pos < _span.Length && _span[_pos] != quote && _span[_pos] != '\n' &&
                               _span[_pos] != '<') _pos++;
                        valEnd = _pos;
                        hasVal = true;
                        if (_pos < _span.Length && _span[_pos] == quote) _pos++;
                    }
                }

                return true;
            }

            return false;
        }

        private bool TrySkipNonElementTag(XmlElement? cdataTarget) {
            if (_pos + 1 >= _span.Length) return false;
            var next = _span[_pos + 1];
            if (next == '!') {
                if (_pos + 4 <= _span.Length && _span[_pos + 2] == '-' && _span[_pos + 3] == '-') {
                    var rel = _span[(_pos + 4)..].IndexOf("-->", StringComparison.Ordinal);
                    _pos = rel < 0 ? _span.Length : _pos + 4 + rel + 3;
                    return true;
                }

                if (_pos + 9 <= _span.Length && _span.Slice(_pos, 9).SequenceEqual("<![CDATA[")) {
                    var start = _pos + 9;
                    var rel = _span[start..].IndexOf("]]>", StringComparison.Ordinal);
                    if (rel < 0) {
                        _pos = _span.Length;
                        return true;
                    }

                    if (cdataTarget is not null)
                        RecordInnerText(cdataTarget, start, start + rel, captureRange: false, out _);
                    _pos = start + rel + 3;
                    return true;
                }

                return false;
            }

            if (next == '?') {
                var rel = _span[(_pos + 2)..].IndexOf("?>", StringComparison.Ordinal);
                _pos = rel < 0 ? _span.Length : _pos + 2 + rel + 2;
                return true;
            }

            return false;
        }

        private bool SkipOpenTagRemainder() {
            while (_pos < _span.Length) {
                var ch = _span[_pos];
                if (ch == '>') {
                    _pos++;
                    return false;
                }

                if (ch == '/' && _pos + 1 < _span.Length && _span[_pos + 1] == '>') {
                    _pos += 2;
                    return true;
                }

                if (ch is '"' or '\'') {
                    _pos++;
                    while (_pos < _span.Length && _span[_pos] != ch && _span[_pos] != '\n' &&
                           _span[_pos] != '<') _pos++;
                    if (_pos < _span.Length && _span[_pos] == ch) _pos++;
                    continue;
                }

                if (ch == '<') return false;
                _pos++;
            }

            return false;
        }

        private void SkipUntilGt() {
            var rel = _span[_pos..].IndexOf('>');
            _pos = rel < 0 ? _span.Length : _pos + rel + 1;
        }

        private bool AdvanceToNextLt() {
            var rel = _span[_pos..].IndexOf('<');
            if (rel < 0) {
                _pos = _span.Length;
                return false;
            }

            _pos += rel;
            return true;
        }

        private static int FindMatchingOpenIndex(List<XmlElement> stack, ReadOnlySpan<char> closeName) {
            for (var i = stack.Count - 1; i >= 0; i--) {
                if (stack[i].Name.AsSpan().SequenceEqual(closeName)) return i;
            }

            return -1;
        }

        private bool RecordInnerText(XmlElement target, int start, int end, bool captureRange, out TextRange range) {
            range = default;
            var (ts, te) = TrimBounds(start, end);
            if (ts >= te) return false;

            var slice = _text[ts..te];
            if (target.InnerText is null) {
                target.InnerText = slice;
                target.InnerTextSpan = new TextSpan(ts, te);
                if (captureRange) range = GetRange(ts, te);
                return true;
            }

            target.InnerText = string.Concat(target.InnerText, " ", slice);
            target.InnerTextSpan = new TextSpan(target.InnerTextSpan!.Value.Start, te);
            return false;
        }

        private (int Start, int End) TrimBounds(int start, int end) {
            while (start < end && IsWhitespace(_span[start])) start++;
            while (end > start && IsWhitespace(_span[end - 1])) end--;
            return (start, end);
        }

        private TextRange GetRange(int start, int end) => new(GetPosition(start), GetPosition(end));

        private TextPosition GetPosition(int offset) {
            while (_trackedPos < offset) {
                var rel = _span[_trackedPos..offset].IndexOfAny(SourceText.NewLineChars);
                if (rel < 0) {
                    _trackedPos = offset;
                    break;
                }

                _trackedPos += rel;
                if (_span[_trackedPos++] == '\r' && _trackedPos < offset && _span[_trackedPos] == '\n') _trackedPos++;
                _line++;
                _lineStart = _trackedPos;
            }

            return new TextPosition(_line, offset - _lineStart);
        }

        private ReadOnlySpan<char> ReadName() {
            var start = _pos;
            while (_pos < _span.Length && IsNameChar(_span[_pos])) _pos++;
            return _span[start.._pos];
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private string InternSpan(ReadOnlySpan<char> value) {
            if (value.IsEmpty) return "";
            var lookup = _intern.GetAlternateLookup<ReadOnlySpan<char>>();
            if (lookup.TryGetValue(value, out var existing)) return existing;
            var created = new string(value);
            _intern[created] = created;
            return created;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void SkipWhitespace() {
            while (_pos < _span.Length && IsWhitespace(_span[_pos])) _pos++;
        }

        private static XmlElement CreateMinimalElement(string name, XmlElement? parent, bool selfClosing) => new() {
            Name = name,
            NameSpan = default,
            OpenTagSpan = default,
            Parent = parent,
            IsSelfClosing = selfClosing,
            IsOpenTagComplete = true,
            IsClosed = true
        };

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool IsWhitespace(char ch) =>
            ch <= ' ' ? ch is ' ' or '\t' or '\n' or '\r' or '\f' or '\v' : ch >= 0x80 && char.IsWhiteSpace(ch);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool IsNameChar(char ch) =>
            (uint)(ch - 'a') <= 'z' - 'a' ||
            (uint)(ch - 'A') <= 'Z' - 'A' ||
            (uint)(ch - '0') <= '9' - '0' ||
            ch is '_' or '-' or '.' or ':' ||
            (ch >= 0x80 && char.IsLetterOrDigit(ch));
    }
}