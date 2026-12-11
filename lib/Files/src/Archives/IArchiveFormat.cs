using System.Buffers;

namespace Syno.Files;

public enum ArchiveFormat
{
    Tar,
    TarGzip,
    Zip,
    SevenZip,
    // Read only: nothing but WinRAR may create RAR archives.
    Rar
}

internal enum StoredKind
{
    File,
    Directory,
    Link,
    // Listed so the person sees it; taking it out reports it as unsupported.
    Unsupported
}

/// <summary>One entry as the archive stores it, before its path is mapped to a safe Windows path.</summary>
/// <param name="Crc">The CRC32 of the file's data, when the archive stores one; copy out checks it.</param>
/// <param name="Link">The target of a link whose copy out was checked against Total Commander; null for other links,
/// which copy out reports.</param>
internal readonly record struct StoredEntry(string Path, StoredKind Kind, long Size, DateTimeOffset? Modified, uint? Crc = null,
    StoredLink? Link = null);

/// <param name="Target">The target as stored.</param>
/// <param name="FromRoot">True for a TAR or RAR hard link and a RAR file copy, whose target is a path from the archive's
/// root. A symbolic link's target is relative to the link's own folder.</param>
internal readonly record struct StoredLink(string Target, bool FromRoot);

internal abstract record ArchiveRead
{
    private ArchiveRead() { }

    internal sealed record Completed : ArchiveRead;
    internal sealed record NeedsPassword : ArchiveRead;
    internal sealed record WrongPassword : ArchiveRead;
    /// <summary>Reading stopped at damage or a read failure; the visitor has seen every entry before it.</summary>
    internal sealed record Incomplete(Exception Error) : ArchiveRead;
}

/// <param name="data">Opens a file's data; valid only during the call. Null for other kinds.</param>
internal delegate void ArchiveVisitor(StoredEntry entry, Func<Stream>? data);

/// <summary>A format module. Each archive format is one adapter at this seam.</summary>
internal interface IArchiveFormat
{
    ArchiveFormat Format { get; }

    /// <summary>Checks the content, not the extension. Reads from the stream's current position.</summary>
    bool Recognizes(Stream archive);

    /// <summary>Makes one forward pass in stored order. An exception from the visitor ends the pass and propagates.</summary>
    /// <param name="withData">False lists the entries only: the visitor gets no data, and a module may read headers
    /// alone. Listing checks a given password on the smallest encrypted file.</param>
    ArchiveRead Read(Stream archive, string? password, bool withData, ArchiveVisitor visitor, CancellationToken token);
}

internal static class ArchiveData
{
    /// <summary>Reads the rest of an entry's data, checking <paramref name="token"/> between blocks.</summary>
    /// <remarks>Inside gzip or a solid block the next entry is reached only by decoding this one. The libraries skip it
    /// in one call that Stop cannot end, so a module reads it here instead, and Stop ends a large entry.</remarks>
    internal static void Skip(Stream data, CancellationToken token)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(1 << 16);
        try
        {
            do
                token.ThrowIfCancellationRequested();
            while (data.Read(buffer) > 0);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }
}
