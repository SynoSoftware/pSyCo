using System.Buffers;

namespace Syno.Files;

public sealed partial class ViewerFile
{
    /// <summary>Finds the first text row at or after a byte position, or the end of the file.</summary>
    public Task<long> TextStartAtOrAfterAsync(long offset, ViewerEncoding? encoding = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        return Task.Run(() => LocateTextAsync(offset, encoding, previous: false, cancellationToken), cancellationToken);
    }

    /// <summary>Finds the row before a known text row start. Use the file length to find the last row.</summary>
    public Task<long> PreviousTextStartAsync(long offset, ViewerEncoding? encoding = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        return Task.Run(() => LocateTextAsync(offset, encoding, previous: true, cancellationToken), cancellationToken);
    }

    private async Task<long> LocateTextAsync(long offset, ViewerEncoding? encoding, bool previous, CancellationToken token)
    {
        var decoder = ViewerFormat.DecodeWith(encoding ?? Format.Encoding);
        var unit = ViewerTextLine.UnitWidth(decoder);
        var reach = ViewerTextLine.Lookahead;
        var bytes = ArrayPool<byte>.Shared.Rent(previous ? reach : 2 * reach);
        try
        {
            var first = GetTextStart(encoding);
            for (var attempt = 0; attempt < 2; attempt++)
            {
                var length = Length;
                var position = Math.Clamp(offset, Math.Min(first, length), length);
                var start = Math.Max(first, position - reach + unit - 1);
                start -= (start - first) % unit;
                var at = (int)Math.Max(0, position - start);
                var capacity = at + (previous ? 0 : reach);
                var count = await ReadCoreAsync(start, bytes.AsMemory(0, capacity), token).ConfigureAwait(false);
                if (at > count)
                    continue;
                var result = ViewerTextLine.Locate(bytes.AsSpan(0, count), at, start == first,
                    count >= Length - start, previous, decoder);
                token.ThrowIfCancellationRequested();
                return Math.Min(start + result, Length);
            }
            return Math.Min(first, Length);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(bytes);
        }
    }
}
