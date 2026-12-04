using Papyra.Core.Text;

namespace Papyra.Core.Xml;

public static class XmlParser {
    public static XmlDocument Parse(string text) {
        var source = new SourceText(text);
        var doc = new XmlDocument { Source = source };
        var parser = new ParserState(text, doc);
        parser.ParseDocument();
        return doc;
    }

    private sealed class ParserState(string text, XmlDocument doc) {
        private int _pos;
        private readonly Stack<XmlElement> _openStack = new();

        public void ParseDocument() {
            while (_pos < text.Length) {
                var lt = text.IndexOf('<', _pos);
                if (lt < 0) {
                    RecordInnerText(_pos, text.Length);
                    _pos = text.Length;
                    break;
                }

                if (lt > _pos) {
                    RecordInnerText(_pos, lt);
                    _pos = lt;
                }

                if (StartsWith("<!--")) {
                    ParseComment();
                } else if (StartsWith("<?")) {
                    ParseProcessingInstruction();
                } else if (StartsWith("<![CDATA[")) {
                    ParseCData();
                } else if (StartsWith("</")) {
                    ParseCloseTag();
                } else {
                    ParseOpenTag();
                }
            }

            while (_openStack.Count > 0) {
                var unclosed = _openStack.Pop();
                unclosed.ContentEndOffset = text.Length;
                if (unclosed.IsOpenTagComplete && !string.IsNullOrEmpty(unclosed.Name)) {
                    doc.Errors.Add(new XmlSyntaxError(
                        unclosed.NameSpan,
                        $"Unclosed tag '<{unclosed.Name}>'."));
                }
            }
        }

        private void ParseComment() {
            var start = _pos;
            var end = text.IndexOf("-->", _pos + 4, StringComparison.Ordinal);
            if (end < 0) {
                doc.Errors.Add(new XmlSyntaxError(new TextSpan(start, text.Length), "Unterminated XML comment."));
                _pos = text.Length;
                return;
            }

            _pos = end + 3;
        }

        private void ParseProcessingInstruction() {
            var start = _pos;
            var end = text.IndexOf("?>", _pos + 2, StringComparison.Ordinal);
            if (end < 0) {
                doc.Errors.Add(new XmlSyntaxError(new TextSpan(start, text.Length),
                    "Unterminated processing instruction."));
                _pos = text.Length;
                return;
            }

            _pos = end + 2;
        }

        private void ParseCData() {
            var start = _pos;
            var end = text.IndexOf("]]>", _pos + 9, StringComparison.Ordinal);
            if (end < 0) {
                doc.Errors.Add(new XmlSyntaxError(new TextSpan(start, text.Length), "Unterminated CDATA section."));
                _pos = text.Length;
                return;
            }

            RecordInnerText(start + 9, end);
            _pos = end + 3;
        }

        private void ParseOpenTag() {
            var tagStart = _pos;
            _pos++; // skip '<'

            var nameStart = _pos;
            while (_pos < text.Length && IsNameChar(text[_pos])) {
                _pos++;
            }

            var nameEnd = _pos;
            var name = text[nameStart..nameEnd];

            var parent = _openStack.Count > 0 ? _openStack.Peek() : null;
            var element = new XmlElement {
                Name = name,
                NameSpan = new TextSpan(nameStart, nameEnd),
                OpenTagSpan = new TextSpan(tagStart, _pos),
                Parent = parent
            };

            if (parent is not null) {
                parent.Children.Add(element);
            } else {
                doc.Roots.Add(element);
            }

            // If user just typed '<' or '<prefix' right before another '<' or newline/EOF, keep it as an incomplete open tag
            ParseAttributes(element);

            SkipWhitespace();
            if (_pos < text.Length && text[_pos] == '/' && _pos + 1 < text.Length && text[_pos + 1] == '>') {
                _pos += 2;
                element.OpenTagSpan = new TextSpan(tagStart, _pos);
                element.ContentStartOffset = _pos;
                element.ContentEndOffset = _pos;
                element.IsSelfClosing = true;
                element.IsOpenTagComplete = true;
                element.IsClosed = true;
                return;
            }

            if (_pos < text.Length && text[_pos] == '>') {
                _pos++;
                element.OpenTagSpan = new TextSpan(tagStart, _pos);
                element.ContentStartOffset = _pos;
                element.ContentEndOffset = _pos;
                element.IsOpenTagComplete = true;
                if (!string.IsNullOrEmpty(name)) {
                    _openStack.Push(element);
                } else {
                    doc.Errors.Add(new XmlSyntaxError(element.OpenTagSpan, "Expected tag name after '<'."));
                }

                return;
            }

            // Incomplete open tag (e.g. user is mid-typing `<st` before `</ThingDef>`)
            var incompleteEnd = element.Attributes.Count > 0
                ? element.Attributes[^1].FullSpan.End
                : nameEnd;
            element.OpenTagSpan = new TextSpan(tagStart, incompleteEnd);
            element.ContentStartOffset = incompleteEnd;
            element.ContentEndOffset = incompleteEnd;
            element.IsOpenTagComplete = false;
            doc.Errors.Add(new XmlSyntaxError(
                element.OpenTagSpan,
                string.IsNullOrEmpty(name) ? "Incomplete tag '<'." : $"Incomplete tag '<{name}'."));
        }

        private void ParseAttributes(XmlElement element) {
            while (_pos < text.Length) {
                SkipWhitespace();
                if (_pos >= text.Length || text[_pos] is '>' or '/' or '<') {
                    break;
                }

                var attrStart = _pos;
                while (_pos < text.Length && IsNameChar(text[_pos])) {
                    _pos++;
                }

                var attrNameEnd = _pos;
                if (attrNameEnd == attrStart) {
                    // Unexpected character inside open tag; recover gracefully
                    if (text[_pos] == '<') break;
                    _pos++;
                    continue;
                }

                var attrName = text[attrStart..attrNameEnd];
                var attrNameSpan = new TextSpan(attrStart, attrNameEnd);

                SkipWhitespace();
                var attrValue = "";
                var valueSpan = new TextSpan(_pos, _pos);

                if (_pos < text.Length && text[_pos] == '=') {
                    _pos++;
                    SkipWhitespace();
                    if (_pos < text.Length && text[_pos] is '"' or '\'') {
                        var quote = text[_pos];
                        _pos++;
                        var valStart = _pos;
                        while (_pos < text.Length && text[_pos] != quote && text[_pos] != '\n' && text[_pos] != '<') {
                            _pos++;
                        }

                        var valEnd = _pos;
                        attrValue = text[valStart..valEnd];
                        valueSpan = new TextSpan(valStart, valEnd);
                        if (_pos < text.Length && text[_pos] == quote) {
                            _pos++;
                        } else {
                            doc.Errors.Add(new XmlSyntaxError(
                                new TextSpan(attrStart, _pos),
                                $"Unterminated attribute value for '{attrName}'."));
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
            var tagStart = _pos;
            _pos += 2; // skip "</"
            SkipWhitespace();

            var nameStart = _pos;
            while (_pos < text.Length && IsNameChar(text[_pos])) {
                _pos++;
            }

            var nameEnd = _pos;
            var name = text[nameStart..nameEnd];

            SkipWhitespace();
            if (_pos < text.Length && text[_pos] == '>') {
                _pos++;
            } else {
                doc.Errors.Add(new XmlSyntaxError(
                    new TextSpan(tagStart, _pos),
                    $"Incomplete closing tag '</{name}'."));
            }

            var closeSpan = new TextSpan(tagStart, _pos);
            var closeNameSpan = new TextSpan(nameStart, nameEnd);

            if (_openStack.Count == 0) {
                doc.Errors.Add(new XmlSyntaxError(closeSpan, $"Unexpected closing tag '</{name}>'."));
                return;
            }

            // Check if this closing tag matches an ancestor on the stack
            if (_openStack.All(e => e.Name != name)) {
                doc.Errors.Add(new XmlSyntaxError(
                    closeSpan,
                    $"Closing tag '</{name}>' does not match open tag '<{_openStack.Peek().Name}>'."));
                return;
            }

            while (_openStack.Count > 0) {
                var top = _openStack.Pop();
                if (top.Name == name) {
                    top.ContentEndOffset = tagStart;
                    top.CloseTagSpan = closeSpan;
                    top.CloseNameSpan = closeNameSpan;
                    top.IsClosed = true;
                    break;
                } else {
                    top.ContentEndOffset = tagStart;
                    doc.Errors.Add(new XmlSyntaxError(
                        top.NameSpan,
                        $"Unclosed tag '<{top.Name}>'."));
                }
            }
        }

        private void RecordInnerText(int start, int end) {
            if (_openStack.Count == 0 || end <= start) return;
            var current = _openStack.Peek();
            var slice = text[start..end];
            if (string.IsNullOrWhiteSpace(slice)) return;

            var trimmedStart = start;
            while (trimmedStart < end && char.IsWhiteSpace(text[trimmedStart])) trimmedStart++;
            var trimmedEnd = end;
            while (trimmedEnd > trimmedStart && char.IsWhiteSpace(text[trimmedEnd - 1])) trimmedEnd--;

            if (current.InnerText is null) {
                current.InnerText = text[trimmedStart..trimmedEnd];
                current.InnerTextSpan = new TextSpan(trimmedStart, trimmedEnd);
            } else {
                current.InnerText += " " + text[trimmedStart..trimmedEnd];
                current.InnerTextSpan = new TextSpan(current.InnerTextSpan!.Value.Start, trimmedEnd);
            }
        }

        private bool StartsWith(string value) =>
            _pos + value.Length <= text.Length &&
            string.CompareOrdinal(text, _pos, value, 0, value.Length) == 0;

        private void SkipWhitespace() {
            while (_pos < text.Length && char.IsWhiteSpace(text[_pos])) {
                _pos++;
            }
        }

        private static bool IsNameChar(char ch) =>
            char.IsLetterOrDigit(ch) || ch is '_' or '-' or '.' or ':';
    }
}