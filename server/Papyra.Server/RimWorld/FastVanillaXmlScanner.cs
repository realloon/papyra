using System.Buffers;
using System.Text;
using Papyra.Server.Text;
using Papyra.Server.Xml;

namespace Papyra.Server.RimWorld;

/// <summary>
/// Streaming UTF-8 scanner for immutable vanilla/DLC Def XML files.
/// Avoids allocating SourceText and avoids building XmlElement trees for the ~94% of Defs
/// that have no Name="..." attribute, as well as skipping &lt;li&gt; subtrees inside named Defs.
/// </summary>
internal static class FastVanillaXmlScanner {
    private static readonly SearchValues<byte> NewLineBytes = SearchValues.Create((byte)'\r', (byte)'\n');

    public static void ScanFile(
        string filePath,
        string sourceLabel,
        Dictionary<string, string> stringIntern,
        List<NamedDefEntry> outNamedDefs,
        List<DefEntry> outDefs) {
        var bytes = File.ReadAllBytes(filePath);
        var span = bytes.AsSpan();

        // Fast SIMD pre-filter: skip non-<Defs> files or files with neither <defName nor Name/name attributes
        if (span.IndexOf("<Defs"u8) < 0) {
            return;
        }
        if (span.IndexOf("<defName"u8) < 0 &&
            span.IndexOf("Name"u8) < 0 &&
            span.IndexOf("name"u8) < 0) {
            return;
        }

        var startOffset = 0;
        if (span.Length >= 3 && span[0] == 0xEF && span[1] == 0xBB && span[2] == 0xBF) {
            startOffset = 3; // Skip UTF-8 BOM (matches File.ReadAllText)
        }

        var uri = new Uri(filePath).AbsoluteUri;
        var fileName = Path.GetFileName(filePath);
        var scanner = new Scanner(span, startOffset, uri, filePath, fileName, sourceLabel, stringIntern, outNamedDefs, outDefs);
        scanner.Scan();
    }

    private ref struct Scanner(
        ReadOnlySpan<byte> data,
        int startOffset,
        string uri,
        string filePath,
        string fileName,
        string sourceLabel,
        Dictionary<string, string> stringIntern,
        List<NamedDefEntry> outNamedDefs,
        List<DefEntry> outDefs) {
        private readonly ReadOnlySpan<byte> _data = data;
        private int _pos = startOffset;
        private int _line = 0;
        private int _lineStart = startOffset;

        public void Scan() {
            // Find <Defs> root open tag
            while (_pos < _data.Length) {
                if (!AdvanceToNextLt()) return;
                if (TrySkipNonElementTag()) continue;
                if (_pos + 1 < _data.Length && _data[_pos + 1] == (byte)'/') {
                    SkipUntilGt();
                    continue;
                }

                // Open tag
                _pos++; // skip '<'
                var nameStart = _pos;
                SkipName();
                var nameSpan = _data[nameStart.._pos];
                var selfClosing = SkipOpenTagRemainder();

                if (nameSpan.SequenceEqual("Defs"u8)) {
                    if (!selfClosing) {
                        ScanDefsChildren();
                    }
                    return;
                }

                // Non-<Defs> root (e.g. Patch, ModMetaData) -> nothing to extract
                return;
            }
        }

        private void ScanDefsChildren() {
            while (_pos < _data.Length) {
                if (!AdvanceToNextLt()) return;
                if (TrySkipNonElementTag()) continue;

                if (_pos + 1 < _data.Length && _data[_pos + 1] == (byte)'/') {
                    // Close tag of </Defs> (or stray close tag)
                    _pos += 2;
                    SkipWhitespace();
                    var closeStart = _pos;
                    SkipName();
                    var isDefsClose = _data[closeStart.._pos].SequenceEqual("Defs"u8);
                    SkipUntilGt();
                    if (isDefsClose) return;
                    continue;
                }

                ScanTopLevelDef();
            }
        }

        private void ScanTopLevelDef() {
            _pos++; // skip '<'
            var tagStart = _pos;
            SkipName();
            var tagBytes = _data[tagStart.._pos];
            if (tagBytes.IsEmpty) {
                SkipUntilGt();
                return;
            }

            string? nameAttr = null;
            TextRange nameAttrRange = default;
            string? parentAttr = null;
            var isAbstract = false;
            var inheritFalse = false;
            var isNullTrue = false;

            var selfClosing = false;
            var openComplete = false;

            while (_pos < _data.Length) {
                SkipWhitespace();
                if (_pos >= _data.Length) break;
                var b = _data[_pos];
                if (b == (byte)'>') {
                    _pos++;
                    openComplete = true;
                    break;
                }
                if (b == (byte)'/' && _pos + 1 < _data.Length && _data[_pos + 1] == (byte)'>') {
                    _pos += 2;
                    selfClosing = true;
                    openComplete = true;
                    break;
                }
                if (b == (byte)'<') {
                    break;
                }

                var attrStart = _pos;
                SkipName();
                var attrNameBytes = _data[attrStart.._pos];
                if (attrNameBytes.IsEmpty) {
                    _pos++;
                    continue;
                }

                SkipWhitespace();
                var valStart = 0;
                var valEnd = 0;
                var hasVal = false;
                var valStartPos = default(TextPosition);
                var valEndPos = default(TextPosition);

                if (_pos < _data.Length && _data[_pos] == (byte)'=') {
                    _pos++;
                    SkipWhitespace();
                    if (_pos < _data.Length && (_data[_pos] == (byte)'"' || _data[_pos] == (byte)'\'')) {
                        var quote = _data[_pos++];
                        valStart = _pos;
                        var isName = EqualsAsciiIgnoreCase(attrNameBytes, "Name"u8);
                        if (isName) valStartPos = GetCurrentPosition();

                        while (_pos < _data.Length && _data[_pos] != quote && _data[_pos] != (byte)'\n' && _data[_pos] != (byte)'<') {
                            _pos++;
                        }
                        valEnd = _pos;
                        hasVal = true;
                        if (isName) valEndPos = GetCurrentPosition();
                        if (_pos < _data.Length && _data[_pos] == quote) {
                            _pos++;
                        }
                    }
                }

                if (!hasVal) continue;
                var valBytes = _data[valStart..valEnd];

                if (EqualsAsciiIgnoreCase(attrNameBytes, "Name"u8)) {
                    var v = DecodeString(valBytes);
                    if (!string.IsNullOrWhiteSpace(v)) {
                        nameAttr = v;
                        nameAttrRange = new TextRange(valStartPos, valEndPos);
                    }
                } else if (EqualsAsciiIgnoreCase(attrNameBytes, "ParentName"u8)) {
                    var v = DecodeString(valBytes);
                    if (!string.IsNullOrWhiteSpace(v)) {
                        parentAttr = v;
                    }
                } else if (EqualsAsciiIgnoreCase(attrNameBytes, "Abstract"u8)) {
                    isAbstract = EqualsAsciiIgnoreCase(valBytes, "true"u8);
                } else if (EqualsAsciiIgnoreCase(attrNameBytes, "Inherit"u8)) {
                    inheritFalse = EqualsAsciiIgnoreCase(valBytes, "false"u8);
                } else if (EqualsAsciiIgnoreCase(attrNameBytes, "IsNull"u8)) {
                    isNullTrue = EqualsAsciiIgnoreCase(valBytes, "true"u8);
                }
            }

            if (!openComplete) return;

            var defTagName = InternUtf8(tagBytes);

            if (nameAttr is not null) {
                var defElem = new XmlElement {
                    Name = defTagName,
                    NameSpan = default,
                    OpenTagSpan = default,
                    IsSelfClosing = selfClosing,
                    IsOpenTagComplete = true,
                    IsClosed = true
                };
                defElem.Attributes.Add(new XmlAttribute("Name", default, nameAttr, default, default));
                if (parentAttr is not null) {
                    defElem.Attributes.Add(new XmlAttribute("ParentName", default, parentAttr, default, default));
                }
                if (inheritFalse) {
                    defElem.Attributes.Add(new XmlAttribute("Inherit", default, "False", default, default));
                }
                if (isNullTrue) {
                    defElem.Attributes.Add(new XmlAttribute("IsNull", default, "True", default, default));
                }

                string? defName = null;
                TextRange defNameRange = default;
                string? label = null;

                if (!selfClosing) {
                    ParseNamedDefChildren(defElem, tagBytes, !isAbstract, ref defName, ref defNameRange, ref label);
                }

                outNamedDefs.Add(new NamedDefEntry(
                    Name: nameAttr,
                    ParentName: parentAttr,
                    DefTagName: defTagName,
                    IsAbstract: isAbstract,
                    IsFromMod: false,
                    SourceLabel: sourceLabel,
                    Uri: uri,
                    FilePath: filePath,
                    NameRange: nameAttrRange,
                    Element: defElem) {
                    CachedFileName = fileName
                });

                if (!isAbstract && !string.IsNullOrWhiteSpace(defName)) {
                    outDefs.Add(new DefEntry(
                        DefName: defName,
                        DefTagName: defTagName,
                        Label: string.IsNullOrWhiteSpace(label) ? null : label,
                        IsFromMod: false,
                        SourceLabel: sourceLabel,
                        Uri: uri,
                        FilePath: filePath,
                        DefNameRange: defNameRange) {
                        CachedFileName = fileName
                    });
                }

                return;
            }

            if (selfClosing) return;

            if (isAbstract) {
                SkipSubtree();
                return;
            }

            // Fast path (~94% of all vanilla Defs): zero XmlElement allocations, only read <defName> and <label>
            string? concreteDefName = null;
            TextRange concreteDefNameRange = default;
            string? concreteLabel = null;

            ScanUnnamedConcreteDef(tagBytes, ref concreteDefName, ref concreteDefNameRange, ref concreteLabel);

            if (!string.IsNullOrWhiteSpace(concreteDefName)) {
                outDefs.Add(new DefEntry(
                    DefName: concreteDefName,
                    DefTagName: defTagName,
                    Label: string.IsNullOrWhiteSpace(concreteLabel) ? null : concreteLabel,
                    IsFromMod: false,
                    SourceLabel: sourceLabel,
                    Uri: uri,
                    FilePath: filePath,
                    DefNameRange: concreteDefNameRange) {
                    CachedFileName = fileName
                });
            }
        }

        private void ScanUnnamedConcreteDef(
            ReadOnlySpan<byte> defTagBytes,
            ref string? defName,
            ref TextRange defNameRange,
            ref string? label) {
            while (_pos < _data.Length) {
                if (!AdvanceToNextLt()) return;
                if (TrySkipNonElementTag()) continue;

                if (_pos + 1 < _data.Length && _data[_pos + 1] == (byte)'/') {
                    _pos += 2;
                    SkipWhitespace();
                    var cs = _pos;
                    SkipName();
                    var closeName = _data[cs.._pos];
                    SkipUntilGt();
                    if (closeName.SequenceEqual(defTagBytes) || closeName.SequenceEqual("Defs"u8)) {
                        return;
                    }
                    continue;
                }

                // Direct child open tag
                _pos++; // skip '<'
                var ns = _pos;
                SkipName();
                var childName = _data[ns.._pos];
                var selfClosing = SkipOpenTagRemainder();
                if (selfClosing || childName.IsEmpty) continue;

                if (defName is null && childName.SequenceEqual("defName"u8)) {
                    defName = ReadLeafElementText(captureRange: true, out defNameRange);
                } else if (label is null && childName.SequenceEqual("label"u8)) {
                    label = ReadLeafElementText(captureRange: false, out _);
                } else {
                    SkipSubtree();
                }
            }
        }

        private void ParseNamedDefChildren(
            XmlElement defElem,
            ReadOnlySpan<byte> defTagBytes,
            bool captureDefInfo,
            ref string? defName,
            ref TextRange defNameRange,
            ref string? label) {
            var stack = new List<XmlElement>(8) { defElem };

            while (_pos < _data.Length) {
                var textStart = _pos;
                var lt = _data[_pos..].IndexOf((byte)'<');
                if (lt < 0) {
                    AdvanceLineTracking(_pos, _data.Length);
                    _pos = _data.Length;
                    return;
                }

                if (lt > 0) {
                    var textEnd = _pos + lt;
                    RecordElementInnerText(stack[^1], textStart, textEnd,
                        captureRange: captureDefInfo && stack.Count == 2 && defName is null && stack[^1].Name == "defName",
                        ref defNameRange);
                    AdvanceLineTracking(textStart, textEnd);
                    _pos = textEnd;
                }

                if (TrySkipNonElementTagWithCData(stack[^1])) continue;

                if (_pos + 1 < _data.Length && _data[_pos + 1] == (byte)'/') {
                    _pos += 2;
                    SkipWhitespace();
                    var cs = _pos;
                    SkipName();
                    var closeBytes = _data[cs.._pos];
                    SkipUntilGt();

                    // Pop matching element
                    if (stack.Count == 1 && closeBytes.SequenceEqual(defTagBytes)) {
                        return;
                    }

                    // Match from top down
                    var matchIdx = -1;
                    for (var i = stack.Count - 1; i >= 0; i--) {
                        if (EqualsAsciiOrUtf8(stack[i].Name, closeBytes)) {
                            matchIdx = i;
                            break;
                        }
                    }

                    if (matchIdx < 0) continue;

                    // Capture defName/label before popping depth-1 child
                    if (captureDefInfo && matchIdx == 1) {
                        var child = stack[1];
                        if (defName is null && child.Name == "defName") {
                            defName = child.InnerText;
                        } else if (label is null && child.Name == "label") {
                            label = child.InnerText;
                        }
                    }

                    stack.RemoveRange(matchIdx, stack.Count - matchIdx);
                    if (stack.Count == 0) return;
                    continue;
                }

                // Open tag inside NamedDef
                _pos++; // skip '<'
                var ns = _pos;
                SkipName();
                var childNameBytes = _data[ns.._pos];

                // Skip <li> subtrees completely (not used in scalar/object inheritance!),
                // but mark parent so it is never misidentified as a scalar empty string.
                if (childNameBytes.SequenceEqual("li"u8)) {
                    stack[^1].HasOmittedChildren = true;
                    var liSelfClosing = SkipOpenTagRemainder();
                    if (!liSelfClosing) {
                        SkipSubtree();
                    }
                    continue;
                }

                var childName = InternUtf8(childNameBytes);
                var childElem = new XmlElement {
                    Name = childName,
                    NameSpan = default,
                    OpenTagSpan = default,
                    Parent = stack[^1],
                    IsOpenTagComplete = true,
                    IsClosed = true
                };

                var childSelfClosing = ParseRelevantChildAttributes(childElem);
                childElem.IsSelfClosing = childSelfClosing;
                stack[^1].Children.Add(childElem);

                if (!childSelfClosing && childName.Length > 0) {
                    stack.Add(childElem);
                }
            }
        }

        private bool ParseRelevantChildAttributes(XmlElement element) {
            while (_pos < _data.Length) {
                SkipWhitespace();
                if (_pos >= _data.Length) return false;
                var b = _data[_pos];
                if (b == (byte)'>') {
                    _pos++;
                    return false;
                }
                if (b == (byte)'/' && _pos + 1 < _data.Length && _data[_pos + 1] == (byte)'>') {
                    _pos += 2;
                    return true;
                }
                if (b == (byte)'<') {
                    return false;
                }

                var attrStart = _pos;
                SkipName();
                var attrNameBytes = _data[attrStart.._pos];
                if (attrNameBytes.IsEmpty) {
                    _pos++;
                    continue;
                }

                SkipWhitespace();
                var valStart = 0;
                var valEnd = 0;
                var hasVal = false;
                if (_pos < _data.Length && _data[_pos] == (byte)'=') {
                    _pos++;
                    SkipWhitespace();
                    if (_pos < _data.Length && (_data[_pos] == (byte)'"' || _data[_pos] == (byte)'\'')) {
                        var quote = _data[_pos++];
                        valStart = _pos;
                        while (_pos < _data.Length && _data[_pos] != quote && _data[_pos] != (byte)'\n' && _data[_pos] != (byte)'<') {
                            _pos++;
                        }
                        valEnd = _pos;
                        hasVal = true;
                        if (_pos < _data.Length && _data[_pos] == quote) {
                            _pos++;
                        }
                    }
                }

                if (!hasVal) continue;
                if (EqualsAsciiIgnoreCase(attrNameBytes, "Inherit"u8)) {
                    element.Attributes.Add(new XmlAttribute("Inherit", default, InternUtf8(_data[valStart..valEnd]), default, default));
                } else if (EqualsAsciiIgnoreCase(attrNameBytes, "IsNull"u8)) {
                    element.Attributes.Add(new XmlAttribute("IsNull", default, InternUtf8(_data[valStart..valEnd]), default, default));
                }
            }

            return false;
        }

        private void RecordElementInnerText(
            XmlElement current,
            int start,
            int end,
            bool captureRange,
            ref TextRange capturedRange) {
            var trimmedStart = start;
            while (trimmedStart < end && IsAsciiWhitespace(_data[trimmedStart])) trimmedStart++;
            if (trimmedStart >= end) return;
            var trimmedEnd = end;
            while (trimmedEnd > trimmedStart && IsAsciiWhitespace(_data[trimmedEnd - 1])) trimmedEnd--;
            if (trimmedStart >= trimmedEnd) return;

            var text = DecodeString(_data[trimmedStart..trimmedEnd]);
            if (current.InnerText is null) {
                current.InnerText = text;
                if (captureRange) {
                    capturedRange = ComputeRangeFromCurrentLine(start, trimmedStart, trimmedEnd);
                }
            } else {
                current.InnerText = current.InnerText + " " + text;
            }
        }

        private string? ReadLeafElementText(bool captureRange, out TextRange range) {
            range = default;
            string? text = null;
            var depth = 1;

            while (_pos < _data.Length) {
                var segStart = _pos;
                var lt = _data[_pos..].IndexOf((byte)'<');
                if (lt < 0) {
                    AdvanceLineTracking(_pos, _data.Length);
                    _pos = _data.Length;
                    return text;
                }

                var segEnd = _pos + lt;
                if (depth == 1 && segEnd > segStart) {
                    var ts = segStart;
                    while (ts < segEnd && IsAsciiWhitespace(_data[ts])) ts++;
                    if (ts < segEnd) {
                        var te = segEnd;
                        while (te > ts && IsAsciiWhitespace(_data[te - 1])) te--;
                        if (te > ts) {
                            var part = DecodeString(_data[ts..te]);
                            if (text is null) {
                                text = part;
                                if (captureRange) {
                                    range = ComputeRangeFromCurrentLine(segStart, ts, te);
                                }
                            } else {
                                text = text + " " + part;
                            }
                        }
                    }
                }

                AdvanceLineTracking(segStart, segEnd);
                _pos = segEnd;

                if (TrySkipNonElementTag()) continue;

                if (_pos + 1 < _data.Length && _data[_pos + 1] == (byte)'/') {
                    _pos += 2;
                    SkipWhitespace();
                    SkipName();
                    SkipUntilGt();
                    depth--;
                    if (depth <= 0) {
                        return text;
                    }
                    continue;
                }

                // Nested open tag inside leaf (rare)
                _pos++;
                SkipName();
                if (!SkipOpenTagRemainder()) {
                    depth++;
                }
            }

            return text;
        }

        private void SkipSubtree() {
            var depth = 1;
            while (_pos < _data.Length) {
                if (!AdvanceToNextLt()) return;
                if (TrySkipNonElementTag()) continue;

                if (_pos + 1 < _data.Length && _data[_pos + 1] == (byte)'/') {
                    _pos += 2;
                    SkipWhitespace();
                    SkipName();
                    SkipUntilGt();
                    depth--;
                    if (depth <= 0) return;
                    continue;
                }

                _pos++;
                SkipName();
                if (!SkipOpenTagRemainder()) {
                    depth++;
                }
            }
        }

        private bool AdvanceToNextLt() {
            var rel = _data[_pos..].IndexOf((byte)'<');
            if (rel < 0) {
                AdvanceLineTracking(_pos, _data.Length);
                _pos = _data.Length;
                return false;
            }

            AdvanceLineTracking(_pos, _pos + rel);
            _pos += rel;
            return true;
        }

        private bool TrySkipNonElementTag() {
            if (_pos + 1 >= _data.Length) return false;
            var next = _data[_pos + 1];
            if (next == (byte)'!') {
                if (_pos + 4 <= _data.Length && _data[_pos + 2] == (byte)'-' && _data[_pos + 3] == (byte)'-') {
                    var endRel = _data[(_pos + 4)..].IndexOf("-->"u8);
                    var target = endRel < 0 ? _data.Length : _pos + 4 + endRel + 3;
                    AdvanceLineTracking(_pos, target);
                    _pos = target;
                    return true;
                }
                if (_pos + 9 <= _data.Length && _data.Slice(_pos, 9).SequenceEqual("<![CDATA["u8)) {
                    var endRel = _data[(_pos + 9)..].IndexOf("]]>"u8);
                    var target = endRel < 0 ? _data.Length : _pos + 9 + endRel + 3;
                    AdvanceLineTracking(_pos, target);
                    _pos = target;
                    return true;
                }
                return false;
            }
            if (next == (byte)'?') {
                var endRel = _data[(_pos + 2)..].IndexOf("?>"u8);
                var target = endRel < 0 ? _data.Length : _pos + 2 + endRel + 2;
                AdvanceLineTracking(_pos, target);
                _pos = target;
                return true;
            }
            return false;
        }

        private bool TrySkipNonElementTagWithCData(XmlElement current) {
            if (_pos + 1 >= _data.Length) return false;
            var next = _data[_pos + 1];
            if (next == (byte)'!' && _pos + 9 <= _data.Length && _data.Slice(_pos, 9).SequenceEqual("<![CDATA["u8)) {
                var cdataStart = _pos + 9;
                var endRel = _data[cdataStart..].IndexOf("]]>"u8);
                if (endRel < 0) {
                    AdvanceLineTracking(_pos, _data.Length);
                    _pos = _data.Length;
                    return true;
                }
                var cdataEnd = cdataStart + endRel;
                TextRange unused = default;
                RecordElementInnerText(current, cdataStart, cdataEnd, captureRange: false, ref unused);
                AdvanceLineTracking(_pos, cdataEnd + 3);
                _pos = cdataEnd + 3;
                return true;
            }
            return TrySkipNonElementTag();
        }

        private bool SkipOpenTagRemainder() {
            while (_pos < _data.Length) {
                var b = _data[_pos];
                if (b == (byte)'>') {
                    _pos++;
                    return false;
                }
                if (b == (byte)'/' && _pos + 1 < _data.Length && _data[_pos + 1] == (byte)'>') {
                    _pos += 2;
                    return true;
                }
                if (b == (byte)'"' || b == (byte)'\'') {
                    var q = b;
                    _pos++;
                    while (_pos < _data.Length && _data[_pos] != q && _data[_pos] != (byte)'\n' && _data[_pos] != (byte)'<') {
                        _pos++;
                    }
                    if (_pos < _data.Length && _data[_pos] == q) _pos++;
                    continue;
                }
                if (b == (byte)'\r') {
                    _pos++;
                    if (_pos < _data.Length && _data[_pos] == (byte)'\n') _pos++;
                    _line++;
                    _lineStart = _pos;
                    continue;
                }
                if (b == (byte)'\n') {
                    _pos++;
                    _line++;
                    _lineStart = _pos;
                    continue;
                }
                if (b == (byte)'<') {
                    return false;
                }
                _pos++;
            }
            return false;
        }

        private void SkipUntilGt() {
            var rel = _data[_pos..].IndexOf((byte)'>');
            var target = rel < 0 ? _data.Length : _pos + rel + 1;
            AdvanceLineTracking(_pos, target);
            _pos = target;
        }

        private void SkipName() {
            while (_pos < _data.Length && IsNameByte(_data[_pos])) {
                _pos++;
            }
        }

        private void SkipWhitespace() {
            while (_pos < _data.Length) {
                var b = _data[_pos];
                if (b == (byte)' ' || b == (byte)'\t') {
                    _pos++;
                } else if (b == (byte)'\r') {
                    _pos++;
                    if (_pos < _data.Length && _data[_pos] == (byte)'\n') _pos++;
                    _line++;
                    _lineStart = _pos;
                } else if (b == (byte)'\n') {
                    _pos++;
                    _line++;
                    _lineStart = _pos;
                } else {
                    break;
                }
            }
        }

        private void AdvanceLineTracking(int from, int to) {
            var cur = from;
            while (cur < to) {
                var rel = _data[cur..to].IndexOfAny(NewLineBytes);
                if (rel < 0) return;
                cur += rel;
                if (_data[cur] == (byte)'\r') {
                    cur++;
                    if (cur < to && _data[cur] == (byte)'\n') cur++;
                } else {
                    cur++;
                }
                _line++;
                _lineStart = cur;
            }
        }

        private TextPosition GetCurrentPosition() => GetPositionAt(_pos);

        private TextPosition GetPositionAt(int bytePos) {
            var lineSlice = _data[_lineStart..bytePos];
            var col = Ascii.IsValid(lineSlice) ? lineSlice.Length : Encoding.UTF8.GetCharCount(lineSlice);
            return new TextPosition(_line, col);
        }

        private TextRange ComputeRangeFromCurrentLine(int segStart, int trimmedStart, int trimmedEnd) {
            var savedLine = _line;
            var savedLineStart = _lineStart;

            AdvanceLineTracking(segStart, trimmedStart);
            var startPos = GetPositionAt(trimmedStart);
            AdvanceLineTracking(trimmedStart, trimmedEnd);
            var endPos = GetPositionAt(trimmedEnd);

            _line = savedLine;
            _lineStart = savedLineStart;
            return new TextRange(startPos, endPos);
        }

        private string InternUtf8(ReadOnlySpan<byte> bytes) {
            if (bytes.IsEmpty) return "";
            if (bytes.Length <= 64 && Ascii.IsValid(bytes)) {
                Span<char> chars = stackalloc char[bytes.Length];
                for (var i = 0; i < bytes.Length; i++) {
                    chars[i] = (char)bytes[i];
                }

                var lookup = stringIntern.GetAlternateLookup<ReadOnlySpan<char>>();
                if (lookup.TryGetValue(chars, out var existing)) {
                    return existing;
                }

                var created = new string(chars);
                stringIntern[created] = created;
                return created;
            }

            var str = Encoding.UTF8.GetString(bytes);
            if (stringIntern.TryGetValue(str, out var cached)) return cached;
            stringIntern[str] = str;
            return str;
        }

        private static string DecodeString(ReadOnlySpan<byte> bytes) =>
            bytes.IsEmpty ? "" : Encoding.UTF8.GetString(bytes);

        private static bool IsAsciiWhitespace(byte b) =>
            b is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n';

        private static bool IsNameByte(byte b) =>
            (uint)(b - 'a') <= 'z' - 'a' ||
            (uint)(b - 'A') <= 'Z' - 'A' ||
            (uint)(b - '0') <= '9' - '0' ||
            b is (byte)'_' or (byte)'-' or (byte)'.' or (byte)':' ||
            b >= 0x80;

        private static bool EqualsAsciiIgnoreCase(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b) {
            if (a.Length != b.Length) return false;
            for (var i = 0; i < a.Length; i++) {
                var ca = a[i];
                var cb = b[i];
                if (ca == cb) continue;
                if ((ca | 0x20) != (cb | 0x20)) return false;
                var lower = (byte)(ca | 0x20);
                if (lower < (byte)'a' || lower > (byte)'z') return false;
            }
            return true;
        }

        private static bool EqualsAsciiOrUtf8(string s, ReadOnlySpan<byte> utf8) {
            if (Ascii.IsValid(utf8)) {
                if (s.Length != utf8.Length) return false;
                for (var i = 0; i < utf8.Length; i++) {
                    if (s[i] != (char)utf8[i]) return false;
                }
                return true;
            }

            return Encoding.UTF8.GetString(utf8) == s;
        }
    }
}
