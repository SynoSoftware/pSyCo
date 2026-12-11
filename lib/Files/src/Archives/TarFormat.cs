using System.Formats.Tar;
using System.IO.Compression;

namespace Syno.Files;

/// <summary>TAR, and TAR inside gzip (TGZ), through .NET's <see cref="TarReader"/>.</summary>
internal sealed class TarFormat(bool gzip) : IArchiveFormat
{
    private const int BlockSize = 512;
    private const int ChecksumOffset = 148;
    private const int ChecksumLength = 8;

    internal static TarFormat Plain { get; } = new(gzip: false);
    internal static TarFormat Gzip { get; } = new(gzip: true);

    public ArchiveFormat Format => gzip ? ArchiveFormat.TarGzip : ArchiveFormat.Tar;

    public bool Recognizes(Stream archive)
    {
        Span<byte> header = stackalloc byte[BlockSize];
        try
        {
            if (!gzip)
                return archive.ReadAtLeast(header, BlockSize, throwOnEndOfStream: false) == BlockSize && HasValidChecksum(header);

            using var unpacked = new GZipStream(archive, CompressionMode.Decompress, leaveOpen: true);
            return unpacked.ReadAtLeast(header, BlockSize, throwOnEndOfStream: false) == BlockSize && HasValidChecksum(header);
        }
        catch (InvalidDataException)
        {
            return false;
        }
    }

    public ArchiveRead Read(Stream archive, string? password, bool withData, ArchiveVisitor visitor, CancellationToken token)
    {
        using var unpacked = gzip ? new GZipStream(archive, CompressionMode.Decompress, leaveOpen: true) : null;
        using var reader = new TarReader(unpacked ?? archive, leaveOpen: true);
        while (true)
        {
            token.ThrowIfCancellationRequested();
            TarEntry? entry;
            try
            {
                entry = reader.GetNextEntry(copyData: false);
            }
            catch (Exception error) when (error is InvalidDataException or IOException or FormatException)
            {
                return new ArchiveRead.Incomplete(error);
            }
            if (entry is null)
                return withData && unpacked is not null ? ReadToChecksum(unpacked, token) : new ArchiveRead.Completed();

            StoredKind? kind = entry.EntryType switch
            {
                TarEntryType.RegularFile or TarEntryType.V7RegularFile or TarEntryType.ContiguousFile => StoredKind.File,
                TarEntryType.Directory => StoredKind.Directory,
                TarEntryType.SymbolicLink or TarEntryType.HardLink => StoredKind.Link,
                TarEntryType.GlobalExtendedAttributes => null,
                _ => StoredKind.Unsupported
            };
            if (kind is not { } stored)
                continue;
            var data = withData && stored == StoredKind.File ? entry.DataStream : null;
            var link = stored == StoredKind.Link ? new StoredLink(entry.LinkName, entry.EntryType == TarEntryType.HardLink) : (StoredLink?)null;
            visitor(new StoredEntry(entry.Name, stored, stored is StoredKind.File or StoredKind.Unsupported ? entry.Length : 0,
                entry.ModificationTime, Link: link), data is null ? null : () => data);
            if (unpacked is null || entry.DataStream is not { } rest)
                continue;
            try
            {
                ArchiveData.Skip(rest, token);
            }
            catch (Exception error) when (error is InvalidDataException or IOException)
            {
                return new ArchiveRead.Incomplete(error);
            }
        }
    }

    /// <summary>Reads the gzip stream past the TAR's end, so gzip checks its checksum of all the data, which it stores last.</summary>
    private static ArchiveRead ReadToChecksum(Stream unpacked, CancellationToken token)
    {
        try
        {
            ArchiveData.Skip(unpacked, token);
            return new ArchiveRead.Completed();
        }
        catch (Exception error) when (error is InvalidDataException or IOException)
        {
            return new ArchiveRead.Incomplete(error);
        }
    }

    // POSIX: the checksum field holds the octal sum of the header's bytes, with the field itself counted as spaces.
    // Old writers summed signed bytes, so either sum is accepted.
    private static bool HasValidChecksum(ReadOnlySpan<byte> header)
    {
        long stored = 0;
        var digits = 0;
        foreach (var value in header.Slice(ChecksumOffset, ChecksumLength))
        {
            if (value is (byte)' ' or 0)
            {
                if (digits > 0)
                    break;
                continue;
            }
            if (value is < (byte)'0' or > (byte)'7')
                return false;
            stored = stored * 8 + (value - '0');
            digits++;
        }
        if (digits == 0)
            return false;

        long unsignedSum = 0;
        long signedSum = 0;
        for (var index = 0; index < header.Length; index++)
        {
            var value = index is >= ChecksumOffset and < ChecksumOffset + ChecksumLength ? (byte)' ' : header[index];
            unsignedSum += value;
            signedSum += (sbyte)value;
        }
        return stored == unsignedSum || stored == signedSum;
    }
}
