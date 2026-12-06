namespace Papyra.Server.Text;

public readonly record struct TextPosition(int Line, int Character);

public readonly record struct TextSpan(int Start, int End) {
    public int Length => End - Start;

    public bool Contains(int offset) => offset >= Start && offset < End;
    public bool ContainsInclusive(int offset) => offset >= Start && offset <= End;
    public bool Overlaps(TextSpan other) => Start <= other.End && other.Start <= End;
}

public readonly record struct TextRange(TextPosition Start, TextPosition End);

public sealed class SourceText {
    private readonly int[] _lineStarts;

    public string Content { get; }
    public int Length => Content.Length;

    public SourceText(string content) {
        Content = content;
        var starts = new List<int> { 0 };
        for (var i = 0; i < content.Length; i++) {
            if (content[i] == '\r') {
                if (i + 1 < content.Length && content[i + 1] == '\n') {
                    i++;
                }

                starts.Add(i + 1);
            } else if (content[i] == '\n') {
                starts.Add(i + 1);
            }
        }

        _lineStarts = starts.ToArray();
    }

    public TextPosition GetPosition(int offset) {
        offset = Math.Clamp(offset, 0, Content.Length);
        var line = Array.BinarySearch(_lineStarts, offset);
        if (line < 0) {
            line = ~line - 1;
        }

        return new TextPosition(line, offset - _lineStarts[line]);
    }

    public int GetOffset(TextPosition position) {
        if (_lineStarts.Length == 0) return 0;
        var line = Math.Clamp(position.Line, 0, _lineStarts.Length - 1);
        var lineStart = _lineStarts[line];
        var nextLineStart = line + 1 < _lineStarts.Length ? _lineStarts[line + 1] : Content.Length;
        var maxOffset = nextLineStart;
        if (line + 1 < _lineStarts.Length) {
            if (maxOffset > lineStart && Content[maxOffset - 1] == '\n') maxOffset--;
            if (maxOffset > lineStart && Content[maxOffset - 1] == '\r') maxOffset--;
        }

        return Math.Clamp(lineStart + Math.Max(0, position.Character), lineStart, maxOffset);
    }

    public TextRange GetRange(TextSpan span) =>
        new(GetPosition(span.Start), GetPosition(span.End));

    public TextSpan GetSpan(TextRange range) =>
        new(GetOffset(range.Start), GetOffset(range.End));

    public TextSpan ExpandToFullLinesIfAlone(TextSpan span) {
        var start = Math.Clamp(span.Start, 0, Content.Length);
        var end = Math.Clamp(span.End, start, Content.Length);

        var lineStart = start;
        while (lineStart > 0 && Content[lineStart - 1] is ' ' or '\t') {
            lineStart--;
        }

        var aloneBefore = lineStart == 0 || Content[lineStart - 1] is '\n' or '\r';
        if (!aloneBefore) {
            return new TextSpan(start, end);
        }

        var lineEnd = end;
        while (lineEnd < Content.Length && Content[lineEnd] is ' ' or '\t') {
            lineEnd++;
        }

        if (lineEnd < Content.Length && Content[lineEnd] == '\r') {
            lineEnd++;
            if (lineEnd < Content.Length && Content[lineEnd] == '\n') {
                lineEnd++;
            }

            return new TextSpan(lineStart, lineEnd);
        }

        if (lineEnd < Content.Length && Content[lineEnd] == '\n') {
            lineEnd++;
            return new TextSpan(lineStart, lineEnd);
        }

        if (lineEnd == Content.Length) {
            if (lineStart > 0 && Content[lineStart - 1] == '\n') {
                lineStart--;
                if (lineStart > 0 && Content[lineStart - 1] == '\r') {
                    lineStart--;
                }
            } else if (lineStart > 0 && Content[lineStart - 1] == '\r') {
                lineStart--;
            }

            return new TextSpan(lineStart, lineEnd);
        }

        return new TextSpan(start, end);
    }
}