using System.Buffers;

namespace Syno.Files;

public sealed partial class ViewerFile
{
    public const int MaxPageRows = 256;

    public int GetTextStart(ViewerEncoding? encoding = null) =>
        (encoding ?? Format.Encoding) == Format.Encoding ? Format.TextStart : 0;

    /// <summary>Reads from the text start or an exact line offset returned by this file.</summary>
    /// <remarks>Continue from the last line's End using the same encoding. A page may be short.</remarks>
    public Task<IReadOnlyList<ViewerTextLine>> ReadTextPageAsync(long offset, int rows, ViewerEncoding? encoding = null,
        CancellationToken cancellationToken = default)
    {
        ValidatePage(offset, rows);
        return Task.Run<IReadOnlyList<ViewerTextLine>>(async () =>
        {
            var start = Math.Max(offset, GetTextStart(encoding));
            var decoder = ViewerFormat.DecodeWith(encoding ?? Format.Encoding);
            var remainingInBlock = BlockSize - (int)(start % BlockSize);
            var capacity = Math.Max(remainingInBlock, ViewerTextLine.Lookahead);
            var bytes = ArrayPool<byte>.Shared.Rent(capacity);
            try
            {
                var count = await ReadCoreAsync(start, bytes.AsMemory(0, capacity), cancellationToken).ConfigureAwait(false);
                var atEnd = count >= Length - start;
                List<ViewerTextLine> lines = [];
                var at = 0;
                while (at < count && lines.Count < rows)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var piece = ViewerTextLine.Read(bytes.AsSpan(at, count - at), atEnd, start + at, decoder);
                    if (piece is not { } line)
                        break;
                    lines.Add(line);
                    at = (int)(line.End - start);
                }
                cancellationToken.ThrowIfCancellationRequested();
                return lines;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(bytes);
            }
        }, cancellationToken);
    }

    /// <summary>Reads hex rows starting at the 16-byte boundary at or before the offset.</summary>
    public Task<IReadOnlyList<ViewerHexRow>> ReadHexPageAsync(long offset, int rows,
        CancellationToken cancellationToken = default)
    {
        ValidatePage(offset, rows);
        var start = offset - offset % ViewerHexRow.Width;
        return Task.Run<IReadOnlyList<ViewerHexRow>>(async () =>
        {
            var capacity = rows * ViewerHexRow.Width;
            var bytes = ArrayPool<byte>.Shared.Rent(capacity);
            try
            {
                var length = Length;
                var count = await ReadCoreAsync(start, bytes.AsMemory(0, capacity), cancellationToken).ConfigureAwait(false);
                List<ViewerHexRow> lines = [];
                for (var at = 0; at < count; at += ViewerHexRow.Width)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var size = Math.Min(ViewerHexRow.Width, count - at);
                    lines.Add(ViewerHexRow.Create(length, start + at, bytes.AsSpan(at, size)));
                }
                cancellationToken.ThrowIfCancellationRequested();
                return lines;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(bytes);
            }
        }, cancellationToken);
    }

    private static void ValidatePage(long offset, int rows)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        ArgumentOutOfRangeException.ThrowIfLessThan(rows, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(rows, MaxPageRows);
    }
}
