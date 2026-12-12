using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Syno.Files;

public abstract record ArchiveOpening
{
    private ArchiveOpening() { }

    public sealed record Opened(OpenedArchive Archive) : ArchiveOpening;
    public sealed record NeedsPassword : ArchiveOpening;
    public sealed record WrongPassword : ArchiveOpening;
    public sealed record NotArchive : ArchiveOpening;
    public sealed record Failed(Exception Error) : ArchiveOpening;
    /// <summary>The archive lies inside <paramref name="Limit"/> archives already, the most that one opens inside another.</summary>
    public sealed record TooDeep(int Limit) : ArchiveOpening;
    /// <summary>The view folder's drive has <paramref name="Free"/> bytes free, too few for the copy of an archive inside
    /// another, which needs <paramref name="Needed"/>.</summary>
    public sealed record NoSpace(long Needed, long Free) : ArchiveOpening;
}

/// <summary>Opens archives as folders, choosing the format module from the file's content.</summary>
public sealed class Archives
{
    // Formats with a signature come first. TGZ comes before TAR: a gzip header never passes the TAR header check.
    private static readonly IArchiveFormat[] Formats =
        [ZipFormat.Instance, SharpCompressFormat.SevenZip, SharpCompressFormat.Rar, TarFormat.Gzip, TarFormat.Plain];

    /// <summary>Reads the archive's catalog on a worker. A password is held in memory only, by the opened archive.</summary>
    public Task<ArchiveOpening> OpenAsync(string path, string? password = null, CancellationToken cancellationToken = default) =>
        Task.Run(() => Open(path, password, cancellationToken), cancellationToken);

    internal static ArchiveOpening Open(string path, string? password, CancellationToken token)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
                bufferSize: 1 << 16, FileOptions.SequentialScan);
            if (Recognize(stream) is not { } format)
                return new ArchiveOpening.NotArchive();

            stream.Position = 0;
            var catalog = new ArchiveCatalog();
            ArchiveRead read;
            try
            {
                read = format.Read(stream, password, withData: false, (entry, _) => catalog.Add(entry), token);
            }
            catch (InvalidDataException limit)
            {
                read = new ArchiveRead.Incomplete(limit);
            }
            return read switch
            {
                ArchiveRead.NeedsPassword => new ArchiveOpening.NeedsPassword(),
                ArchiveRead.WrongPassword => new ArchiveOpening.WrongPassword(),
                _ => new ArchiveOpening.Opened(new OpenedArchive(path, format, catalog, password,
                    (read as ArchiveRead.Incomplete)?.Error))
            };
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return new ArchiveOpening.Failed(error);
        }
    }

    private static IArchiveFormat? Recognize(Stream stream)
    {
        foreach (var format in Formats)
        {
            stream.Position = 0;
            if (format.Recognizes(stream))
                return format;
        }
        return null;
    }
}

/// <summary>One archive file written for the viewer, in a folder of its own. Remove it when the viewer closes.</summary>
public sealed class ViewCopy
{
    private readonly string _folder;

    internal ViewCopy(string folder, ExtractReport report)
    {
        _folder = folder;
        Report = report;
        File = report.Items is [{ Outcome: ExtractOutcome.Written written }] ? System.IO.Path.Join(folder, written.Name) : null;
    }

    /// <summary>The written file; null when it was not written, and <see cref="Report"/> says why.</summary>
    public string? File { get; }
    public ExtractReport Report { get; }

    /// <remarks>A copy that another program still holds open stays until the view folder is emptied at start.</remarks>
    public void Remove() => Delete(_folder);

    internal static void Delete(string folder)
    {
        try
        {
            Directory.Delete(folder, recursive: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // Emptying the view folder at start removes it.
        }
    }
}

/// <summary>An archive's catalog and the password it was opened with.</summary>
/// <remarks>The password lives only in this object; dropping the object drops it.</remarks>
public sealed class OpenedArchive
{
    /// <summary>How many archives deep one archive opens inside others. Each level is a copy of the whole inner archive,
    /// and a path written by hand could otherwise name an archive that holds itself without end.</summary>
    public const int NestingLimit = 8;

    private readonly IArchiveFormat _format;
    private readonly ArchiveCatalog _catalog;
    private readonly string? _password;
    // The copy that holds this archive's bytes when it lies inside another; null for an archive on disk.
    private readonly InnerCopy? _copy;
    // The hold the copy comes with from its open, until the opener takes it.
    private IDisposable? _opening;

    internal OpenedArchive(string path, IArchiveFormat format, ArchiveCatalog catalog, string? password, Exception? failure)
    {
        Path = path;
        FilePath = path;
        _format = format;
        _catalog = catalog;
        _password = password;
        Failure = failure;
    }

    private OpenedArchive(OpenedArchive read, string path, OpenedArchive outer, InnerCopy copy)
        : this(path, read._format, read._catalog, read._password, read.Failure)
    {
        FilePath = read.FilePath;
        Outer = outer;
        _copy = copy;
        _opening = copy.Opening;
    }

    /// <summary>Where the person sees the archive: its file, or for an archive inside another, the outer archive's path
    /// and the stored path, such as C:\a.zip\docs\b.tar. Listings and copy-out reports name entries below it.</summary>
    public string Path { get; }

    /// <summary>The file whose bytes are read: <see cref="Path"/>, or the copy in the view folder of an archive inside another.</summary>
    internal string FilePath { get; }

    /// <summary>The archive this one is stored in; null for an archive on disk.</summary>
    public OpenedArchive? Outer { get; }

    /// <summary>How many archives this one lies inside: 0 for an archive on disk.</summary>
    public int Depth => Outer is null ? 0 : Outer.Depth + 1;

    /// <summary>The archive file on disk where <see cref="Path"/> starts.</summary>
    public string DiskPath => Outer?.DiskPath ?? Path;

    public ArchiveFormat Format => _format.Format;
    /// <summary>Why reading stopped before the end. Every entry read before it is listed.</summary>
    public Exception? Failure { get; }
    public int Count => _catalog.Count;
    /// <summary>Stored paths that were changed to keep them inside the archive folder and valid on Windows.</summary>
    public IReadOnlyList<RenamedEntry> RenamedEntries => _catalog.Renamed;

    /// <summary>Keeps the copy of an archive inside another until the result is disposed; a listing of the archive keeps
    /// it as well. The copy is removed when the last holder lets it go. For an archive on disk it keeps nothing.</summary>
    public IDisposable Keep() => _copy?.Keep() ?? NoHold.Instance;

    /// <summary>Takes the hold that an archive inside another comes with from <see cref="OpenInnerAsync"/> or
    /// <see cref="ReopenAsync"/>, so its copy is never without a holder. Dispose it once a listing or another holder keeps
    /// the archive, or when the archive is given up, also on a stop or a failure. A second call, and an archive on disk,
    /// give a hold that keeps nothing.</summary>
    public IDisposable TakeOpening() => Interlocked.Exchange(ref _opening, null) ?? NoHold.Instance;

    /// <summary>Lists one folder inside the archive, such as "" for its root or "docs\2024".</summary>
    /// <remarks>The listing asks for a new listing when the archive file on disk changes; <see cref="ReopenAsync"/> reads
    /// it again. It keeps the copy of an archive inside another until it is disposed.</remarks>
    public Task<FolderListing> ListAsync(string folder, CancellationToken cancellationToken = default) =>
        Task.Run(() => List(folder, cancellationToken), cancellationToken);

    /// <summary>Reads the archive again with the password it was opened with. An archive inside another is written out
    /// again from its outer archive, read again first.</summary>
    [SupportedOSPlatform("windows")]
    public Task<ArchiveOpening> ReopenAsync(CancellationToken cancellationToken = default) =>
        Task.Run(() => Reopen(cancellationToken), cancellationToken);

    [SupportedOSPlatform("windows")]
    private ArchiveOpening Reopen(CancellationToken token)
    {
        if (Outer is null || _copy is null)
            return Archives.Open(Path, _password, token);
        var reopened = Outer.Reopen(token);
        if (reopened is not ArchiveOpening.Opened { Archive: var outer })
            return reopened;
        using (outer.TakeOpening())
            return outer.OpenInner(Path[(Outer.Path.Length + 1)..], _copy.ViewFolder, _password, progress: null, token);
    }

    /// <returns>The stored file on the way to <paramref name="inner"/> or at it, such as "docs\b.zip" for "docs\b.zip\x";
    /// null when every part of the path is a folder of the archive, or the archive lacks a part.</returns>
    public string? FindFileOnPath(string inner)
    {
        var path = inner.Trim('\\');
        for (var start = 0; start < path.Length; )
        {
            var end = path.IndexOf('\\', start);
            if (end < 0)
                end = path.Length;
            var entry = _catalog.Find(start == 0 ? string.Empty : path[..(start - 1)], path[start..end]);
            if (entry is null)
                return null;
            if (!entry.Value.IsDirectory)
                return path[..end];
            start = end + 1;
        }
        return null;
    }

    /// <returns>The deepest folder of the archive at or above <paramref name="inner"/>, such as "docs" for "docs\gone\x";
    /// "" for the root.</returns>
    public string NearestFolder(string inner)
    {
        var path = inner.Trim('\\');
        while (path.Length > 0 && !_catalog.HasFolder(path))
            path = path.LastIndexOf('\\') is var split and >= 0 ? path[..split] : string.Empty;
        return path;
    }

    /// <summary>Opens the archive stored at <paramref name="entry"/> inside this one, such as "docs\b.zip": writes it once
    /// into a folder of its own below <paramref name="viewFolder"/> and reads its catalog there.</summary>
    /// <remarks>The opened archive comes held: take that hold with <see cref="TakeOpening"/>. Its copy is removed when the
    /// last holder lets it go. The opened archive keeps this one, so the levels above it stay readable. A stop or a
    /// failure removes the copy.</remarks>
    /// <param name="progress">Receives the bytes written so far, at most every 100 ms.</param>
    [SupportedOSPlatform("windows")]
    public Task<ArchiveOpening> OpenInnerAsync(string entry, string viewFolder, string? password = null,
        IProgress<long>? progress = null, CancellationToken cancellationToken = default) =>
        Task.Run(() => OpenInner(entry, viewFolder, password, progress, cancellationToken), cancellationToken);

    [SupportedOSPlatform("windows")]
    private ArchiveOpening OpenInner(string entry, string viewFolder, string? password, IProgress<long>? progress,
        CancellationToken token)
    {
        if (Depth >= NestingLimit)
            return new ArchiveOpening.TooDeep(NestingLimit);
        var path = entry.Trim('\\');
        var split = path.LastIndexOf('\\');
        if (_catalog.Find(split < 0 ? string.Empty : path[..split], path[(split + 1)..]) is not { IsDirectory: false } stored)
            return new ArchiveOpening.Failed(new FileNotFoundException($"The archive holds no file \"{path}\".", path));
        var size = stored.Size ?? 0;
        var free = ReadFreeBytes(viewFolder);
        if (size > free)
            return new ArchiveOpening.NoSpace(size, free.Value);

        ViewCopy copy;
        try
        {
            // A format that stores no size gets the free space as its bound.
            copy = ExtractForView(path, viewFolder, progress, token, limit: size > 0 ? size : free);
        }
        catch (SizeExceeded)
        {
            return new ArchiveOpening.Failed(new InvalidDataException("The archive inside holds more data than its stored size."));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return new ArchiveOpening.Failed(error);
        }
        if (copy.File is not { } file)
        {
            token.ThrowIfCancellationRequested();
            return new ArchiveOpening.Failed(NotWritten(copy.Report));
        }

        ArchiveOpening opening;
        try
        {
            opening = Archives.Open(file, password, token);
        }
        catch
        {
            copy.Remove();
            throw;
        }
        if (opening is not ArchiveOpening.Opened { Archive: var read })
        {
            copy.Remove();
            return opening;
        }
        return new ArchiveOpening.Opened(new OpenedArchive(read, System.IO.Path.Join(Path, path), this,
            new InnerCopy(copy, viewFolder, Keep())));
    }

    private static Exception NotWritten(ExtractReport report) => report.Items switch
    {
        [{ Outcome: ExtractOutcome.Damaged }] => new InvalidDataException("The archive inside does not match its stored checksum."),
        [{ Outcome: ExtractOutcome.ReadFailed failed }] => failed.Error,
        [{ Outcome: ExtractOutcome.Failed failed }] => Marshal.GetExceptionForHR(unchecked((int)0x80070000 | failed.WindowsError))
            ?? new IOException("The archive inside could not be written."),
        _ => report.Failure ?? new IOException("The archive inside could not be written.")
    };

    /// <returns>The bytes the person may still write on the drive of <paramref name="folder"/>; null when Windows does not say.</returns>
    private static long? ReadFreeBytes(string folder)
    {
        try
        {
            return new DriveInfo(folder).AvailableFreeSpace;
        }
        catch (Exception error) when (error is ArgumentException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Copies the named entries of an archive folder, and everything under the named folders, into
    /// <paramref name="destination"/>. Runs on the calling worker.</summary>
    /// <exception cref="IOException">The archive file cannot be opened.</exception>
    [SupportedOSPlatform("windows")]
    /// <remarks>Nobody can be asked here, so a file that needs a question is kept and reported.</remarks>
    internal ExtractReport Extract(string folder, IReadOnlyCollection<string> names, EntryHandle destination,
        ExistingFiles policy, OperationWork? work, Action<int, long>? progress, CancellationToken stop)
    {
        using var extraction = new ArchiveExtraction(destination, policy, work, progress, ask: null);
        Pass(extraction, folder, names, stop);
        return extraction.Report();
    }

    /// <exception cref="IOException">The archive file cannot be opened.</exception>
    [SupportedOSPlatform("windows")]
    internal void Pass(ArchiveExtraction extraction, string folder, IReadOnlyCollection<string> names, CancellationToken stop)
    {
        using var stream = new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
            bufferSize: 1 << 16, FileOptions.SequentialScan);
        extraction.Pass(stream, _format, _password, folder, names, stop);
    }

    /// <summary>Reads every file of the archive and checks it against its stored CRC. Runs on the calling worker.</summary>
    /// <exception cref="IOException">The archive file cannot be opened.</exception>
    [SupportedOSPlatform("windows")]
    internal ArchiveTestReport Test(OperationWork? work, Action<int, long> progress, CancellationToken stop)
    {
        using var stream = new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
            bufferSize: 1 << 16, FileOptions.SequentialScan);
        return ArchiveTest.Run(stream, _format, _password, work, progress, stop);
    }

    /// <summary>Writes one file of the archive into a new folder below <paramref name="viewFolder"/>, under its own name
    /// so the viewer can tell its type.</summary>
    /// <param name="entry">The file's path in the archive, such as "docs\a.txt".</param>
    /// <param name="progress">Receives the bytes written so far, at most every 100 ms.</param>
    /// <param name="cancellationToken">Cancel when the viewer closes. Reading stops within one block, unless the
    /// archive's disk does not answer; then the task removes its folder when the read returns, and nothing needs to
    /// wait for it.</param>
    /// <exception cref="FileNotFoundException">The archive holds no file at <paramref name="entry"/>.</exception>
    /// <exception cref="IOException">The archive file or the view folder cannot be opened.</exception>
    [SupportedOSPlatform("windows")]
    public Task<ViewCopy> ExtractForViewAsync(string entry, string viewFolder, IProgress<long>? progress = null,
        CancellationToken cancellationToken = default) =>
        Task.Run(() => ExtractForView(entry, viewFolder, progress, cancellationToken), cancellationToken);

    /// <param name="limit">The most bytes to write; more ends the copy with <see cref="SizeExceeded"/>.</param>
    [SupportedOSPlatform("windows")]
    private ViewCopy ExtractForView(string entry, string viewFolder, IProgress<long>? progress, CancellationToken token,
        long? limit = null)
    {
        var path = entry.Trim('\\');
        var split = path.LastIndexOf('\\');
        var folder = split < 0 ? "" : path[..split];
        var name = path[(split + 1)..];
        if (_catalog.Find(folder, name) is not { IsDirectory: false })
            throw new FileNotFoundException($"The archive holds no file \"{path}\".", path);

        var copy = Directory.CreateDirectory(System.IO.Path.Join(viewFolder, Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            var report = EntryHandle.OpenParent(copy, EntryAccess.Traverse) switch
            {
                EntryOpen.Opened { Entry: var destination } => ExtractInto(destination),
                EntryOpen.Failed failed => throw new IOException("The view folder cannot be opened.",
                    unchecked((int)0x80070000 | failed.WindowsError)),
                _ => throw new InvalidOperationException()
            };
            var written = new ViewCopy(copy, report);
            if (written.File is null)
                ViewCopy.Delete(copy);
            return written;
        }
        catch
        {
            ViewCopy.Delete(copy);
            throw;
        }

        ExtractReport ExtractInto(EntryHandle destination)
        {
            long written = 0;
            var clock = Stopwatch.StartNew();
            using (destination)
            using (var extraction = new ArchiveExtraction(destination, ExistingFiles.Skip, null,
                progress is null && limit is null ? null : Written, ask: null) { FirstEntryOnly = true })
            {
                Pass(extraction, folder, [name], token);
                return extraction.Report();
            }

            void Written(int files, long bytes)
            {
                written += bytes;
                // A stored size that understates the data would otherwise let one entry fill the drive.
                if (written > limit)
                    throw new SizeExceeded();
                if (progress is null || clock.ElapsedMilliseconds < 100)
                    return;
                progress.Report(written);
                clock.Restart();
            }
        }
    }

    private FolderListing List(string folder, CancellationToken token)
    {
        var inner = folder.Trim('\\');
        var entries = _catalog.ReadFolder(inner);
        var failure = entries is null ? new DirectoryNotFoundException($"The archive has no folder \"{inner}\".") : Failure;
        entries ??= [];
        token.ThrowIfCancellationRequested();
        entries.Sort(Folders.CompareEntries);
        var watch = new FolderWatch();
        var disk = DiskPath;
        watch.Start(System.IO.Path.GetDirectoryName(disk)!, System.IO.Path.GetFileName(disk));
        return new FolderListing(System.IO.Path.Join(Path, inner), new FolderContents(entries, ListingSource.Archive, failure), watch,
            Keep());
    }

    private sealed class SizeExceeded : Exception;

    private sealed class NoHold : IDisposable
    {
        internal static readonly NoHold Instance = new();

        public void Dispose() { }
    }

    /// <summary>The copy of an archive stored inside another. It is removed off the caller's thread when its last holder
    /// lets it go, and then lets the outer archive go.</summary>
    private sealed class InnerCopy
    {
        private readonly Lock _lock = new();
        private readonly ViewCopy _copy;
        private readonly IDisposable _outer;
        // Starts at one: the hold of the open, so the copy has a holder from its first moment.
        private int _holders = 1;
        private bool _isRemoved;

        internal InnerCopy(ViewCopy copy, string viewFolder, IDisposable outer)
        {
            _copy = copy;
            _outer = outer;
            ViewFolder = viewFolder;
            Opening = new Hold(this);
        }

        internal string ViewFolder { get; }

        /// <summary>The hold counted from the start, which the opener takes.</summary>
        internal IDisposable Opening { get; }

        internal IDisposable Keep()
        {
            lock (_lock)
                _holders++;
            return new Hold(this);
        }

        private void Release()
        {
            lock (_lock)
            {
                if (--_holders > 0 || _isRemoved)
                    return;
                _isRemoved = true;
            }
            _ = Task.Run(() =>
            {
                _copy.Remove();
                _outer.Dispose();
            });
        }

        private sealed class Hold(InnerCopy owner) : IDisposable
        {
            private int _isReleased;

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _isReleased, 1) == 0)
                    owner.Release();
            }
        }
    }
}
