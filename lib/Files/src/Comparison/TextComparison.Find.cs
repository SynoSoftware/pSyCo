using System.Text;

namespace Syno.Files;

/// <summary>A caret in aligned text, with a zero-based row and UTF-16 column.</summary>
public readonly record struct ComparisonCaret(CompareSide Side, int Row, int Column);

/// <summary>The UTF-16 match within an aligned row, including the side it belongs to.</summary>
public readonly record struct ComparisonTextMatch(CompareSide Side, int Row, TextMark Mark);

public sealed partial record TextComparison
{
    private const int FindWindow = 16 * 1024;

    /// <summary>Finds literal text from the caret, then searches the full opposite side if needed.</summary>
    /// <remarks>Forward includes the caret. Backward only includes matches that end at or before it.</remarks>
    public Task<ComparisonTextMatch?> FindAsync(TextFindQuery query, ComparisonCaret caret, ViewerFindDirection direction,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentException.ThrowIfNullOrEmpty(query.Text);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(query.Text.Length, ViewerFile.MaxFindTextLength);
        if (!Enum.IsDefined(caret.Side) || caret.Row < 0 || caret.Row > RowCount || caret.Column < 0)
            throw new ArgumentOutOfRangeException(nameof(caret));
        if (!Enum.IsDefined(direction))
            throw new ArgumentOutOfRangeException(nameof(direction));
        return Task.Run(() => Find(query, caret, direction == ViewerFindDirection.Backward, cancellationToken), cancellationToken);
    }

    private ComparisonTextMatch? Find(TextFindQuery query, ComparisonCaret caret, bool backward, CancellationToken token)
    {
        var step = backward ? -1 : 1;
        var edge = backward ? int.MaxValue : 0;
        var comparison = query.MatchCase ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        var opposite = caret.Side == CompareSide.Left ? CompareSide.Right : CompareSide.Left;
        return FindOnSide(caret) ?? FindOnSide(new(opposite, backward ? RowCount : 0, edge));

        ComparisonTextMatch? FindOnSide(ComparisonCaret start)
        {
            var lines = Document(start.Side).Lines;
            var line = LineAtBoundary(start.Side, start.Row);
            var hasLine = start.Row < RowCount && LineAtBoundary(start.Side, start.Row + 1) > line;
            if (backward && !hasLine)
                line--;
            var column = hasLine ? start.Column : edge;
            for (; line >= 0 && line < lines.Length; line += step)
            {
                token.ThrowIfCancellationRequested();
                if (FindInLine(lines[line].Span, column) is { } mark)
                    return new(start.Side, RowOf(start.Side, line), mark);
                column = edge;
            }
            return null;
        }

        TextMark? FindInLine(ReadOnlySpan<char> text, int column)
        {
            var length = query.Text.Length;
            var first = backward ? 0 : column;
            var end = (backward ? Math.Min(text.Length, column) : text.Length) - length + 1;
            while (first < end)
            {
                token.ThrowIfCancellationRequested();
                var low = backward ? Math.Max(first, end - FindWindow) : first;
                var high = backward ? end : Math.Min(end, first + FindWindow);
                var window = text[low..(high + length - 1)];
                var next = backward ? window.LastIndexOf(query.Text, comparison) : window.IndexOf(query.Text, comparison);
                if (next >= 0)
                {
                    var start = low + next;
                    var after = start + length;
                    if (!query.WholeWords || (!TextFindQuery.IsWord(RuneBefore(text[..start])) &&
                        !TextFindQuery.IsWord(RuneAfter(text[after..]))))
                        return new(start, length);
                    low = start;
                    high = start + 1;
                }
                if (backward)
                    end = low;
                else
                    first = high;
            }
            return null;
        }
    }

    private int LineAtBoundary(CompareSide side, int row)
    {
        var boundary = LinesAt(row);
        return side == CompareSide.Left ? boundary.Left : boundary.Right;
    }

    private int RowOf(CompareSide side, int line)
    {
        var span = Spans[side == CompareSide.Left
            ? FirstEndingAfter(Spans, line, static span => span.Lines.LeftEnd)
            : FirstEndingAfter(Spans, line, static span => span.Lines.RightEnd)];
        return span.Rows.FirstRow + line - (side == CompareSide.Left ? span.Lines.LeftStart : span.Lines.RightStart);
    }

    private static Rune RuneBefore(ReadOnlySpan<char> text)
    {
        Rune.DecodeLastFromUtf16(text, out var rune, out _);
        return rune;
    }

    private static Rune RuneAfter(ReadOnlySpan<char> text)
    {
        Rune.DecodeFromUtf16(text, out var rune, out _);
        return rune;
    }
}
