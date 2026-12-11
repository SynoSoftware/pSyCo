using System.Buffers;
using static Syno.Files.ComparisonRead;

namespace Syno.Files;

/// <summary>One aligned row. ChangedBytes uses bit zero for the first byte in the row.</summary>
public readonly record struct BinaryComparisonRow(ViewerHexRow? Left, ViewerHexRow? Right, ushort ChangedBytes);

public sealed partial class BinaryComparison
{
    /// <summary>Reads a page of aligned rows for display, preserving an absent side at the end of a shorter file.</summary>
    public Task<IReadOnlyList<BinaryComparisonRow>> ReadPageAsync(long firstRow, int rows, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(firstRow);
        ArgumentOutOfRangeException.ThrowIfLessThan(rows, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(rows, ViewerFile.MaxPageRows);
        return Task.Run(() => ReadPageCoreAsync(firstRow, rows, cancellationToken), cancellationToken);
    }

    private async Task<IReadOnlyList<BinaryComparisonRow>> ReadPageCoreAsync(long firstRow, int rows, CancellationToken token)
    {
        if (firstRow >= RowCount)
            return [];
        RequireLength(_left, LeftLength);
        RequireLength(_right, RightLength);
        var offset = firstRow * ViewerHexRow.Width;
        var count = (int)Math.Min(rows, RowCount - firstRow);
        var capacity = count * ViewerHexRow.Width;
        var leftCount = (int)Math.Clamp(LeftLength - offset, 0, capacity);
        var rightCount = (int)Math.Clamp(RightLength - offset, 0, capacity);
        var left = ArrayPool<byte>.Shared.Rent(leftCount);
        var right = ArrayPool<byte>.Shared.Rent(rightCount);
        try
        {
            await Task.WhenAll(ReadAsync(_left, offset, left.AsMemory(0, leftCount), token),
                ReadAsync(_right, offset, right.AsMemory(0, rightCount), token)).ConfigureAwait(false);
            var page = new BinaryComparisonRow[count];
            for (var row = 0; row < count; row++)
            {
                token.ThrowIfCancellationRequested();
                var at = row * ViewerHexRow.Width;
                var a = at < leftCount ? left.AsSpan(at, Math.Min(ViewerHexRow.Width, leftCount - at)) : [];
                var b = at < rightCount ? right.AsSpan(at, Math.Min(ViewerHexRow.Width, rightCount - at)) : [];
                page[row] = new(a.IsEmpty ? null : ViewerHexRow.Create(LeftLength, offset + at, a),
                    b.IsEmpty ? null : ViewerHexRow.Create(RightLength, offset + at, b), ChangedBytes(a, b));
            }
            return page;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(left);
            ArrayPool<byte>.Shared.Return(right);
        }
    }

    private static ushort ChangedBytes(ReadOnlySpan<byte> left, ReadOnlySpan<byte> right)
    {
        var bits = 0;
        for (var at = 0; at < Math.Max(left.Length, right.Length); at++)
        {
            if (at >= left.Length || at >= right.Length || left[at] != right[at])
                bits |= 1 << at;
        }
        return (ushort)bits;
    }
}
