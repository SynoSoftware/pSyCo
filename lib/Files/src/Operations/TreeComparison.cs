using System.Collections.Immutable;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Threading.Channels;

namespace Syno.Files;

/// <summary>How an entry differs between two compared trees, by the rule that Sync applies.</summary>
public enum TreeDifference
{
    /// <summary>Only the source has it, so Sync copies it.</summary>
    SourceOnly,
    /// <summary>Both have the file or link and the <see cref="FileMatch"/> calls them different, or By content could not
    /// read them, so Sync replaces it.</summary>
    Changed,
    Same,
    /// <summary>Only the destination has it: Sync keeps it and Mirror deletes it.</summary>
    DestinationOnly,
    /// <summary>Entries of different kinds, such as a file and a folder or a link and a file, which Sync and Mirror
    /// refuse.</summary>
    KindConflict,
    /// <summary>The entry could not be read, or it is an item that Sync does not copy, such as a cloud file.</summary>
    NotCompared
}

/// <summary>One side's facts about a compared entry.</summary>
/// <param name="Size">A file's size; for a folder that one side alone has, the bytes of the files in it.</param>
public readonly record struct TreeSide(ulong? Size, DateTimeOffset? Modified);

/// <summary>An entry of a tree comparison, named by its path relative to both roots. A side is null where
/// that root has no entry of this name. A folder that one side alone has is one entry for all it holds.</summary>
public sealed record TreeEntry(string Path, bool IsFolder, TreeDifference Difference, TreeSide? Source, TreeSide? Destination)
{
    /// <summary>Why a <see cref="TreeDifference.NotCompared"/> entry was not compared, or why By content could not
    /// read a <see cref="TreeDifference.Changed"/> file.</summary>
    public EntryEditOutcome? Failure { get; init; }
}

/// <summary>The files whose bytes By content compares, and their bytes.</summary>
public readonly record struct ContentTotal(long Files, ulong Bytes);

/// <summary>A comparison the person saw: its rule and every entry it listed. Sync and Mirror act on it.</summary>
public sealed record ComparedTrees(FileMatch Match, IReadOnlyList<TreeEntry> Entries);

/// <summary>What a synchronization of the compared trees changes.</summary>
/// <param name="CopyFiles">The files Sync copies or replaces, including those in folders the destination lacks.</param>
/// <param name="CopyBytes">The source bytes of those files.</param>
/// <param name="DestinationOnly">What Mirror deletes, counted as its review counts it.</param>
public readonly record struct TreeTotals(long CopyFiles, ulong CopyBytes, long Same, long Conflicts, long NotCompared,
    MirrorTally DestinationOnly)
{
    /// <summary>The files By content could not read. They count in <see cref="CopyFiles"/>, because Sync replaces them.</summary>
    public long Unreadable { get; init; }
}

/// <summary>One delivery of a tree comparison.</summary>
public abstract record TreeComparisonStep
{
    private TreeComparisonStep() { }

    /// <param name="Items">The entries compared so far, listed or not.</param>
    public sealed record Page(ImmutableArray<TreeEntry> Entries, long Items) : TreeComparisonStep
    {
        /// <summary>The files By content compared so far, including the one it is reading.</summary>
        public long ContentFiles { get; init; }

        /// <summary>The bytes of those files that By content is done with: the bytes it read, and the rest of a file
        /// it found different or could not read.</summary>
        public ulong ContentBytes { get; init; }

        /// <summary>The files and bytes By content reads, which a count beside the comparison finds; null until that
        /// count ends, and without By content. Files that change during the comparison can make the work differ.</summary>
        public ContentTotal? ContentTotal { get; init; }
    }

    public sealed record Compared(TreeTotals Totals) : TreeComparisonStep;

    /// <summary>The roots could not be compared.</summary>
    public sealed record Failed(EntryEditOutcome Reason) : TreeComparisonStep;
}

/// <summary>
/// Compares a source tree with a destination tree depth first, one entry per step. It holds the
/// destination listing of each folder on the current branch, never the whole tree, and it counts
/// the files that are the same and the contents of a folder that one side alone has without listing them.
/// </summary>
/// <remarks>Sizes and times come from the folder listings. Sync reads them from each file when it
/// runs, so a file that is being written can compare differently then. By content reads one block of
/// each file per step, so a large file does not hold the turn or the pages until it ends. Beside the
/// comparison, By content's count walks the folders that both trees have with its own listings and
/// counts the files the comparison reads, so the progress gets a total without a list of them.</remarks>
internal sealed class TreeComparison : IDisposable
{
    private const EntryAccess DirectoryAccess = EntryAccess.List | EntryAccess.Traverse;
    private const int StepsPerTurn = 64;
    private const int PageLimit = 4096;
    private const int ContentBlockSize = 1 << 20;
    private static readonly TimeSpan PageInterval = TimeSpan.FromMilliseconds(250);
    /// <summary>Test seam: awaited before By content's count walks.</summary>
    internal static Func<Task>? CountStarting;

    /// <summary>Test seam: runs on the comparison's thread as a file's content read starts, with the count's task.</summary>
    internal static Action<Task>? ContentStarting;

    private readonly Stack<Frame> _frames = new();
    private readonly string _sourceRoot;
    private readonly string _destinationRoot;
    private readonly bool _listSame;
    private readonly FileMatch _match;
    private readonly ImmutableArray<TreeEntry>.Builder _page = ImmutableArray.CreateBuilder<TreeEntry>();
    // True for By content's count, which lists nothing and only sums the files the comparison reads into _counted.
    private readonly bool _counting;
    // The source folder is listed on another thread while this one lists the destination folder.
    private readonly bool _readsBoth;
    private ContentTotal _counted;
    // The comparison's total, which the count publishes from its own thread when it ends.
    private StrongBox<ContentTotal>? _total;
    private Task _count = Task.CompletedTask;
    private long _items;
    private long _copyFiles;
    private ulong _copyBytes;
    private long _same;
    private long _conflicts;
    private long _notCompared;
    private long _unreadable;
    private long _contentFiles;
    private ulong _contentBytes;
    private MirrorTally _extra;
    private ContentPair? _content;
    private byte[]? _sourceBlock;
    private byte[]? _destinationBlock;

    private TreeComparison(SynchronizationRoots roots, bool listSame, FileMatch match, bool counting = false)
    {
        _sourceRoot = roots.Source.Path;
        _destinationRoot = roots.Destination.Path;
        _listSame = listSame;
        _match = match with { AllowsHourApart = roots.AreHourApart };
        _counting = counting;
        _readsBoth = !roots.ShareSeekingDisk;
        _frames.Push(new PairFrame(roots.Source.Handle, roots.Destination.Handle, string.Empty));
    }

    /// <summary>Why the roots themselves could not be read; the comparison then ends.</summary>
    private EntryEditOutcome? RootFailure { get; set; }

    private TreeTotals Totals => new(_copyFiles, _copyBytes, _same, _conflicts, _notCompared, _extra) { Unreadable = _unreadable };

    /// <summary>Compares the trees as work of the transfer lane and writes its pages to <paramref name="pages"/>,
    /// which it completes.</summary>
    /// <returns>Null when the comparison was stopped.</returns>
    internal static Task<TreeComparisonStep?> ReadAsync(string source, string destination, bool listSame, FileMatch match,
        OperationQueue queue, ChannelWriter<TreeComparisonStep.Page> pages, CancellationToken token) => Task.Run<TreeComparisonStep?>(async () =>
    {
        try
        {
            token.ThrowIfCancellationRequested();
            if (SynchronizationRoots.Open(source, destination, out var opened) is { } refusal)
                return new TreeComparisonStep.Failed(refusal);
            using var roots = opened!;
            token.ThrowIfCancellationRequested();
            var turn = queue.Enqueue(OperationLane.Transfers, roots.Devices, files: roots.Files);
            return await queue.RunAsync(turn, (work, stop) => CompareAsync(roots, listSame, match, work, pages, stop), token)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return null;
        }
        finally
        {
            pages.TryComplete();
        }
    });

    private static async Task<TreeComparisonStep?> CompareAsync(SynchronizationRoots roots, bool listSame, FileMatch match,
        OperationWork work, ChannelWriter<TreeComparisonStep.Page> pages, CancellationToken token)
    {
        using var stall = new TransferStallWatch(work, TimeProvider.System);
        using var comparison = new TreeComparison(roots, listSame, match);
        using var stopCount = CancellationTokenSource.CreateLinkedTokenSource(token);
        if (match.ByContent)
            comparison._count = CountAsync(roots.Source.Path, roots.Destination.Path, match, comparison, stopCount.Token);
        var locations = new TransferLocations(roots.Source.Path, roots.Destination.Path);
        var delivered = Stopwatch.StartNew();
        try
        {
            while (await work.Queue.EnterWorkAsync(work.Turn, token).ConfigureAwait(false))
            {
                bool reading;
                try
                {
                    using var watching = stall.Begin(locations);
                    reading = comparison.Advance(stall.Progressed, token);
                }
                finally
                {
                    work.Queue.LeaveWork(work.Turn);
                }

                // Pages are written outside the turn's work, so a window that reads slowly never holds the disks.
                if (!reading)
                {
                    await pages.WriteAsync(comparison.TakePage(), token).ConfigureAwait(false);
                    return comparison.RootFailure is { } failure
                        ? new TreeComparisonStep.Failed(failure) : new TreeComparisonStep.Compared(comparison.Totals);
                }
                if (comparison._page.Count >= PageLimit || delivered.Elapsed >= PageInterval)
                {
                    await pages.WriteAsync(comparison.TakePage(), token).ConfigureAwait(false);
                    delivered.Restart();
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (OverflowException)
        {
            return new TreeComparisonStep.Failed(new EntryEditOutcome.UnresolvedPath(roots.Destination.Path));
        }
        finally
        {
            // A count that ends after the comparison has no page left to reach.
            await stopCount.CancelAsync().ConfigureAwait(false);
            await comparison._count.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
        return null;
    }

    /// <summary>
    /// By content's count: walks the folders that both trees have with its own handles and listings, off the comparison's
    /// thread, and gives <paramref name="comparison"/> the files and bytes it reads. It opens no file and keeps no pair.
    /// A root it cannot open, or a count too large, leaves the comparison without a total.
    /// </summary>
    private static Task CountAsync(string source, string destination, FileMatch match, TreeComparison comparison,
        CancellationToken token) => Task.Run(async () =>
    {
        if (CountStarting is { } starting)
            await starting().WaitAsync(token).ConfigureAwait(false);
        if (SynchronizationRoots.Open(source, destination, out var opened) is not null)
            return;
        using var roots = opened!;
        using var count = new TreeComparison(roots, listSame: false, match, counting: true);
        try
        {
            while (count.Advance(static () => { }, token))
            {
            }
        }
        catch (OverflowException)
        {
            return;
        }
        if (count.RootFailure is null)
            Volatile.Write(ref comparison._total, new StrongBox<ContentTotal>(count._counted));
    }, token);

    /// <summary>Compares up to <see cref="StepsPerTurn"/> entries or blocks of content.</summary>
    /// <param name="progressed">Tells the stall watch that a block was read.</param>
    /// <returns>False when the comparison is complete or the roots could not be read.</returns>
    private bool Advance(Action progressed, CancellationToken token)
    {
        for (var step = 0; step < StepsPerTurn && _page.Count < PageLimit; step++)
        {
            token.ThrowIfCancellationRequested();
            if (_content is { } content)
            {
                CompareBlock(content, progressed);
                continue;
            }
            if (!_frames.TryPeek(out var frame))
                return false;
            if (Read(frame, progressed, token))
                continue;
            _frames.Pop();
            frame.Dispose();
            if (RootFailure is not null)
                return false;
            if (frame is CountFrame { IsTop: true, Subtree.IsRead: true } top)
                ListSubtree(top);
        }
        return true;
    }

    private TreeComparisonStep.Page TakePage() => new(_page.DrainToImmutable(), _items)
    {
        ContentFiles = _contentFiles,
        ContentBytes = _contentBytes,
        ContentTotal = Volatile.Read(ref _total)?.Value
    };

    /// <returns>False when the frame has no more entries or could not be read further.</returns>
    private bool Read(Frame frame, Action progressed, CancellationToken token)
    {
        try
        {
            return frame is PairFrame pair ? ReadPair(pair, progressed, token) : ReadCount((CountFrame)frame);
        }
        catch (Exception error) when (error is Win32Exception or InvalidDataException or OverflowException)
        {
            var reason = Reason(error, Path.Join(frame.ReadsSource ? _sourceRoot : _destinationRoot, frame.Path));
            if (frame.Path.Length == 0)
                RootFailure = reason;
            else
            {
                if (frame is CountFrame { IsTop: true } top)
                    top.Subtree.IsRead = false;
                NotCompared(frame.Path, isFolder: true, reason);
            }
            return false;
        }
    }

    private bool ReadPair(PairFrame pair, Action progressed, CancellationToken token)
    {
        switch (pair.Phase)
        {
            case PairPhase.Start:
                var ignoreCase = !pair.Destination.Directory.IsCaseSensitiveDirectory();
                pair.Start(ignoreCase, ignoreCase && pair.Source.Directory.IsCaseSensitiveDirectory());
                if (_readsBoth)
                    pair.ListSource();
                return true;
            case PairPhase.Destination:
                if (!pair.Destination.MoveNext())
                {
                    pair.Phase = PairPhase.Source;
                    return true;
                }
                var listed = new Listed(pair.Destination.Current, pair.Destination.Tag);
                if (!pair.Listed.TryAdd(listed.Entry.Name, listed))
                {
                    _items++;
                    var path = Path.Join(pair.Path, listed.Entry.Name);
                    NotCompared(path, listed.Entry.IsDirectory, new EntryEditOutcome.NameInUse(Path.Join(_destinationRoot, path)));
                }
                return true;
            case PairPhase.Source:
                if (!pair.MoveSource(out var row, progressed, token))
                {
                    // The count needs only the names that both folders have.
                    if (_counting)
                        return false;
                    pair.Remaining = pair.Listed.Values.GetEnumerator();
                    pair.Phase = PairPhase.Remaining;
                    return true;
                }
                CompareSource(pair, row.Entry, row.Tag);
                return true;
            default:
                if (!pair.Remaining.MoveNext())
                    return false;
                ListDestinationOnly(pair, pair.Remaining.Current);
                return true;
        }
    }

    private void CompareSource(PairFrame pair, FolderEntry row, EntryTag tag)
    {
        _items++;
        var name = row.Name;
        var source = TransferEntry.From(row, tag);
        if (pair.SourceNames?.Add(name) == false)
        {
            // Sync refuses a second source name that the destination folder cannot tell apart from the first.
            var path = Path.Join(pair.Path, name);
            NotCompared(path, row.IsDirectory, new EntryEditOutcome.NameInUse(Path.Join(_destinationRoot, path)));
            return;
        }
        if (!pair.Listed.Remove(name, out var existing))
        {
            if (!_counting)
                ListSourceOnly(pair, source, tag);
            return;
        }

        var destination = TransferEntry.From(existing.Entry, existing.Tag);
        if (_counting)
        {
            Count(pair, name, existing, tag, source, destination);
            return;
        }
        if (source.Kind != destination.Kind)
        {
            _conflicts++;
            List(new(Path.Join(pair.Path, name), IsFolder: true, TreeDifference.KindConflict, Side(source), Side(destination)));
            return;
        }
        switch (source.Kind)
        {
            case TransferKind.File when _match.MetadataMatches(source, destination):
                if (ReadsContent(source, tag))
                    StartContent(pair, name, existing.Entry.Name, source, destination);
                else
                    Same(Path.Join(pair.Path, name), source, destination);
                break;
            case TransferKind.File when FileTransfer.IsOrdinaryFile(tag):
                AddCopy(1, Bytes(source));
                List(new(Path.Join(pair.Path, name), IsFolder: false, TreeDifference.Changed, Side(source), Side(destination)));
                break;
            case TransferKind.Folder:
                EnterPair(pair, name, tag, existing);
                break;
            case TransferKind.FileLink or TransferKind.FolderLink:
                CompareLinks(pair, existing.Entry.Name, source, destination);
                break;
            default:
                var unsupported = Path.Join(pair.Path, name);
                NotCompared(unsupported, row.IsDirectory, new EntryEditOutcome.UnsupportedEntry(Path.Join(_sourceRoot, unsupported)));
                break;
        }
    }

    /// <summary>Reads where two links of one kind lead, which their listings do not give, and compares that.</summary>
    private void CompareLinks(PairFrame pair, string destinationName, TransferEntry source, TransferEntry destination)
    {
        var path = Path.Join(pair.Path, source.Name);
        if ((ReadLink(pair.Source.Directory, ref source, Path.Join(_sourceRoot, path)) ??
             ReadLink(pair.Destination.Directory, ref destination, Path.Join(_destinationRoot, pair.Path, destinationName))) is { } failure)
            NotCompared(path, source.Kind == TransferKind.FolderLink, failure);
        else if (_match.MetadataMatches(source, destination))
            Same(path, source, destination);
        else
        {
            AddCopy(1, bytes: 0);
            List(new(path, IsFolder: false, TreeDifference.Changed, Side(source), Side(destination)));
        }
    }

    private static EntryEditOutcome? ReadLink(EntryHandle parent, ref TransferEntry link, string path)
    {
        var opened = parent.OpenChild(link.Name, EntryAccess.Inspect);
        if (opened is EntryOpen.Failed failure)
            return new EntryEditOutcome.Refused(path, failure.WindowsError);
        using var entry = ((EntryOpen.Opened)opened).Entry;
        var error = entry.ReadTransferEntry(link.Name, out var read, out _);
        if (error != 0)
            return new EntryEditOutcome.Refused(path, error);
        if (read.Kind != link.Kind)
            return new EntryEditOutcome.UnresolvedPath(path);
        link = link with { Link = read.Link };
        return null;
    }

    /// <summary>By content's count: counts a pair of files that the comparison reads, and enters a pair of folders.</summary>
    private void Count(PairFrame pair, string name, Listed existing, EntryTag tag, TransferEntry source, TransferEntry destination)
    {
        if (source.Kind == TransferKind.Folder && destination.Kind == TransferKind.Folder)
            EnterPair(pair, name, tag, existing);
        else if (source.Kind == TransferKind.File && destination.Kind == TransferKind.File &&
                 _match.MetadataMatches(source, destination) && ReadsContent(source, tag))
            _counted = new(_counted.Files + 1, checked(_counted.Bytes + Bytes(source)));
    }

    // An empty file has no bytes to compare.
    private bool ReadsContent(TransferEntry source, EntryTag tag) =>
        _match.ByContent && FileTransfer.IsOrdinaryFile(tag) && source.Size > 0;

    private void EnterPair(PairFrame pair, string name, EntryTag tag, Listed existing)
    {
        var folder = Path.Join(pair.Path, name);
        if (TryOpenFolder(pair.Source.Directory, name, tag, readsSource: true, folder) is not { } from)
            return;
        if (TryOpenFolder(pair.Destination.Directory, existing.Entry.Name, existing.Tag, readsSource: false, folder) is not { } to)
        {
            from.Dispose();
            return;
        }
        _frames.Push(new PairFrame(from, to, folder));
    }

    private void ListSourceOnly(PairFrame pair, TransferEntry source, EntryTag tag)
    {
        var path = Path.Join(pair.Path, source.Name);
        switch (source.Kind)
        {
            case TransferKind.File when FileTransfer.IsOrdinaryFile(tag):
                AddCopy(1, Bytes(source));
                List(new(path, IsFolder: false, TreeDifference.SourceOnly, Side(source), null));
                break;
            case TransferKind.Folder:
                if (TryOpenFolder(pair.Source.Directory, source.Name, tag, readsSource: true, path) is { } folder)
                    _frames.Push(new CountFrame(folder, path, new Subtree(TreeDifference.SourceOnly, source.Modified, tag.Attributes),
                        isTop: true));
                break;
            case TransferKind.FileLink or TransferKind.FolderLink:
                AddCopy(1, bytes: 0);
                List(new(path, IsFolder: false, TreeDifference.SourceOnly, Side(source), null));
                break;
            default:
                NotCompared(path, tag.IsDirectory, new EntryEditOutcome.UnsupportedEntry(Path.Join(_sourceRoot, path)));
                break;
        }
    }

    private void ListDestinationOnly(PairFrame pair, Listed extra)
    {
        _items++;
        var entry = TransferEntry.From(extra.Entry, extra.Tag);
        var path = Path.Join(pair.Path, entry.Name);
        switch (entry.Kind)
        {
            case TransferKind.File:
                AddExtra(files: 1, folders: 0, Bytes(entry), extra.Tag.Attributes);
                List(new(path, IsFolder: false, TreeDifference.DestinationOnly, null, Side(entry)));
                break;
            case TransferKind.Folder:
                if (TryOpenFolder(pair.Destination.Directory, entry.Name, extra.Tag, readsSource: false, path) is { } folder)
                    _frames.Push(new CountFrame(folder, path,
                        new Subtree(TreeDifference.DestinationOnly, entry.Modified, extra.Tag.Attributes), isTop: true));
                break;
            default:
                // Mirror deletes a link itself and counts a folder link as a folder.
                var isFolder = entry.Kind == TransferKind.FolderLink;
                AddExtra(files: isFolder ? 0 : 1, folders: isFolder ? 1 : 0, bytes: 0, extra.Tag.Attributes);
                List(new(path, IsFolder: false, TreeDifference.DestinationOnly, null, Side(entry)));
                break;
        }
    }

    private bool ReadCount(CountFrame frame)
    {
        var listing = frame.Listing;
        if (!listing.MoveNext())
            return false;
        _items++;
        var row = listing.Current;
        var tag = listing.Tag;
        var subtree = frame.Subtree;
        var readsSource = frame.ReadsSource;
        var entry = TransferEntry.From(row, tag);
        switch (entry.Kind)
        {
            case TransferKind.File when !readsSource || FileTransfer.IsOrdinaryFile(tag):
                subtree.Files++;
                subtree.Bytes = checked(subtree.Bytes + Bytes(entry));
                subtree.Attributes |= tag.Attributes;
                break;
            case TransferKind.Folder:
                var path = Path.Join(frame.Path, row.Name);
                if (TryOpenFolder(listing.Directory, row.Name, tag, readsSource, path) is not { } folder)
                    break;
                subtree.Folders++;
                subtree.Attributes |= tag.Attributes;
                _frames.Push(new CountFrame(folder, path, subtree, isTop: false));
                break;
            case TransferKind.FileLink or TransferKind.FolderLink:
                if (!readsSource && entry.Kind == TransferKind.FolderLink)
                    subtree.Folders++;
                else
                    subtree.Files++;
                subtree.Attributes |= tag.Attributes;
                break;
            default:
                var unsupported = Path.Join(frame.Path, row.Name);
                NotCompared(unsupported, tag.IsDirectory, new EntryEditOutcome.UnsupportedEntry(
                    Path.Join(readsSource ? _sourceRoot : _destinationRoot, unsupported)));
                break;
        }
        return true;
    }

    private void ListSubtree(CountFrame top)
    {
        var subtree = top.Subtree;
        var side = new TreeSide(subtree.Bytes, subtree.Modified);
        if (subtree.Difference == TreeDifference.SourceOnly)
        {
            AddCopy(subtree.Files, subtree.Bytes);
            List(new(top.Path, IsFolder: true, TreeDifference.SourceOnly, side, null));
        }
        else
        {
            AddExtra(subtree.Files, subtree.Folders + 1, subtree.Bytes, subtree.Attributes);
            List(new(top.Path, IsFolder: true, TreeDifference.DestinationOnly, null, side));
        }
    }

    private EntryHandle? TryOpenFolder(EntryHandle parent, string name, EntryTag listed, bool readsSource, string path)
    {
        try
        {
            using var entry = Open(parent.OpenChild(name, EntryAccess.Inspect));
            var error = entry.ReadTag(out var tag);
            if (error != 0)
                throw new Win32Exception(error);
            if (tag.IsDirectory != listed.IsDirectory || tag.IsNameSurrogate)
                throw new InvalidDataException("The folder changed during the comparison.");
            return Open(entry.OpenDirectoryView(parent, name, tag, new(DirectoryAccess)));
        }
        catch (Exception error) when (error is Win32Exception or InvalidDataException)
        {
            NotCompared(path, isFolder: true, Reason(error, Path.Join(readsSource ? _sourceRoot : _destinationRoot, path)));
            return null;
        }
    }

    private static EntryHandle Open(EntryOpen open) => open is EntryOpen.Opened opened ? opened.Entry
        : throw new Win32Exception(((EntryOpen.Failed)open).WindowsError);

    private static EntryEditOutcome Reason(Exception error, string path) => error is Win32Exception refused
        ? new EntryEditOutcome.Refused(path, refused.NativeErrorCode) : new EntryEditOutcome.UnresolvedPath(path);

    private static TreeSide Side(TransferEntry entry) =>
        new(entry.Kind == TransferKind.File && entry.Size is { } size ? (ulong)size : null, entry.Modified);

    private static ulong Bytes(TransferEntry file) => (ulong)file.Size.GetValueOrDefault();

    private void AddCopy(long files, ulong bytes)
    {
        _copyFiles += files;
        _copyBytes = checked(_copyBytes + bytes);
    }

    private void AddExtra(long files, long folders, ulong bytes, FileAttributes attributes) =>
        _extra = new MirrorTally(_extra.Files + files, _extra.Folders + folders, checked(_extra.Bytes + bytes))
        {
            ProtectedAttributes = _extra.ProtectedAttributes | (attributes & FileOperations.ProtectedAttributes)
        };

    private void NotCompared(string path, bool isFolder, EntryEditOutcome reason)
    {
        // The comparison meets the same entry and lists it.
        if (_counting)
            return;
        _notCompared++;
        List(new(path, isFolder, TreeDifference.NotCompared, null, null) { Failure = reason });
    }

    private void Same(string path, TransferEntry source, TransferEntry destination)
    {
        _same++;
        if (_listSame)
            List(new(path, IsFolder: false, TreeDifference.Same, Side(source), Side(destination)));
    }

    /// <summary>Opens both files for By content. Later steps read them block by block.</summary>
    private void StartContent(PairFrame pair, string name, string destinationName, TransferEntry source, TransferEntry destination)
    {
        ContentStarting?.Invoke(_count);
        const EntryAccess access = EntryAccess.ReadData | EntryAccess.Synchronize;
        var options = new EntryOpenOptions(Share: FileShare.ReadWrite | FileShare.Delete);
        var path = Path.Join(pair.Path, name);
        var content = new ContentPair(path, Path.Join(pair.Path, destinationName), source, destination);
        _contentFiles++;
        var input = pair.Source.Directory.OpenChild(name, access, options);
        if (input is EntryOpen.Failed unreadableSource)
        {
            FinishContent(content, new EntryEditOutcome.Refused(Path.Join(_sourceRoot, path), unreadableSource.WindowsError));
            return;
        }
        content.Source = ((EntryOpen.Opened)input).Entry;
        var output = pair.Destination.Directory.OpenChild(destinationName, access, options);
        if (output is EntryOpen.Failed unreadableDestination)
        {
            FinishContent(content, new EntryEditOutcome.Refused(Path.Join(_destinationRoot, content.DestinationPath),
                unreadableDestination.WindowsError));
            return;
        }
        content.Destination = ((EntryOpen.Opened)output).Entry;
        _sourceBlock ??= GC.AllocateUninitializedArray<byte>(ContentBlockSize);
        _destinationBlock ??= GC.AllocateUninitializedArray<byte>(ContentBlockSize);
        _content = content;
    }

    /// <summary>Reads the next block of both files at once, so files on two disks are read in parallel, and ends the
    /// pair at its first difference or its end.</summary>
    private void CompareBlock(ContentPair content, Action progressed)
    {
        var size = content.SourceEntry.Size.GetValueOrDefault();
        var offset = content.Offset;
        var count = (int)Math.Min(ContentBlockSize, size - offset);
        var destination = content.Destination!;
        var block = _destinationBlock!;
        var destinationRead = Task.Run(() => ReadFully(destination, block.AsSpan(0, count), offset));
        var full = false;
        EntryEditOutcome? failure = null;
        try
        {
            full = ReadFully(content.Source!, _sourceBlock.AsSpan(0, count), offset);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            failure = new EntryEditOutcome.CopyFailed(Path.Join(_sourceRoot, content.Path), error.HResult);
        }
        finally
        {
            // The buffer and the handle stay in use until the other read ends.
            ((Task)destinationRead).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing).GetAwaiter().GetResult();
        }
        try
        {
            full &= destinationRead.GetAwaiter().GetResult();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            failure ??= new EntryEditOutcome.CopyFailed(Path.Join(_destinationRoot, content.DestinationPath), error.HResult);
        }
        if (failure is not null)
        {
            FinishContent(content, failure);
            return;
        }
        progressed();
        _contentBytes += (ulong)count;
        content.Offset = offset + count;
        // A file that ends early was shortened during the comparison, so it differs.
        if (!full || !_sourceBlock.AsSpan(0, count).SequenceEqual(_destinationBlock.AsSpan(0, count)))
        {
            FinishContent(content, failure: null, same: false);
            return;
        }
        if (content.Offset == size)
            FinishContent(content, failure: null, same: true);
    }

    private static bool ReadFully(EntryHandle file, Span<byte> block, long offset)
    {
        while (!block.IsEmpty)
        {
            var read = file.ReadAt(block, offset);
            if (read == 0)
                return false;
            block = block[read..];
            offset += read;
        }
        return true;
    }

    /// <param name="failure">Why the files could not be read; they then count as different.</param>
    private void FinishContent(ContentPair content, EntryEditOutcome? failure, bool same = false)
    {
        _content = null;
        content.Dispose();
        // The bytes after a difference or a failure need no reading, so they count as done.
        _contentBytes += Bytes(content.SourceEntry) - (ulong)content.Offset;
        if (same)
        {
            Same(content.Path, content.SourceEntry, content.DestinationEntry);
            return;
        }
        if (failure is not null)
            _unreadable++;
        AddCopy(1, Bytes(content.SourceEntry));
        List(new(content.Path, IsFolder: false, TreeDifference.Changed, Side(content.SourceEntry), Side(content.DestinationEntry))
        {
            Failure = failure
        });
    }

    private void List(TreeEntry entry) => _page.Add(entry);

    public void Dispose()
    {
        _content?.Dispose();
        while (_frames.TryPop(out var frame))
            frame.Dispose();
    }

    /// <summary>A file of both trees whose bytes By content is reading.</summary>
    private sealed class ContentPair(string path, string destinationPath, TransferEntry source, TransferEntry destination) : IDisposable
    {
        internal string Path { get; } = path;
        /// <summary>The destination file's path relative to its root; its name can differ from the source's in case.</summary>
        internal string DestinationPath { get; } = destinationPath;
        internal TransferEntry SourceEntry { get; } = source;
        internal TransferEntry DestinationEntry { get; } = destination;
        internal EntryHandle? Source { get; set; }
        internal EntryHandle? Destination { get; set; }
        internal long Offset { get; set; }

        public void Dispose()
        {
            Source?.Dispose();
            Destination?.Dispose();
        }
    }

    private readonly record struct Listed(FolderEntry Entry, EntryTag Tag);

    private enum PairPhase { Start, Destination, Source, Remaining }

    private abstract class Frame(string path) : IDisposable
    {
        /// <summary>The folder's path relative to both roots; empty for the roots.</summary>
        internal string Path { get; } = path;

        /// <summary>Which root a failure to read this frame now belongs to.</summary>
        internal abstract bool ReadsSource { get; }

        public abstract void Dispose();
    }

    /// <summary>A folder that both trees have: the destination's listing first, then the source's
    /// matched against it, then the destination's entries that no source entry matched.</summary>
    private sealed class PairFrame(EntryHandle source, EntryHandle destination, string path) : Frame(path)
    {
        internal DirectoryScan Source { get; } = new(source);
        internal DirectoryScan Destination { get; } = new(destination);
        internal PairPhase Phase { get; set; }
        internal Dictionary<string, Listed> Listed { get; private set; } = [];
        internal HashSet<string>? SourceNames { get; private set; }
        internal Dictionary<string, Listed>.ValueCollection.Enumerator Remaining;
        private volatile bool _isDisposed;
        private Task<List<Listed>>? _sourceRows;
        private int _rowsRead;
        private int _nextRow;

        internal override bool ReadsSource => Phase == PairPhase.Source;

        /// <param name="ignoreCase">The destination folder does not tell names apart by case, as Sync then matches them.</param>
        /// <param name="foldsSourceNames">The source folder does, so two of its names can match one destination name.</param>
        internal void Start(bool ignoreCase, bool foldsSourceNames)
        {
            Listed = new(ignoreCase ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
            SourceNames = foldsSourceNames ? new(StringComparer.OrdinalIgnoreCase) : null;
            Phase = PairPhase.Destination;
        }

        internal void ListSource() => _sourceRows = Task.Run(() =>
        {
            var rows = new List<Listed>();
            while (!_isDisposed && Source.MoveNext())
            {
                rows.Add(new(Source.Current, Source.Tag));
                Volatile.Write(ref _rowsRead, rows.Count);
            }
            return rows;
        });

        internal bool MoveSource(out Listed row, Action progressed, CancellationToken token)
        {
            const int waitMilliseconds = 250;
            if (_sourceRows is { } listing)
            {
                var read = 0;
                while (!listing.IsCompleted && Task.WaitAny([listing], waitMilliseconds, token) < 0)
                {
                    if (Volatile.Read(ref _rowsRead) is var now && now != read)
                    {
                        read = now;
                        progressed();
                    }
                }
                var rows = listing.GetAwaiter().GetResult();
                row = _nextRow < rows.Count ? rows[_nextRow] : default;
                return _nextRow++ < rows.Count;
            }
            var hasRow = Source.MoveNext();
            row = hasRow ? new(Source.Current, Source.Tag) : default;
            return hasRow;
        }

        public override void Dispose()
        {
            _isDisposed = true;
            // The listing uses the handle until it ends.
            _sourceRows?.ContinueWith(static _ => { }, TaskContinuationOptions.ExecuteSynchronously).GetAwaiter().GetResult();
            Source.Dispose();
            Destination.Dispose();
            if (Path.Length == 0)
                return;
            Source.Directory.Dispose();
            Destination.Directory.Dispose();
        }
    }

    /// <summary>A folder of a subtree that one side alone has, counted into its <see cref="Subtree"/>.</summary>
    private sealed class CountFrame(EntryHandle folder, string path, Subtree subtree, bool isTop) : Frame(path)
    {
        internal DirectoryScan Listing { get; } = new(folder);
        internal Subtree Subtree { get; } = subtree;
        internal bool IsTop { get; } = isTop;

        internal override bool ReadsSource => Subtree.Difference == TreeDifference.SourceOnly;

        public override void Dispose()
        {
            Listing.Dispose();
            Listing.Directory.Dispose();
        }
    }

    /// <summary>The running count of a folder that one side alone has, listed as one entry once it is read.</summary>
    private sealed class Subtree(TreeDifference difference, DateTimeOffset? modified, FileAttributes attributes)
    {
        internal TreeDifference Difference { get; } = difference;
        internal DateTimeOffset? Modified { get; } = modified;
        internal long Files { get; set; }
        internal long Folders { get; set; }
        internal ulong Bytes { get; set; }
        internal FileAttributes Attributes { get; set; } = attributes;

        /// <summary>False when its own folder could not be read; it is then listed as not compared instead.</summary>
        internal bool IsRead { get; set; } = true;
    }
}
