using System.Collections.Immutable;

namespace Syno.Files;

/// <summary>A range in the aligned display, with a zero-based first row.</summary>
public readonly record struct TextRowRange(int FirstRow, int Count)
{
    internal int End => FirstRow + Count;
}

/// <summary>A changed range within a line, measured in UTF-16 code units.</summary>
public readonly record struct TextMark(int Start, int Length);

/// <summary>A physical line, numbered from one in its original file.</summary>
public readonly record struct TextComparisonLine(int Number, ReadOnlyMemory<char> Text, ImmutableArray<TextMark> Marks);

public readonly record struct TextComparisonRow(TextComparisonLine? Left, TextComparisonLine? Right, bool Differs);

public sealed partial record TextComparison
{
    private readonly TextComparisonOptions _options;
    private ImmutableArray<RowSpan> Spans { get; init; }

    public int RowCount { get; private init; }
    public ImmutableArray<TextRowRange> Differences { get; private init; }

    /// <summary>Copies an aligned row range to the opposite side and returns a new comparison.</summary>
    public Task<TextComparison> MergeAsync(CompareSide source, TextRowRange rows, CancellationToken cancellationToken = default)
    {
        if (!Enum.IsDefined(source))
            throw new ArgumentOutOfRangeException(nameof(source));
        if (rows.FirstRow < 0 || rows.FirstRow >= RowCount || rows.Count < 1 || rows.Count > RowCount - rows.FirstRow)
            throw new ArgumentOutOfRangeException(nameof(rows));
        return Task.Run(() =>
        {
            var start = LinesAt(rows.FirstRow);
            var end = LinesAt(rows.End);
            var left = start.Left..end.Left;
            var right = start.Right..end.Right;
            return source == CompareSide.Left
                ? ApplyEdit(CompareSide.Right, Right.ReplaceLines(right, Left.Lines.AsSpan()[left], cancellationToken), cancellationToken)
                : ApplyEdit(CompareSide.Left, Left.ReplaceLines(left, Right.Lines.AsSpan()[right], cancellationToken), cancellationToken);
        }, cancellationToken);
    }

    /// <summary>Returns the requested rows and computes highlights for those rows.</summary>
    public Task<IReadOnlyList<TextComparisonRow>> ReadPageAsync(int firstRow, int rows, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(firstRow);
        ArgumentOutOfRangeException.ThrowIfLessThan(rows, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(rows, ViewerFile.MaxPageRows);
        return Task.Run(() => ReadPage(firstRow, rows, cancellationToken), cancellationToken);
    }

    /// <summary>Returns differences with surrounding context, joining overlapping or adjacent ranges.</summary>
    public Task<ImmutableArray<TextRowRange>> GetDifferenceRangesAsync(int context, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(context);
        return Task.Run(() => GetDifferenceRanges(Math.Min(context, RowCount), cancellationToken), cancellationToken);
    }

    private IReadOnlyList<TextComparisonRow> ReadPage(int firstRow, int rows, CancellationToken token)
    {
        if (firstRow >= RowCount)
            return [];
        var page = new TextComparisonRow[Math.Min(rows, RowCount - firstRow)];
        var spanIndex = FirstEndingAfter(Spans, firstRow, static span => span.Rows.End);
        var differenceIndex = FirstEndingAfter(Differences, firstRow, static range => range.End);
        for (var i = 0; i < page.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            var row = firstRow + i;
            if (row == Spans[spanIndex].Rows.End)
                spanIndex++;
            if (differenceIndex < Differences.Length && row == Differences[differenceIndex].End)
                differenceIndex++;
            var span = Spans[spanIndex];
            var offset = row - span.Rows.FirstRow;
            var left = Line(Left.Lines, span.Lines.LeftStart, span.Lines.LeftCount, offset);
            var right = Line(Right.Lines, span.Lines.RightStart, span.Lines.RightCount, offset);
            var differs = differenceIndex < Differences.Length && row >= Differences[differenceIndex].FirstRow;
            page[i] = differs ? Highlight(left, right, token) : new(left, right, false);
        }
        return page;
    }

    private static TextComparisonLine? Line(ImmutableArray<ReadOnlyMemory<char>> lines, int start, int count, int offset) =>
        offset < count ? new(start + offset + 1, lines[start + offset], []) : null;

    /// <summary>The zero-based line of <paramref name="side"/> that a row shows. A row where that side has no
    /// line gives the line that text typed there goes before, which is the line count after the last line.</summary>
    public int LineAt(CompareSide side, int row)
    {
        if (!Enum.IsDefined(side))
            throw new ArgumentOutOfRangeException(nameof(side));
        if (row < 0 || row > RowCount)
            throw new ArgumentOutOfRangeException(nameof(row));
        var lines = LinesAt(row);
        return side == CompareSide.Left ? lines.Left : lines.Right;
    }

    private (int Left, int Right) LinesAt(int row)
    {
        var index = FirstEndingAfter(Spans, row, static span => span.Rows.End);
        if (index == Spans.Length)
            return (Left.Lines.Length, Right.Lines.Length);
        var span = Spans[index];
        var offset = row - span.Rows.FirstRow;
        return (span.Lines.LeftStart + Math.Min(offset, span.Lines.LeftCount),
            span.Lines.RightStart + Math.Min(offset, span.Lines.RightCount));
    }

    private ImmutableArray<TextRowRange> GetDifferenceRanges(int context, CancellationToken token)
    {
        if (context == 0)
            return Differences;
        var ranges = ImmutableArray.CreateBuilder<TextRowRange>();
        foreach (var group in Differences)
        {
            token.ThrowIfCancellationRequested();
            var first = Math.Max(0, group.FirstRow - context);
            var end = Math.Min(RowCount, group.End + context);
            if (ranges.Count > 0 && first <= ranges[^1].End)
                ranges[^1] = new(ranges[^1].FirstRow, end - ranges[^1].FirstRow);
            else
                ranges.Add(new(first, end - first));
        }
        return ranges.ToImmutable();
    }

    private static int FirstEndingAfter<T>(ImmutableArray<T> ranges, int row, Func<T, int> end)
    {
        var low = 0;
        var high = ranges.Length;
        while (low < high)
        {
            var middle = low + (high - low) / 2;
            if (end(ranges[middle]) <= row)
                low = middle + 1;
            else
                high = middle;
        }
        return low;
    }
}
