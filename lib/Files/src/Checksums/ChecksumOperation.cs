using System.Collections.Immutable;
using System.Text;

namespace Syno.Files;

public readonly record struct ChecksumProgress(int Files, long Bytes)
{
    internal ImmutableList<ChecksumCheck>? FoundChecks { get; init; }

    /// <summary>What a Verify has found so far, in the order of its report.</summary>
    public ImmutableList<ChecksumCheck> Checks => FoundChecks ?? ImmutableList<ChecksumCheck>.Empty;
}

/// <summary>Where a Create writes its checksum files.</summary>
public abstract record ChecksumLayout
{
    private ChecksumLayout() { }

    /// <summary>One checksum file for every file.</summary>
    public sealed record Single(string Path) : ChecksumLayout;

    /// <summary>One checksum file for each file, below <paramref name="Folder"/> at the file's own path below the folder
    /// that holds the whole selection. So files of one name in two folders get a checksum file each.</summary>
    /// <param name="AppendExtension">Name it <c>test.txt.sfv</c> instead of <c>test.sfv</c>.</param>
    public sealed record EachFile(string Folder, bool AppendExtension) : ChecksumLayout;

    /// <summary>One checksum file in each folder that holds a checksummed file, named after that folder.</summary>
    public sealed record EachFolder : ChecksumLayout;
}

/// <summary>Create checksums for the captured selection. Selected folders are read with all their files.</summary>
/// <param name="Folders">The selected entries by the folder that holds them, each folder once.</param>
public sealed record ChecksumCreation(ImmutableArray<SourceFolder> Folders, ChecksumKind Kind, ChecksumLayout Layout)
{
    public ChecksumCreation(FolderReference folder, ImmutableArray<FolderEntry> entries, ChecksumKind kind, ChecksumLayout layout)
        : this([new SourceFolder(folder, entries)], kind, layout)
    {
    }

    public bool AlwaysUtf8 { get; init; }
    public bool UnixFormat { get; init; }
    /// <summary>The person confirmed replacing checksum files that exist.</summary>
    public bool ReplaceExisting { get; init; }
}

/// <summary>What a Verify checks.</summary>
public abstract record ChecksumSource
{
    private ChecksumSource() { }

    /// <summary>Each file that a checksum file lists.</summary>
    public sealed record Listed(string ChecksumFile) : ChecksumSource;

    /// <summary>One file against a typed or pasted checksum, with each kind the person chose for its length.</summary>
    public sealed record Typed(string Path, string Expected, ImmutableArray<ChecksumKind> Kinds) : ChecksumSource;

    /// <summary>One file against the CRC32 in square brackets in its name.</summary>
    public sealed record InName(string Path) : ChecksumSource;
}

public abstract record ChecksumOutcome
{
    private ChecksumOutcome() { }

    public sealed record Match : ChecksumOutcome;
    public sealed record Mismatch(string Actual) : ChecksumOutcome;
    public sealed record Missing : ChecksumOutcome;
    public sealed record ReadFailed(int HResult) : ChecksumOutcome;
    /// <summary>A link to a folder, which a Create does not follow.</summary>
    public sealed record FolderLink : ChecksumOutcome;
    /// <summary>The line names a method that pSyCo does not compute, such as SHA224.</summary>
    public sealed record Unsupported(string Method) : ChecksumOutcome;
    /// <summary>The line or the name holds no checksum that pSyCo can read.</summary>
    public sealed record Unreadable : ChecksumOutcome;
}

/// <param name="ListedIn">The checksum file and its line number, for a <see cref="ChecksumSource.Listed"/> source.</param>
public sealed record ChecksumCheck(string Path, ChecksumKind? Kind, ChecksumOutcome Outcome, string? ListedIn = null, int Line = 0);

public sealed record ChecksumVerifyReport(ImmutableArray<ChecksumCheck> Checks, bool Stopped)
{
    public int Matched => Checks.Count(static check => check.Outcome is ChecksumOutcome.Match);
}

public abstract record ChecksumWrite
{
    private ChecksumWrite() { }

    public sealed record Written : ChecksumWrite;
    /// <summary>The file exists and the person did not choose to replace it, or the run wrote it already.</summary>
    public sealed record Exists : ChecksumWrite;
    public sealed record Failed(int HResult) : ChecksumWrite;
}

public sealed record ChecksumOutput(string Path, ChecksumWrite Write);

/// <param name="Issues">The files left out of the checksum files, with the reason.</param>
public sealed record ChecksumCreateReport(int Files, long Bytes, ImmutableArray<ChecksumCheck> Issues,
    ImmutableArray<ChecksumOutput> Outputs, bool Stopped);

/// <summary>Creates and verifies checksums as one turn in the Transfers lane.</summary>
internal sealed class ChecksumOperation(OperationQueue queue)
{
    private const int BufferLength = 1024 * 1024;
    private static readonly ChecksumOutcome Match = new ChecksumOutcome.Match();
    private static readonly ChecksumOutcome Missing = new ChecksumOutcome.Missing();
    private static readonly ChecksumOutcome Unreadable = new ChecksumOutcome.Unreadable();

    internal Operation<ChecksumProgress, ChecksumCreateReport> Create(ChecksumCreation request, CancellationToken token,
        CancellationToken laneToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!request.Kind.IsSupported())
            throw new ArgumentOutOfRangeException(nameof(request), "This checksum kind is not available on this system.");
        if (request.Folders.IsDefaultOrEmpty)
            throw new ArgumentException("A Create needs at least one folder.", nameof(request));
        return new((operation, stop) => RunAsync([.. request.Folders.Select(static folder => folder.Folder.Path)], operation, stop,
            (reader, turnStop) => new Creation(request, reader).Run(turnStop),
            static (path, error) => new ChecksumCreateReport(0, 0, [new(path, null, error)], [], Stopped: false),
            static () => new ChecksumCreateReport(0, 0, [], [], Stopped: true)), token, laneToken);
    }

    internal Operation<ChecksumProgress, ChecksumVerifyReport> Verify(ImmutableArray<ChecksumSource> sources, CancellationToken token,
        CancellationToken laneToken)
    {
        if (sources.IsDefaultOrEmpty)
            throw new ArgumentException("A verification needs at least one source.", nameof(sources));
        string[] folders = [.. sources.Select(static source => Path.GetDirectoryName(source switch
        {
            ChecksumSource.Listed listed => listed.ChecksumFile,
            ChecksumSource.Typed typed => typed.Path,
            ChecksumSource.InName named => named.Path,
            _ => throw new ArgumentOutOfRangeException(nameof(sources))
        }) ?? throw new ArgumentException("A source needs a full path.", nameof(sources)))];
        return new((operation, stop) => RunAsync(folders, operation, stop,
            (reader, turnStop) => new Verification(sources, reader,
                check => operation.Update(check, static (progress, found) => progress with { FoundChecks = progress.Checks.Add(found) }))
                .Run(turnStop),
            static (path, error) => new ChecksumVerifyReport([new(path, null, error)], Stopped: false),
            static () => new ChecksumVerifyReport([], Stopped: true)), token, laneToken);
    }

    /// <summary>Admits the work on the devices of every one of <paramref name="folders"/> and gives it a reader that holds
    /// the turn. A folder that cannot be opened leaves its files to the run, which reports each; only when none opens does
    /// the work end at once, with the first folder's reason.</summary>
    private async Task<TReport> RunAsync<TReport>(IReadOnlyList<string> folders, Operation<ChecksumProgress, TReport> operation,
        CancellationToken token, Func<FileReader, CancellationToken, TReport> run,
        Func<string, ChecksumOutcome, TReport> unavailable, Func<TReport> stopped)
    {
        if (token.IsCancellationRequested)
            return stopped();
        List<DeviceId> devices = [];
        var files = new UsedFiles();
        (string Folder, ChecksumOutcome Outcome)? refused = null;
        foreach (var folder in folders.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            OperationVolume? volume;
            var opened = EntryHandle.OpenParent(folder);
            if (opened is EntryOpen.Failed failure)
            {
                refused ??= (folder, Outcome(failure.WindowsError));
                continue;
            }
            using (var handle = ((EntryOpen.Opened)opened).Entry)
            {
                volume = OperationVolume.Read(handle);
                files.Read(UsedFiles.PathOf(handle, folder));
            }
            if (volume is null)
                refused ??= (folder, new ChecksumOutcome.ReadFailed(unchecked((int)0x80070002)));
            else
                devices.AddRange(volume.Devices);
        }
        if (devices.Count == 0)
            return unavailable(refused!.Value.Folder, refused.Value.Outcome);

        var id = queue.Enqueue(OperationLane.Transfers, devices, operation.Id, files);
        void Publish(int files, long bytes) => operation.Update((files, bytes),
            static (progress, change) => progress with { Files = progress.Files + change.files, Bytes = progress.Bytes + change.bytes });
        // Each run returns its own report on a stop, keeping what it already checked.
        return await queue.RunAsync(id, (work, stop) => Task.FromResult(run(new FileReader(work, Publish), stop)), token)
            .ConfigureAwait(false);
    }

    private static ChecksumOutcome Outcome(int windowsError) => windowsError is 2 or 3
        ? Missing : new ChecksumOutcome.ReadFailed(unchecked((int)0x80070000 | windowsError));

    private static ChecksumOutcome Outcome(Exception error) => error is FileNotFoundException or DirectoryNotFoundException
        ? Missing : new ChecksumOutcome.ReadFailed(error.HResult);

    /// <summary>The checksums of one file, or the reason it could not be read.</summary>
    private readonly record struct FileHash(byte[][]? Hashes, long Bytes, ChecksumOutcome? Failure);

    /// <summary>Reads files inside the operation's turn, one file at a time, and reports the bytes read.</summary>
    /// <remarks>
    /// The worker thread waits while the turn is paused or yields to another operation on the same disk.
    /// A turn that ends while waiting surfaces as <see cref="OperationCanceledException"/>, which the run reports as a stop.
    /// </remarks>
    private sealed class FileReader(OperationWork work, Action<int, long> publish)
    {
        private readonly byte[] _buffer = GC.AllocateUninitializedArray<byte>(BufferLength);

        /// <summary>Computes each kind's checksum in one pass over the file.</summary>
        internal FileHash Hash(string path, ReadOnlySpan<ChecksumKind> kinds, CancellationToken stop)
        {
            if (!work.Queue.EnterWorkAsync(work.Turn, stop).AsTask().GetAwaiter().GetResult())
                throw new OperationCanceledException(stop);
            var hashers = new ChecksumHasher[kinds.Length];
            try
            {
                for (var index = 0; index < kinds.Length; index++)
                    hashers[index] = kinds[index].CreateHasher();
                using var file = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
                    FileOptions.SequentialScan);
                long offset = 0;
                int read;
                while ((read = RandomAccess.Read(file, _buffer, offset)) > 0)
                {
                    stop.ThrowIfCancellationRequested();
                    foreach (var hasher in hashers)
                        hasher.Append(_buffer.AsSpan(0, read));
                    offset += read;
                    publish(0, read);
                }
                publish(1, 0);
                return new([.. hashers.Select(static hasher => hasher.Finish())], offset, null);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                publish(1, 0);
                return new(null, 0, Outcome(error));
            }
            finally
            {
                foreach (var hasher in hashers)
                    hasher?.Dispose();
                work.Queue.LeaveWork(work.Turn);
            }
        }
    }

    /// <param name="found">Publishes each outcome as it is added, so the person sees the results while the rest are read.</param>
    private sealed class Verification(ImmutableArray<ChecksumSource> sources, FileReader reader, Action<ChecksumCheck> found)
    {
        private readonly ImmutableArray<ChecksumCheck>.Builder _checks = ImmutableArray.CreateBuilder<ChecksumCheck>();

        private void Add(ChecksumCheck check)
        {
            _checks.Add(check);
            found(check);
        }

        internal ChecksumVerifyReport Run(CancellationToken stop)
        {
            try
            {
                foreach (var source in sources)
                {
                    switch (source)
                    {
                        case ChecksumSource.Listed listed:
                            VerifyListed(listed.ChecksumFile, stop);
                            break;
                        case ChecksumSource.Typed typed:
                            Check(typed.Path, typed.Kinds, typed.Expected.Trim().ToLowerInvariant(), stop);
                            break;
                        case ChecksumSource.InName named:
                            if (ChecksumFile.CrcInName(Path.GetFileName(named.Path)) is { } crc)
                                Check(named.Path, [ChecksumKind.Crc32], crc, stop);
                            else
                                Add(new(named.Path, null, Unreadable));
                            break;
                    }
                }
            }
            catch (OperationCanceledException)
            {
                return new(_checks.ToImmutable(), Stopped: true);
            }
            return new(_checks.ToImmutable(), Stopped: false);
        }

        private void VerifyListed(string checksumFile, CancellationToken stop)
        {
            var folder = Path.GetDirectoryName(checksumFile)!;
            StreamReader text;
            try
            {
                text = ChecksumFile.OpenReader(new FileStream(checksumFile, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete, 64 * 1024, FileOptions.SequentialScan));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                Add(new(checksumFile, null, Outcome(error)));
                return;
            }

            using (text)
            {
                IEnumerator<ChecksumLine> lines = ChecksumFile.Read(text, ChecksumKinds.FromFileName(checksumFile), stop).GetEnumerator();
                using (lines)
                {
                    while (true)
                    {
                        try
                        {
                            if (!lines.MoveNext())
                                break;
                        }
                        catch (Exception error) when (error is IOException or DecoderFallbackException)
                        {
                            Add(new(checksumFile, null, new ChecksumOutcome.ReadFailed(error.HResult)));
                            break;
                        }
                        switch (lines.Current)
                        {
                            case ChecksumLine.Entry { Kind: null } unsupported:
                                Add(new(Resolve(folder, unsupported.Name), null, new ChecksumOutcome.Unsupported(unsupported.Method),
                                    checksumFile, unsupported.Number));
                                break;
                            case ChecksumLine.Entry entry when entry.Kind!.Value.IsSupported():
                                Check(Resolve(folder, entry.Name), [entry.Kind.Value], entry.Expected, stop, checksumFile, entry.Number);
                                break;
                            case ChecksumLine.Entry entry:
                                Add(new(Resolve(folder, entry.Name), entry.Kind, new ChecksumOutcome.Unsupported(entry.Method),
                                    checksumFile, entry.Number));
                                break;
                            default:
                                Add(new(checksumFile, null, Unreadable, checksumFile, lines.Current.Number));
                                break;
                        }
                    }
                }
            }
        }

        private static string Resolve(string folder, string name)
        {
            try
            {
                return Path.IsPathFullyQualified(name) ? name : Path.GetFullPath(Path.Join(folder, name));
            }
            catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
            {
                return Path.Join(folder, name);
            }
        }

        /// <summary>Matches when any of <paramref name="kinds"/> gives the expected checksum.</summary>
        private void Check(string path, ImmutableArray<ChecksumKind> kinds, string expected, CancellationToken stop,
            string? listedIn = null, int line = 0)
        {
            var usable = kinds.Where(kind => kind.IsSupported() && kind.Digits() == expected.Length).ToArray();
            if (usable.Length == 0)
            {
                Add(new(path, null, Unreadable, listedIn, line));
                return;
            }
            var (hashes, _, failure) = reader.Hash(path, usable, stop);
            if (failure is not null)
            {
                Add(new(path, usable[0], failure, listedIn, line));
                return;
            }
            for (var index = 0; index < usable.Length; index++)
            {
                if (Convert.ToHexStringLower(hashes![index]) == expected)
                {
                    Add(new(path, usable[index], Match, listedIn, line));
                    return;
                }
            }
            Add(new(path, usable[0], new ChecksumOutcome.Mismatch(Convert.ToHexStringLower(hashes![0])), listedIn, line));
        }
    }

    private sealed class Creation(ChecksumCreation request, FileReader reader)
    {
        private readonly ImmutableArray<ChecksumCheck>.Builder _issues = ImmutableArray.CreateBuilder<ChecksumCheck>();
        private readonly ImmutableArray<ChecksumOutput>.Builder _outputs = ImmutableArray.CreateBuilder<ChecksumOutput>();
        private readonly HashSet<string> _written = new(StringComparer.OrdinalIgnoreCase);
        private int _files;
        private long _bytes;

        private string Extension => request.Kind.Extension();
        private string LineEnd => request.UnixFormat ? "\n" : "\r\n";

        internal ChecksumCreateReport Run(CancellationToken stop)
        {
            var stopped = false;
            try
            {
                var files = Collect(stop);
                switch (request.Layout)
                {
                    case ChecksumLayout.Single single:
                        Write(Path.GetFullPath(single.Path), files, stop);
                        break;
                    case ChecksumLayout.EachFile each:
                        var selected = Path.GetFullPath(SourceFolder.CommonFolder(request.Folders.Select(static source => source.Folder.Path)));
                        foreach (var file in files)
                        {
                            // Folders on two drives share none, so a file outside it keeps only its name.
                            var name = SourceFolder.IsAtOrBelow(selected, file) ? Path.GetRelativePath(selected, file) : Path.GetFileName(file);
                            var stem = each.AppendExtension ? name : Path.ChangeExtension(name, null);
                            Write(Path.Join(Path.GetFullPath(each.Folder), stem + Extension), [file], stop);
                        }
                        break;
                    case ChecksumLayout.EachFolder:
                        foreach (var group in files.GroupBy(static file => Path.GetDirectoryName(file)!, StringComparer.OrdinalIgnoreCase))
                        {
                            var folderName = Path.GetFileName(group.Key) is { Length: > 0 } leaf ? leaf : group.Key[..1];
                            Write(Path.Join(group.Key, folderName + Extension), [.. group], stop);
                        }
                        break;
                }
            }
            catch (OperationCanceledException)
            {
                stopped = true;
            }
            return new(_files, _bytes, _issues.ToImmutable(), _outputs.ToImmutable(), stopped);
        }

        /// <summary>Lists the selected files and the files below the selected folders, folder by folder in name order,
        /// before reading any.</summary>
        private List<string> Collect(CancellationToken stop)
        {
            var target = request.Layout is ChecksumLayout.Single single ? Path.GetFullPath(single.Path) : null;
            var skipOwnKind = request.Layout is not ChecksumLayout.Single;
            var items = request.Folders.SelectMany(source => SelectionWalk.List(source.Folder.Path, source.Entries,
                (folder, error) => _issues.Add(new(folder, null, Outcome(error))),
                link => _issues.Add(new(link, null, new ChecksumOutcome.FolderLink())), stop));
            return [.. items.Where(item => !item.IsDirectory &&
                !string.Equals(item.Path, target, StringComparison.OrdinalIgnoreCase) &&
                !(skipOwnKind && string.Equals(Path.GetExtension(item.Path), Extension, StringComparison.OrdinalIgnoreCase)))
                .Select(static item => item.Path)];
        }

        /// <summary>Writes the checksums of <paramref name="files"/> to a temporary sibling, then renames it to <paramref name="target"/>.</summary>
        private void Write(string target, IReadOnlyList<string> files, CancellationToken stop)
        {
            if (!_written.Add(target) || !request.ReplaceExisting && Path.Exists(target))
            {
                _outputs.Add(new(target, new ChecksumWrite.Exists()));
                return;
            }
            var folder = Path.GetDirectoryName(target)!;
            var names = files.Select(file => Name(folder, file)).ToList();
            var encoding = ChecksumFile.ChooseEncoding(names, request.AlwaysUtf8, request.UnixFormat);
            var staging = Path.Join(folder, $"~syco-{Guid.NewGuid():N}.tmp");
            var lines = 0;
            try
            {
                if (request.Layout is ChecksumLayout.EachFile)
                    Directory.CreateDirectory(folder);
                using (var stream = new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024))
                using (var writer = new StreamWriter(stream, encoding))
                {
                    for (var index = 0; index < files.Count; index++)
                    {
                        var (hashes, bytes, failure) = reader.Hash(files[index], [request.Kind], stop);
                        if (failure is not null)
                        {
                            _issues.Add(new(files[index], request.Kind, failure));
                            continue;
                        }
                        writer.Write(ChecksumFile.FormatLine(request.Kind, names[index], hashes![0]));
                        writer.Write(LineEnd);
                        lines++;
                        _files++;
                        _bytes += bytes;
                    }
                }
                if (lines == 0)
                {
                    File.Delete(staging);
                    return;
                }
                File.Move(staging, target, overwrite: request.ReplaceExisting);
                _outputs.Add(new(target, new ChecksumWrite.Written()));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or OperationCanceledException)
            {
                TryDelete(staging);
                if (error is OperationCanceledException)
                    throw;
                _outputs.Add(new(target, Path.Exists(target) && !request.ReplaceExisting
                    ? new ChecksumWrite.Exists() : new ChecksumWrite.Failed(error.HResult)));
            }
        }

        /// <summary>The file's path relative to the checksum file's folder, or its full path when it is not below it.</summary>
        private string Name(string folder, string file)
        {
            var name = file.StartsWith(folder.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase)
                ? file[(folder.TrimEnd('\\').Length + 1)..] : file;
            return request.UnixFormat ? name.Replace('\\', '/') : name;
        }

        private static void TryDelete(string path)
        {
            try
            {
                File.Delete(path);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
            }
        }
    }
}
