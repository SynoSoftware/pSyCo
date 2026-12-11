namespace Syno.Files;

public abstract record ViewerCopy
{
    private ViewerCopy() { }

    public sealed record Ready(string Text) : ViewerCopy;
    public sealed record TooLarge : ViewerCopy;
    public sealed record FileChanged : ViewerCopy;
}

public sealed partial class ViewerFile
{
    public const int MaxCopyCharacters = 32 * 1024 * 1024;

    /// <summary>Prepares a whole file for copy, using displayed rows when the mode is Hex.</summary>
    public Task<ViewerCopy> ReadCopyAsync(ViewerMode mode, ViewerEncoding? encoding = null,
        CancellationToken cancellationToken = default) =>
        Task.Run(() => CopyCoreAsync(mode, null, encoding, cancellationToken), cancellationToken);

    /// <summary>Prepares a byte range for copy, using hex pairs when the mode is Hex.</summary>
    /// <remarks>Pass character boundaries in Text mode and exclude the byte at end.</remarks>
    public Task<ViewerCopy> ReadCopyAsync(ViewerMode mode, long start, long end, ViewerEncoding? encoding = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(start);
        ArgumentOutOfRangeException.ThrowIfLessThan(end, start);
        return Task.Run(() => CopyCoreAsync(mode, (start, end), encoding, cancellationToken), cancellationToken);
    }

    private async Task<ViewerCopy> CopyCoreAsync(ViewerMode mode, (long Start, long End)? selection,
        ViewerEncoding? encoding, CancellationToken cancellationToken)
    {
        using var request = BeginRead(cancellationToken);
        var token = request.Token;
        token.ThrowIfCancellationRequested();
        var length = Length;
        var (start, end) = selection ?? (0, length);
        if (end > length)
            return new ViewerCopy.FileChanged();
        if (mode == ViewerMode.Text)
            start = Math.Max(start, GetTextStart(encoding));
        if (end <= start)
            return new ViewerCopy.Ready(string.Empty);
        if (end - start > MaxCopyCharacters)
            return new ViewerCopy.TooLarge();

        var count = (int)(end - start);
        var rows = (count - 1) / ViewerHexRow.Width + 1;
        var characters = mode switch
        {
            ViewerMode.Text => count,
            ViewerMode.Hex when selection is null => count + rows * (ViewerHexRow.PrefixWidth(length) + 2) - 2,
            ViewerMode.Hex => 3 * count - 1,
            _ => throw new ArgumentOutOfRangeException(nameof(mode)),
        };
        if (characters > MaxCopyCharacters)
            return new ViewerCopy.TooLarge();

        var bytes = GC.AllocateUninitializedArray<byte>(count);
        for (var at = 0; at < count; at += BlockSize)
        {
            var size = Math.Min(BlockSize, count - at);
            if (await ReadBlocksAsync(start + at, bytes.AsMemory(at, size), token).ConfigureAwait(false) != size)
                return new ViewerCopy.FileChanged();
        }

        var text = mode == ViewerMode.Text
            ? ViewerEncodings.Resolve(encoding ?? Format.Encoding).GetString(bytes, token)
            : string.Create(characters, (bytes, length, dump: selection is null, token), static (output, state) =>
                WriteHexCopy(output, state.bytes, state.length, state.dump, state.token));
        token.ThrowIfCancellationRequested();
        return new ViewerCopy.Ready(text);
    }

    private static void WriteHexCopy(Span<char> output, ReadOnlySpan<byte> bytes, long length, bool dump, CancellationToken token)
    {
        for (var block = 0; block < bytes.Length; block += BlockSize)
        {
            token.ThrowIfCancellationRequested();
            var end = Math.Min(block + BlockSize, bytes.Length);
            if (dump)
            {
                for (var at = block; at < end; at += ViewerHexRow.Width)
                {
                    var count = Math.Min(ViewerHexRow.Width, end - at);
                    var width = ViewerHexRow.PrefixWidth(length) + count;
                    if (at != 0)
                    {
                        "\r\n".AsSpan().CopyTo(output);
                        output = output[2..];
                    }
                    ViewerHexRow.Write(output[..width], length, at, bytes.Slice(at, count));
                    output = output[width..];
                }
            }
            else
            {
                for (var at = block; at < end; at++)
                {
                    if (at != 0)
                    {
                        output[0] = ' ';
                        output = output[1..];
                    }
                    ViewerHexRow.WritePair(output, bytes[at]);
                    output = output[2..];
                }
            }
        }
    }
}
