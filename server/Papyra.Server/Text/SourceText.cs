using System.Buffers;

namespace Papyra.Server.Text;

public readonly record struct TextPosition(int Line, int Character);

public readonly record struct TextSpan(int Start, int End) {
    public int Length => End - Start;

    public bool Contains(int offset) => offset >= Start && offset < End;
    public bool ContainsInclusive(int offset) => offset >= Start && offset <= End;
    public bool Overlaps(TextSpan other) => Start <= other.End && other.Start <= End;
}

public readonly record struct TextRange(TextPosition Start, TextPosition End);

public sealed class SourceText(string content) {
    internal static readonly SearchValues<char> NewLineChars = SearchValues.Create('\r', '\n');

    private int[]? _lineStarts;

    public string Content { get; } = content;
    public int Length => Content.Length;

    private int[] LineStarts => _lineStarts ??= ComputeLineStarts(Content);

    private static int[] ComputeLineStarts(string content) {
        var span = content.AsSpan();
        var starts = new List<int>(Math.Max(4, content.Length / 40 + 2)) { 0 };
        var pos = 0;

        while (pos < span.Length) {
            var rel = span[pos..].IndexOfAny(NewLineChars);
            if (rel < 0) break;

            pos += rel;
            if (span[pos] == '\r') {
                pos++;
                if (pos < span.Length && span[pos] == '\n') {
                    pos++;
                }
            } else {
                pos++;
            }

            starts.Add(pos);
        }

        return starts.ToArray();
    }

    public TextPosition GetPosition(int offset) {
        var lineStarts = LineStarts;
        offset = Math.Clamp(offset, 0, Content.Length);
        var line = Array.BinarySearch(lineStarts, offset);
        if (line < 0) {
            line = ~line - 1;
        }

        return new TextPosition(line, offset - lineStarts[line]);
    }

    public int GetOffset(TextPosition position) {
        var lineStarts = LineStarts;
        if (lineStarts.Length == 0) return 0;
        var line = Math.Clamp(position.Line, 0, lineStarts.Length - 1);
        var lineStart = lineStarts[line];
        var nextLineStart = line + 1 < lineStarts.Length ? lineStarts[line + 1] : Content.Length;
        var maxOffset = nextLineStart;
        if (line + 1 < lineStarts.Length) {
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
