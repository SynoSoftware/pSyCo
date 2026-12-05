using System.Buffers;

namespace Syno.Files;

public enum ViewerFindDirection { Forward, Backward }

/// <summary>The exact half-open byte range of a Viewer Find result.</summary>
public readonly record struct ViewerMatch(long Start, long End);

public sealed partial class ViewerFile
{
    /// <summary>Finds a byte pattern starting at or after the offset, or strictly before it when searching backward.</summary>
    public Task<ViewerMatch?> FindHexAsync(ViewerHexPattern pattern, long offset, ViewerFindDirection direction,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(pattern);
        ValidateFind(offset, direction);
        return Task.Run(() => FindCoreAsync(new HexFind(pattern.Bytes), offset, direction, cancellationToken), cancellationToken);
    }

    private static void ValidateFind(long offset, ViewerFindDirection direction)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        if (direction is not (ViewerFindDirection.Forward or ViewerFindDirection.Backward))
            throw new ArgumentOutOfRangeException(nameof(direction));
    }

    private async Task<ViewerMatch?> FindCoreAsync(FindPattern pattern, long offset,
        ViewerFindDirection direction, CancellationToken cancellationToken)
    {
        using var request = BeginRead(cancellationToken);
        var token = request.Token;
        var backward = direction == ViewerFindDirection.Backward;
        var bytes = ArrayPool<byte>.Shared.Rent(BlockSize + pattern.Before + pattern.After + pattern.UnitWidth - 1);
        try
        {
            var cursor = offset;
            while (true)
            {
                token.ThrowIfCancellationRequested();
                var length = Length;
                var limit = Math.Max(pattern.Start, length - pattern.MinimumBytes + 1);
                var end = backward ? Math.Min(cursor, limit) : cursor + Math.Min(BlockSize, limit - cursor);
                var start = backward ? Math.Max(pattern.Start, end - BlockSize) : Math.Max(pattern.Start, cursor);
                if (start >= end)
                    return null;

                var origin = Math.Max(pattern.Start, start - pattern.Before);
                origin -= (origin - pattern.Start) % pattern.UnitWidth;
                // Extend the range of possible starts to include the match and its word boundaries.
                var reach = end + Math.Min(pattern.After, length - end);
                var count = await ReadBlocksAsync(origin, bytes.AsMemory(0, (int)(reach - origin)), token)
                    .ConfigureAwait(false);
                var from = (int)(start - origin);
                var to = Math.Min(count, (int)(end - origin));
                var match = from < to ? pattern.Match(bytes.AsSpan(0, count), from, to, backward, origin == pattern.Start) : null;
                token.ThrowIfCancellationRequested();
                if (match is { } found)
                    return new(origin + found.Start, origin + found.End);
                cursor = backward ? start : end;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(bytes);
        }
    }

    private abstract class FindPattern(int start, int before, int after, int unitWidth, int minimumBytes)
    {
        public int Start { get; } = start;
        public int Before { get; } = before;
        public int After { get; } = after;
        public int UnitWidth { get; } = unitWidth;
        public int MinimumBytes { get; } = minimumBytes;

        public abstract ViewerMatch? Match(ReadOnlySpan<byte> window, int from, int to, bool backward, bool atStart);
    }

    private sealed class HexFind(ReadOnlyMemory<byte> bytes) : FindPattern(0, 0, bytes.Length - 1, 1, bytes.Length)
    {
        public override ViewerMatch? Match(ReadOnlySpan<byte> window, int from, int to, bool backward, bool atStart)
        {
            var data = window[from..Math.Min(window.Length, to + After)];
            var match = backward ? data.LastIndexOf(bytes.Span) : data.IndexOf(bytes.Span);
            return match < 0 ? null : new(from + match, from + match + bytes.Length);
        }
    }
}
