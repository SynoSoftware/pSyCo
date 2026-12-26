using System.Buffers.Binary;
using System.Reflection;
using SharpCompress.Archives;
using SharpCompress.Common;
using SharpCompress.Common.Rar;
using SharpCompress.Factories;
using SharpCompress.Readers;

namespace Syno.Files;

/// <summary>7z, RAR, and the ZIP archives that .NET cannot read, through SharpCompress (ADR 0004).</summary>
/// <remarks>
/// Measured on SharpCompress 0.50.12 (plan, Stage 6): it checks RAR CRCs itself, but not ZIP or 7z CRCs, so this module
/// gives copy out the stored CRC of ZIP and 7z files. RAR5 stores a transformed CRC for an encrypted file, which only
/// SharpCompress can check. A RAR folder entry has no CRC, and asking it for one throws.
/// </remarks>
internal sealed class SharpCompressFormat(ArchiveFormat format, IArchiveFactory factory) : IArchiveFormat
{
    internal static SharpCompressFormat SevenZip { get; } = new(ArchiveFormat.SevenZip, new SevenZipFactory());
    internal static SharpCompressFormat Rar { get; } = new(ArchiveFormat.Rar, new RarFactory());
    internal static SharpCompressFormat Zip { get; } = new(ArchiveFormat.Zip, new ZipFactory());

    public ArchiveFormat Format => format;

    public bool Recognizes(Stream archive)
    {
        try
        {
            return factory.IsArchive(archive, Options(null));
        }
        catch (Exception error) when (IsDamage(error))
        {
            return false;
        }
    }

    public ArchiveRead Read(Stream archive, string? password, bool withData, ArchiveVisitor visitor, CancellationToken token)
    {
        try
        {
            using var opened = factory.OpenArchive(archive, Options(password));
            return withData ? Extract(opened, visitor, token) : List(opened, password, visitor, token);
        }
        catch (CryptographicException)
        {
            return password is null ? new ArchiveRead.NeedsPassword() : new ArchiveRead.WrongPassword();
        }
        catch (Exception error) when (IsDamage(error))
        {
            return new ArchiveRead.Incomplete(error);
        }
    }

    /// <summary>Reads a ZIP without its central directory, from the local header before each entry.</summary>
    /// <param name="missing">Why the central directory could not be read; the result is never Completed.</param>
    internal static ArchiveRead ReadLocalHeaders(Stream archive, string? password, bool withData, ArchiveVisitor visitor,
        Exception missing, CancellationToken token)
    {
        try
        {
            using var reader = ReaderFactory.OpenReader(archive, Options(password));
            while (reader.MoveToNextEntry())
            {
                token.ThrowIfCancellationRequested();
                Zip.Visit(reader.Entry, withData ? reader.OpenEntryStream : null, visitor);
            }
            return new ArchiveRead.Incomplete(missing);
        }
        catch (CryptographicException)
        {
            return password is null ? new ArchiveRead.NeedsPassword() : new ArchiveRead.WrongPassword();
        }
        catch (Exception error) when (IsDamage(error))
        {
            return new ArchiveRead.Incomplete(error);
        }
    }

    /// <summary>A damaged or hostile archive can surface from a decoder as any of these.</summary>
    internal static bool IsDamage(Exception error) => error is SharpCompressException or IOException or InvalidDataException
        or NotSupportedException or ArgumentException or IndexOutOfRangeException or OverflowException or InvalidCastException;

    private static ReaderOptions Options(string? password) => new() { LeaveStreamOpen = true, Password = password };

    /// <summary>Lists from the headers alone, then checks a given password on the smallest encrypted file.</summary>
    private ArchiveRead List(IArchive archive, string? password, ArchiveVisitor visitor, CancellationToken token)
    {
        IArchiveEntry? smallest = null;
        foreach (var entry in archive.Entries)
        {
            token.ThrowIfCancellationRequested();
            if (entry is { IsEncrypted: true, IsDirectory: false } && (smallest is null || entry.Size < smallest.Size))
                smallest = entry;
            visitor(Stored(entry), null);
        }
        if (smallest is null)
            return new ArchiveRead.Completed();
        if (password is null)
            return new ArchiveRead.NeedsPassword();
        return Opens(smallest) ? new ArchiveRead.Completed() : new ArchiveRead.WrongPassword();
    }

    /// <summary>True when the entry decodes with the password and, where this module checks CRCs, matches its CRC.</summary>
    private bool Opens(IArchiveEntry entry)
    {
        try
        {
            using var data = entry.OpenEntryStream();
            using var crc = new Crc32Hasher();
            var buffer = new byte[1 << 16];
            int count;
            while ((count = data.Read(buffer)) > 0)
                crc.Append(buffer.AsSpan(0, count));
            return Stored(entry).Crc is not { } stored || BinaryPrimitives.ReadUInt32BigEndian(crc.Finish()) == stored;
        }
        catch (Exception error) when (IsDamage(error))
        {
            return false;
        }
    }

    /// <summary>Decodes each solid block once, in stored order; a 7z always goes this way.</summary>
    private ArchiveRead Extract(IArchive archive, ArchiveVisitor visitor, CancellationToken token)
    {
        var solid = IsSolid(archive);
        if (solid || archive.Type == ArchiveType.SevenZip)
        {
            using var reader = archive.ExtractAllEntries();
            while (reader.MoveToNextEntry())
            {
                token.ThrowIfCancellationRequested();
                Visit(reader.Entry, reader.OpenEntryStream, visitor, skip: solid, token);
            }
        }
        else
        {
            foreach (var entry in archive.Entries)
            {
                token.ThrowIfCancellationRequested();
                Visit(entry, entry.OpenEntryStream, visitor, skip: false, token);
            }
        }
        return new ArchiveRead.Completed();
    }

    /// <remarks>IsSolid can throw for a 7z whose names are encrypted. Such an archive counts as solid, so Stop can end
    /// the skipped data of a large entry.</remarks>
    private static bool IsSolid(IArchive archive)
    {
        try
        {
            return archive.IsSolid;
        }
        catch (Exception error) when (error is CryptographicException || IsDamage(error))
        {
            return true;
        }
    }

    /// <param name="open">Opens the entry's data; null when only the entry is listed.</param>
    /// <param name="skip">The next entry is reached only by decoding this one, so data the visitor leaves is read here.</param>
    private void Visit(IEntry entry, Func<Stream>? open, ArchiveVisitor visitor, bool skip = false,
        CancellationToken token = default)
    {
        var stored = Stored(entry);
        Stream? data = null;
        try
        {
            visitor(stored, open is not null && stored.Kind == StoredKind.File ? () => data = EntryData.Open(open) : null);
            if (skip && open is not null && stored.Kind == StoredKind.File)
                ArchiveData.Skip(data ??= EntryData.Open(open), token);
        }
        finally
        {
            data?.Dispose();
        }
    }

    private StoredEntry Stored(IEntry entry)
    {
        // A RAR link has no data. Copy out writes it as a TAR link is written, so it needs no rights to create a
        // Windows link and cannot point outside the destination.
        if (entry is RarEntry { IsRedir: true, RedirTargetName: { Length: > 0 } target } rar)
            return new StoredEntry(entry.Key ?? "", StoredKind.Link, 0, Time(entry.LastModifiedTime),
                Link: new StoredLink(target, IsFromRoot(rar)));
        var kind = entry.IsDirectory ? StoredKind.Directory : entry.LinkTarget is not null ? StoredKind.Link : StoredKind.File;
        var isFile = kind == StoredKind.File;
        uint? crc = isFile && format != ArchiveFormat.Rar && entry.Crc != 0 ? (uint)entry.Crc : null;
        return new StoredEntry(entry.Key ?? "", kind, isFile ? Math.Max(entry.Size, 0) : 0, Time(entry.LastModifiedTime), crc);
    }

    // RAR5 names the target of a hard link (type 4) and of a file copy (type 5) from the archive's root, and the target
    // of a symbolic link or junction from the link's own folder. SharpCompress 0.50.12 keeps the type only in its
    // internal FileHeader. If an update moves it, these are null, a hard link becomes a "Link:" text file, and
    // ArchiveChecks fails.
    private static readonly PropertyInfo? RarFileHeader =
        typeof(RarEntry).GetProperty("FileHeader", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly PropertyInfo? RarRedirType = RarFileHeader?.PropertyType.GetProperty("RedirType");

    private static bool IsFromRoot(RarEntry entry) =>
        RarRedirType?.GetValue(RarFileHeader!.GetValue(entry)) is byte type && type is 4 or 5;

    private static DateTimeOffset? Time(DateTime? time)
    {
        if (time is not { } value)
            return null;
        try
        {
            return new DateTimeOffset(value);
        }
        catch (ArgumentOutOfRangeException)
        {
            return null;
        }
    }

    /// <summary>Gives a decoding failure of one entry as <see cref="InvalidDataException"/>, which copy out reports for
    /// that entry alone.</summary>
    private sealed class EntryData(Stream inner) : Stream
    {
        internal static EntryData Open(Func<Stream> open)
        {
            try
            {
                return new EntryData(open());
            }
            catch (Exception error) when (IsDecoderFailure(error))
            {
                throw new InvalidDataException(error.Message, error);
            }
        }

        // A failure of the disk passes unchanged, with its Windows error.
        private static bool IsDecoderFailure(Exception error) => IsDamage(error) && error is not (IOException or InvalidDataException);

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            try
            {
                return inner.Read(buffer);
            }
            catch (Exception error) when (IsDecoderFailure(error))
            {
                throw new InvalidDataException(error.Message, error);
            }
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void Flush() { }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                try
                {
                    inner.Dispose();
                }
                catch (Exception error) when (IsDecoderFailure(error))
                {
                    // Skipping the rest of a damaged entry failed; the next entry reports the damage.
                }
            }
            base.Dispose(disposing);
        }
    }
}
