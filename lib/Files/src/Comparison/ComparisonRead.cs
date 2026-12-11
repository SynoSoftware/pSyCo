using System.Runtime.Versioning;

namespace Syno.Files;

public sealed class ComparisonReadException(string path, Exception cause) : IOException(cause.Message, cause)
{
    public string Path { get; } = path;
}

[SupportedOSPlatform("windows")]
internal static class ComparisonRead
{
    internal static async Task ReadAsync(ViewerFile file, long offset, Memory<byte> bytes, CancellationToken token, bool scan = false)
    {
        if (bytes.IsEmpty)
            return;
        try
        {
            var count = await (scan ? file.ReadScanAsync(offset, bytes, token) : file.ReadAsync(offset, bytes, token))
                .ConfigureAwait(false);
            if (count != bytes.Length)
                throw Shortened();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw new ComparisonReadException(file.Path, error);
        }
    }

    internal static void RequireLength(ViewerFile file, long length)
    {
        if (file.Length != length)
            throw new ComparisonReadException(file.Path, Shortened());
    }

    private static EndOfStreamException Shortened() => new("The file became shorter during comparison.");
}
