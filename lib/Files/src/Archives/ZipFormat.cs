using System.IO.Compression;
using SharpCompress.Common;
using SharpCompress.Factories;
using SharpCompress.Readers;

namespace Syno.Files;

/// <summary>ZIP: .NET reads it, and SharpCompress reads a ZIP that .NET cannot.</summary>
/// <remarks>
/// .NET read a 320 MB ZIP of 2,000 files in 1.6 s, and SharpCompress 0.50.12 in 7.0 s (measured 2026-12-06). .NET
/// cannot read an encrypted entry, or a method other than Stored, Deflate and Deflate64. Such an archive goes to
/// SharpCompress as a whole, so each archive has one reader. Choosing reads the central directory once more, which
/// took 11 ms for 2,000 entries.
/// </remarks>
internal sealed class ZipFormat : IArchiveFormat
{
    internal static ZipFormat Instance { get; } = new();

    public ArchiveFormat Format => ArchiveFormat.Zip;

    public bool Recognizes(Stream archive) => SharpCompressFormat.Zip.Recognizes(archive);

    public ArchiveRead Read(Stream archive, string? password, bool withData, ArchiveVisitor visitor, CancellationToken token)
    {
        var sharpCompress = NeedsSharpCompress(archive);
        archive.Position = 0;
        if (sharpCompress)
            return SharpCompressFormat.Zip.Read(archive, password, withData, visitor, token);

        ZipArchive? zip = null;
        IReadOnlyList<ZipArchiveEntry> entries;
        try
        {
            zip = new ZipArchive(archive, ZipArchiveMode.Read, leaveOpen: true);
            // .NET reads the central directory here, not in the constructor.
            entries = zip.Entries;
        }
        catch (InvalidDataException error)
        {
            zip?.Dispose();
            // A ZIP without a readable central directory still has a local header before each entry it holds.
            archive.Position = 0;
            return SharpCompressFormat.ReadLocalHeaders(archive, password, withData, visitor, error, token);
        }
        using (zip)
        {
            foreach (var entry in entries)
            {
                token.ThrowIfCancellationRequested();
                // A Unix link is a file whose data is the target, and Total Commander 11.58 writes it so (plan, Stage 6).
                var kind = entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\') ? StoredKind.Directory : StoredKind.File;
                var isFile = kind == StoredKind.File;
                Stream? data = null;
                try
                {
                    visitor(new StoredEntry(entry.FullName, kind, isFile ? entry.Length : 0, entry.LastWriteTime,
                        isFile && entry.Crc32 != 0 ? entry.Crc32 : null), withData && isFile ? () => data = entry.Open() : null);
                }
                finally
                {
                    data?.Dispose();
                }
            }
        }
        return new ArchiveRead.Completed();
    }

    /// <summary>True when an entry is encrypted or uses a method that .NET cannot decode.</summary>
    /// <remarks>A central directory that SharpCompress cannot read is left to .NET, which reports what it finds.</remarks>
    private static bool NeedsSharpCompress(Stream archive)
    {
        try
        {
            archive.Position = 0;
            using var zip = new ZipFactory().OpenArchive(archive, new ReaderOptions { LeaveStreamOpen = true });
            return zip.Entries.Any(static entry => entry.IsEncrypted ||
                !entry.IsDirectory && entry.CompressionType is not (CompressionType.None or CompressionType.Deflate or CompressionType.Deflate64));
        }
        catch (Exception error) when (SharpCompressFormat.IsDamage(error))
        {
            return false;
        }
    }
}
