using static Syno.Files.ComparisonRead;

namespace Syno.Files;

/// <summary>The half-open byte range of a match in one side of a Hex comparison.</summary>
public readonly record struct BinaryComparisonMatch(CompareSide Side, long Start, long End)
{
    public long Row => Start / ViewerHexRow.Width;
}

public sealed partial class BinaryComparison
{
    /// <summary>Finds bytes from <paramref name="offset"/> in one side, then in the whole other side, as text Find does.</summary>
    /// <remarks>Forward includes the offset. Backward finds a match that starts before it.</remarks>
    public Task<BinaryComparisonMatch?> FindAsync(ViewerHexPattern pattern, CompareSide side, long offset,
        ViewerFindDirection direction, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(pattern);
        return FindAsync((file, from, token) => file.FindHexAsync(pattern, from, direction, token), side, offset, direction,
            cancellationToken);
    }

    /// <summary>Finds text, decoded in each file's own encoding as the Viewer reads it; otherwise as the bytes overload.</summary>
    public Task<BinaryComparisonMatch?> FindAsync(TextFindQuery query, CompareSide side, long offset,
        ViewerFindDirection direction, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentException.ThrowIfNullOrEmpty(query.Text);
        return FindAsync((file, from, token) => file.FindTextAsync(query.Text, from, direction, query.MatchCase, query.WholeWords,
            cancellationToken: token), side, offset, direction, cancellationToken);
    }

    // ViewerFile's Find reads one block at a time, so a file of any size is never read whole.
    private Task<BinaryComparisonMatch?> FindAsync(Func<ViewerFile, long, CancellationToken, Task<ViewerMatch?>> find,
        CompareSide side, long offset, ViewerFindDirection direction, CancellationToken cancellationToken)
    {
        if (!Enum.IsDefined(side))
            throw new ArgumentOutOfRangeException(nameof(side));
        if (!Enum.IsDefined(direction))
            throw new ArgumentOutOfRangeException(nameof(direction));
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        var backward = direction == ViewerFindDirection.Backward;
        var other = side == CompareSide.Left ? CompareSide.Right : CompareSide.Left;
        return Task.Run(async () =>
            await FindOnSideAsync(side, offset).ConfigureAwait(false) ??
            await FindOnSideAsync(other, backward ? long.MaxValue : 0).ConfigureAwait(false), cancellationToken);

        async Task<BinaryComparisonMatch?> FindOnSideAsync(CompareSide searched, long from)
        {
            var (file, length) = searched == CompareSide.Left ? (_left, LeftLength) : (_right, RightLength);
            RequireLength(file, length);
            ViewerMatch? match;
            try
            {
                match = await find(file, Math.Min(from, length), cancellationToken).ConfigureAwait(false);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                throw new ComparisonReadException(file.Path, error);
            }
            // The rows show the lengths the comparison read, so a file that changed since then shows nothing found.
            RequireLength(file, length);
            return match is { } found ? new BinaryComparisonMatch(searched, found.Start, found.End) : null;
        }
    }
}
