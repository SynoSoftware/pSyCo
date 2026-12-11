using System.Diagnostics;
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
    private readonly IArchiveFormat _format;
    private readonly ArchiveCatalog _catalog;
    private readonly string? _password;

    internal OpenedArchive(string path, IArchiveFormat format, ArchiveCatalog catalog, string? password, Exception? failure)
    {
        Path = path;
        _format = format;
        _catalog = catalog;
        _password = password;
        Failure = failure;
    }

    public string Path { get; }
    public ArchiveFormat Format => _format.Format;
    /// <summary>Why reading stopped before the end. Every entry read before it is listed.</summary>
    public Exception? Failure { get; }
    public int Count => _catalog.Count;
    /// <summary>Stored paths that were changed to keep them inside the archive folder and valid on Windows.</summary>
    public IReadOnlyList<RenamedEntry> RenamedEntries => _catalog.Renamed;

    /// <summary>Lists one folder inside the archive, such as "" for its root or "docs\2024".</summary>
    /// <remarks>The listing asks for a new listing when the archive file changes; <see cref="ReopenAsync"/> reads it again.</remarks>
    public Task<FolderListing> ListAsync(string folder, CancellationToken cancellationToken = default) =>
        Task.Run(() => List(folder, cancellationToken), cancellationToken);

    /// <summary>Reads the archive again with the password it was opened with.</summary>
    public Task<ArchiveOpening> ReopenAsync(CancellationToken cancellationToken = default) =>
        Task.Run(() => Archives.Open(Path, _password, cancellationToken), cancellationToken);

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
        using var stream = new FileStream(Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
            bufferSize: 1 << 16, FileOptions.SequentialScan);
        extraction.Pass(stream, _format, _password, folder, names, stop);
    }

    /// <summary>Reads every file of the archive and checks it against its stored CRC. Runs on the calling worker.</summary>
    /// <exception cref="IOException">The archive file cannot be opened.</exception>
    [SupportedOSPlatform("windows")]
    internal ArchiveTestReport Test(OperationWork? work, Action<int, long> progress, CancellationToken stop)
    {
        using var stream = new FileStream(Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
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

    [SupportedOSPlatform("windows")]
    private ViewCopy ExtractForView(string entry, string viewFolder, IProgress<long>? progress, CancellationToken token)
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
            using (var extraction = new ArchiveExtraction(destination, ExistingFiles.Skip, null, progress is null ? null : Written,
                ask: null) { FirstEntryOnly = true })
            {
                Pass(extraction, folder, [name], token);
                return extraction.Report();
            }

            void Written(int files, long bytes)
            {
                written += bytes;
                if (clock.ElapsedMilliseconds < 100)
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
        watch.Start(System.IO.Path.GetDirectoryName(Path)!, System.IO.Path.GetFileName(Path));
        return new FolderListing(System.IO.Path.Join(Path, inner), new FolderContents(entries, ListingSource.Archive, failure), watch);
    }
}
