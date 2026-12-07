using System.Runtime.CompilerServices;
using Papyra.Server.Text;

namespace Papyra.Server.Xml;

public static class XmlParser {
    // 128-byte ASCII lookup bitmap: 1 if valid XML name char (A-Z, a-z, 0-9, _, -, ., :)
    private static readonly byte[] AsciiNameCharTable = CreateAsciiNameCharTable();

    private static byte[] CreateAsciiNameCharTable() {
        var table = new byte[128];
        for (var c = 'a'; c <= 'z'; c++) table[c] = 1;
        for (var c = 'A'; c <= 'Z'; c++) table[c] = 1;
        for (var c = '0'; c <= '9'; c++) table[c] = 1;
        table['_'] = 1;
        table['-'] = 1;
        table['.'] = 1;
        table[':'] = 1;
        return table;
    }

    public static XmlDocument Parse(string text) {
        var source = new SourceText(text);
        var doc = new XmlDocument { Source = source };
        var parser = new ParserState(text, doc);
        parser.ParseDocument();
        return doc;
    }

    private ref struct ParserState {
        private readonly string _text;
        private readonly ReadOnlySpan<char> _span;
        private readonly XmlDocument _doc;
        private readonly List<XmlElement> _openStack;
        private readonly Dictionary<string, string> _intern;
        private int _pos;

        public ParserState(string text, XmlDocument doc) {
            _text = text;
            _span = text.AsSpan();
            _doc = doc;
            _openStack = new List<XmlElement>(16);
            _intern = new Dictionary<string, string>(64, StringComparer.Ordinal);
            _pos = 0;
        }

        public void ParseDocument() {
            var span = _span;
            var len = span.Length;

            while (_pos < len) {
                var rel = span[_pos..].IndexOf('<');
                if (rel < 0) {
                    RecordInnerText(_pos, len);
                    _pos = len;
                    break;
                }

                var lt = _pos + rel;
                if (lt > _pos) {
                    RecordInnerText(_pos, lt);
                    _pos = lt;
                }

                if (_pos + 1 < len) {
                    var next = span[_pos + 1];
                    if (next == '/') {
                        ParseCloseTag();
                        continue;
                    }
                    if (next == '!') {
                        if (_pos + 4 <= len && span[_pos + 2] == '-' && span[_pos + 3] == '-') {
                            ParseComment();
                            continue;
                        }
                        if (_pos + 9 <= len && span.Slice(_pos, 9).SequenceEqual("<![CDATA[")) {
                            ParseCData();
                            continue;
                        }
                    } else if (next == '?') {
                        ParseProcessingInstruction();
                        continue;
                    }
                }

                ParseOpenTag();
            }

            for (var i = _openStack.Count - 1; i >= 0; i--) {
                _openStack[i].ContentEndOffset = len;
            }
            _openStack.Clear();
        }

        private void ParseComment() {
            var rel = _span[(_pos + 4)..].IndexOf("-->");
            _pos = rel < 0 ? _span.Length : _pos + 4 + rel + 3;
        }

        private void ParseProcessingInstruction() {
            var rel = _span[(_pos + 2)..].IndexOf("?>");
            _pos = rel < 0 ? _span.Length : _pos + 2 + rel + 2;
        }

        private void ParseCData() {
            var start = _pos + 9;
            var rel = _span[start..].IndexOf("]]>");
            if (rel < 0) {
                _pos = _span.Length;
                return;
            }
            RecordInnerText(start, start + rel);
            _pos = start + rel + 3;
        }

        private void ParseOpenTag() {
            var span = _span;
            var len = span.Length;
            var tagStart = _pos;
            _pos++; // skip '<'

            var nameStart = _pos;
            while (_pos < len && IsNameChar(span[_pos])) {
                _pos++;
            }
            var nameEnd = _pos;
            var name = InternSpan(span[nameStart..nameEnd]);

            var parent = _openStack.Count > 0 ? _openStack[^1] : null;
            var element = new XmlElement {
                Name = name,
                NameSpan = new TextSpan(nameStart, nameEnd),
                OpenTagSpan = new TextSpan(tagStart, _pos),
                Parent = parent
            };

            if (parent is not null) {
                parent.Children.Add(element);
            } else {
                _doc.Roots.Add(element);
            }

            // Fast path: most tags have no attributes and end immediately with '>'
            if (_pos < len && span[_pos] == '>') {
                _pos++;
                element.OpenTagSpan = new TextSpan(tagStart, _pos);
                element.ContentStartOffset = _pos;
                element.ContentEndOffset = _pos;
                element.IsOpenTagComplete = true;
                if (name.Length > 0) {
                    _openStack.Add(element);
                }
                return;
            }

            ParseAttributes(element);

            SkipWhitespace();
            if (_pos < len && span[_pos] == '/' && _pos + 1 < len && span[_pos + 1] == '>') {
                _pos += 2;
                element.OpenTagSpan = new TextSpan(tagStart, _pos);
                element.ContentStartOffset = _pos;
                element.ContentEndOffset = _pos;
                element.IsSelfClosing = true;
                element.IsOpenTagComplete = true;
                element.IsClosed = true;
                return;
            }

            if (_pos < len && span[_pos] == '>') {
                _pos++;
                element.OpenTagSpan = new TextSpan(tagStart, _pos);
                element.ContentStartOffset = _pos;
                element.ContentEndOffset = _pos;
                element.IsOpenTagComplete = true;
                if (name.Length > 0) {
                    _openStack.Add(element);
                }
                return;
            }

            // Incomplete open tag (e.g. user is mid-typing `<ThingDef ` or `<st` before `</ThingDef>`)
            var incompleteEnd = element.HasAttributes
                ? element.Attributes[^1].FullSpan.End
                : nameEnd;
            while (incompleteEnd < len && span[incompleteEnd] is ' ' or '\t') {
                incompleteEnd++;
            }
            element.OpenTagSpan = new TextSpan(tagStart, incompleteEnd);
            element.ContentStartOffset = incompleteEnd;
            element.ContentEndOffset = incompleteEnd;
            element.IsOpenTagComplete = false;
        }

        private void ParseAttributes(XmlElement element) {
            var span = _span;
            var len = span.Length;

            while (_pos < len) {
                SkipWhitespace();
                if (_pos >= len || span[_pos] is '>' or '/' or '<') {
                    break;
                }

                var attrStart = _pos;
                while (_pos < len && IsNameChar(span[_pos])) {
                    _pos++;
                }
                var attrNameEnd = _pos;
                if (attrNameEnd == attrStart) {
                    if (span[_pos] == '<') break;
                    _pos++;
                    continue;
                }

                var attrName = InternSpan(span[attrStart..attrNameEnd]);
                var attrNameSpan = new TextSpan(attrStart, attrNameEnd);

                SkipWhitespace();
                var attrValue = "";
                TextSpan? valueSpan = null;

                if (_pos < len && span[_pos] == '=') {
                    _pos++;
                    SkipWhitespace();
                    if (_pos < len && span[_pos] is '"' or '\'') {
                        var quote = span[_pos];
                        _pos++;
                        var valStart = _pos;
                        while (_pos < len && span[_pos] != quote && span[_pos] != '\n' && span[_pos] != '<') {
                            _pos++;
                        }
                        var valEnd = _pos;
                        attrValue = valEnd > valStart ? _text[valStart..valEnd] : "";
                        valueSpan = new TextSpan(valStart, valEnd);
                        if (_pos < len && span[_pos] == quote) {
                            _pos++;
                        }
                    }
                }

                element.Attributes.Add(new XmlAttribute(
                    attrName,
                    attrNameSpan,
                    attrValue,
                    valueSpan,
                    new TextSpan(attrStart, _pos)));
            }
        }

        private void ParseCloseTag() {
            var span = _span;
            var len = span.Length;
            var tagStart = _pos;
            _pos += 2; // skip "</"
            SkipWhitespace();

            var nameStart = _pos;
            while (_pos < len && IsNameChar(span[_pos])) {
                _pos++;
            }
            var nameEnd = _pos;
            var nameSpan = span[nameStart..nameEnd];

            SkipWhitespace();
            if (_pos < len && span[_pos] == '>') {
                _pos++;
            }

            if (_openStack.Count == 0) {
                return;
            }

            // Fast path: matches top of stack directly (zero string allocations!)
            var topIdx = _openStack.Count - 1;
            if (_openStack[topIdx].Name.AsSpan().SequenceEqual(nameSpan)) {
                var top = _openStack[topIdx];
                _openStack.RemoveAt(topIdx);
                top.ContentEndOffset = tagStart;
                top.CloseTagSpan = new TextSpan(tagStart, _pos);
                top.CloseNameSpan = new TextSpan(nameStart, nameEnd);
                top.IsClosed = true;
                return;
            }

            // Slow path (recovery): search stack from top down
            var matchIdx = -1;
            for (var i = topIdx - 1; i >= 0; i--) {
                if (_openStack[i].Name.AsSpan().SequenceEqual(nameSpan)) {
                    matchIdx = i;
                    break;
                }
            }

            if (matchIdx < 0) {
                return;
            }

            for (var i = topIdx; i > matchIdx; i--) {
                _openStack[i].ContentEndOffset = tagStart;
            }

            var matched = _openStack[matchIdx];
            matched.ContentEndOffset = tagStart;
            matched.CloseTagSpan = new TextSpan(tagStart, _pos);
            matched.CloseNameSpan = new TextSpan(nameStart, nameEnd);
            matched.IsClosed = true;
            _openStack.RemoveRange(matchIdx, _openStack.Count - matchIdx);
        }

        private void RecordInnerText(int start, int end) {
            if (_openStack.Count == 0 || end <= start) return;

            var span = _span;
            var trimmedStart = start;
            while (trimmedStart < end && IsWhitespace(span[trimmedStart])) trimmedStart++;
            if (trimmedStart >= end) return; // Whitespace-only gap: zero allocations!

            var trimmedEnd = end;
            while (trimmedEnd > trimmedStart && IsWhitespace(span[trimmedEnd - 1])) trimmedEnd--;

            var current = _openStack[^1];
            var slice = _text[trimmedStart..trimmedEnd];
            if (current.InnerText is null) {
                current.InnerText = slice;
                current.InnerTextSpan = new TextSpan(trimmedStart, trimmedEnd);
            } else {
                current.InnerText = string.Concat(current.InnerText, " ", slice);
                current.InnerTextSpan = new TextSpan(current.InnerTextSpan!.Value.Start, trimmedEnd);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private string InternSpan(ReadOnlySpan<char> value) {
            if (value.IsEmpty) return "";
            var lookup = _intern.GetAlternateLookup<ReadOnlySpan<char>>();
            if (lookup.TryGetValue(value, out var existing)) {
                return existing;
            }
            var created = new string(value);
            _intern[created] = created;
            return created;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void SkipWhitespace() {
            var span = _span;
            var len = span.Length;
            while (_pos < len && IsWhitespace(span[_pos])) {
                _pos++;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool IsWhitespace(char ch) =>
            ch <= ' ' ? (ch == ' ' || ch == '\t' || ch == '\n' || ch == '\r' || ch == '\f' || ch == '\v')
                      : (ch >= 0x80 && char.IsWhiteSpace(ch));

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool IsNameChar(char ch) =>
            ch < 128 ? AsciiNameCharTable[ch] != 0 : char.IsLetterOrDigit(ch);
    }
}
