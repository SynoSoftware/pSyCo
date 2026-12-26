using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Text.Json.Serialization;
using System.Threading.Channels;

namespace Syno.Files;

/// <param name="Path">The entry's full path. <see cref="DeleteWalk"/> itself names an entry below the folder that holds its roots.</param>
public sealed record DeleteIssue(string Path, DeleteOutcome Outcome)
{
    /// <summary>The Delete emptied this folder and could not remove the folder itself.</summary>
    [JsonInclude]
    internal bool IsEmptied { get; init; }
}
public sealed record DeleteReport(ulong Items, ulong Bytes, bool Stopped, IReadOnlyList<DeleteIssue> Issues)
{
    public EntryEditOutcome? Failure { get; init; }

    /// <summary>The recovery record that this run left for what it did not finish.</summary>
    internal Guid? RecoveryId { get; init; }

    /// <summary>What still needs the record; null when there is none, and after a run that ended early, which Continue finishes.</summary>
    internal DeleteLeftovers? Leftovers { get; init; }

    /// <summary>The entries of an earlier Delete that are gone after this run; empty for the first run of a Delete.</summary>
    public IReadOnlyList<string> Finished { get; internal init; } = [];

    /// <summary>The entries that a program using them can have kept, for <see cref="FileOperations.FinishDelete"/>.</summary>
    public ImmutableArray<BlockedEntry> Blocked { get; private init; } = [];

    /// <summary>The folders that were opened, with their selected entries.</summary>
    internal ImmutableArray<SourceFolder> Sources { get; private init; } = [];

    internal DeleteReport From(ImmutableArray<SourceFolder> sources)
    {
        var folders = sources.Select(static source => Path.TrimEndingDirectorySeparator(source.Folder.Path))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        return this with
        {
            Sources = sources,
            Leftovers = Leftovers ?? (RecoveryId is { } record && !Stopped && Failure is null
                ? new(record, Issues.Where(static issue => issue.Outcome is not DeleteOutcome.KeptForTransfer).Select(static issue => issue.Path)) : null),
            Blocked = [.. Issues.Select(issue => issue.Outcome is DeleteOutcome.Failed failed && IsBelowSource(issue.Path) &&
                BlockedEntry.From(issue.Path, issue.Path, failed.WindowsError) is { } blocked
                    ? blocked with { IsEmptied = issue.IsEmptied } : (BlockedEntry?)null).OfType<BlockedEntry>()]
        };

        // A folder that could not be opened itself has an issue too, and a later run would have nothing in it to delete.
        bool IsBelowSource(string path)
        {
            for (var above = Path.GetDirectoryName(path); above is not null; above = Path.GetDirectoryName(above))
            {
                if (folders.Contains(above))
                    return true;
            }
            return false;
        }
    }
}

public readonly record struct DeleteProgress(ulong Items, ulong Bytes)
{
    /// <summary>The planned item count when known, which may change on disk after capture.</summary>
    [JsonInclude]
    public ulong? EstimatedItems { get; internal init; }

    /// <summary>Windows asks the person whether the files may be done as administrator.</summary>
    public bool AwaitsPermission { get; internal init; }

    internal DeleteProgress Add(FolderEntry row) => this with
    {
        Items = Items + 1,
        Bytes = Bytes + (ulong)Math.Max(row.Size.GetValueOrDefault(), 0)
    };
    internal DeleteProgress Add(DeleteProgress batch) => this with { Items = Items + batch.Items, Bytes = Bytes + batch.Bytes };
}

internal sealed class DeleteRoot(FolderEntry row, EntryIdentity? identity = null, EntryHandle? capture = null) : IDisposable
{
    private EntryHandle? _capture = capture;

    internal FolderEntry Row { get; } = row;
    internal EntryIdentity? Identity { get; } = identity;
    internal bool AcceptAbsent { get; set; }
    internal TransferReport.Replacement? Replacement { get; set; }

    public void Dispose() => Interlocked.Exchange(ref _capture, null)?.Dispose();
}

/// <summary>Runs a Delete for one volume with a fixed number of workers.</summary>
internal sealed class DeleteWalk(int workers, OperationWork? operation = null, Guid? volumeGuid = null, bool continues = false)
{
    private const int FileNotFound = 2;
    private const int InvalidData = 13;
    private const int BatchSize = 256;
    private readonly int _workers = workers > 0 ? workers : throw new ArgumentOutOfRangeException(nameof(workers));
    private readonly EntryDelete _delete = new();
    private readonly Guid? _volumeGuid = volumeGuid;
    private readonly OperationWork? _operation = operation;
    private readonly bool _continues = continues;

    /// <summary>The only entries to delete, when the walk finishes an earlier Delete, and the path of the folder that holds
    /// the roots. A folder above them goes only when it is empty; everything else in it stays.</summary>
    internal (EntryPaths Entries, string Folder)? Unfinished { private get; init; }

    /// <remarks>The caller holds the parent and disposes roots left unvisited on Stop.</remarks>
    internal async Task<DeleteReport> RemoveAsync(EntryHandle parent, DeleteWork plan,
        Operation<DeleteProgress, DeleteReport> progress, CancellationToken cancellationToken)
    {
        if (plan.Held.IsDefaultOrEmpty)
            return await RemoveBatchAsync(parent, new Roots(plan.Ready, plan.Branches, plan.Released), progress, cancellationToken)
                .ConfigureAwait(false);
        if (_operation is not { } work)
            throw new InvalidOperationException("A Delete with held entries requires a scheduled turn.");

        var issues = new List<DeleteIssue>();
        var pending = plan.Held.ToList();
        var parents = new Dictionary<DeleteRoot, HeldFolder>();
        var held = new DeleteBranch.Held();
        foreach (var group in pending)
        {
            if (cancellationToken.IsCancellationRequested)
                return new DeleteReport(0, 0, true, []);
            if (group.Parent is not { } selected)
                continue;
            if (!parents.TryGetValue(selected, out var folder))
                parents.Add(selected, folder = new HeldFolder(selected));
            folder.Pending++;
            foreach (var child in group.Roots)
            {
                if (cancellationToken.IsCancellationRequested)
                    return new DeleteReport(0, 0, true, []);
                folder.Children[child.Row.Name] = held;
            }
        }

        var stopped = false;
        if (parents.Count != 0)
        {
            var splits = plan.Branches?.ToBuilder() ?? ImmutableDictionary.CreateBuilder<DeleteRoot, DeleteBranch.Split>();
            foreach (var folder in parents.Values)
            {
                splits.Add(folder.Root, new DeleteBranch.Split(folder.Children.ToImmutable()));
                folder.Children.Clear();
            }
            await RemoveReadyAsync(new Roots(plan.Ready.Concat(parents.Keys), splits.ToImmutable(), plan.Released)).ConfigureAwait(false);
        }
        else if (plan.Ready.Count != 0 || !plan.Released.IsDefaultOrEmpty)
            await RemoveReadyAsync(new Roots(plan.Ready, plan.Branches, plan.Released)).ConfigureAwait(false);

        while (!stopped && !cancellationToken.IsCancellationRequested && pending.Count != 0)
        {
            var released = new List<HeldDelete>();
            var blocking = new Dictionary<TransferBlocker, Task>();
            for (var index = pending.Count - 1; index >= 0; index--)
            {
                var group = pending[index];
                var complete = true;
                foreach (var dependency in group.Transfers)
                {
                    if (dependency.Completion.IsCompleted)
                        continue;
                    blocking.TryAdd(dependency.Blocker, dependency.Completion);
                    complete = false;
                }
                if (complete)
                {
                    pending.RemoveAt(index);
                    released.Add(group);
                }
            }

            if (released.Count != 0)
            {
                ImmutableArray<ReleasedBranch> branches;
                try
                {
                    branches = ReleaseBranches(released, parents, issues, cancellationToken);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    // The report still names what the earlier batches removed and refused.
                    break;
                }
                await RemoveReadyAsync(new Roots(ReleasedRoots(), Released: branches)).ConfigureAwait(false);
                continue;
            }

            stopped = !await WaitForAnyAsync(work, blocking, cancellationToken).ConfigureAwait(false);

            IEnumerable<DeleteRoot> ReleasedRoots()
            {
                foreach (var group in released)
                {
                    if (group.Parent is not null)
                        continue;
                    foreach (var root in ReleaseGroup(group, parent: null, issues, cancellationToken))
                        yield return root;
                }
            }
        }

        var counts = progress.ReadProgress().Progress;
        return new DeleteReport(counts.Items, counts.Bytes, stopped || cancellationToken.IsCancellationRequested, issues.AsReadOnly());

        async Task RemoveReadyAsync(Roots roots)
        {
            var report = await RemoveBatchAsync(parent, roots, progress, cancellationToken).ConfigureAwait(false);
            stopped = report.Stopped;
            issues.AddRange(report.Issues);
        }
    }

    private static ImmutableArray<ReleasedBranch> ReleaseBranches(List<HeldDelete> groups, Dictionary<DeleteRoot, HeldFolder> parents,
        List<DeleteIssue> issues, CancellationToken token)
    {
        if (parents.Count == 0)
            return [];

        var children = new Dictionary<HeldFolder, ImmutableArray<ReleasedBranch>.Builder>();
        foreach (var group in groups)
        {
            if (group.Parent is not { } root || token.IsCancellationRequested)
                continue;
            var parent = parents[root];
            parent.Pending--;
            if (!children.TryGetValue(parent, out var branches))
                children.Add(parent, branches = ImmutableArray.CreateBuilder<ReleasedBranch>());
            foreach (var child in ReleaseGroup(group, parent, issues, token))
            {
                using (child)
                    branches.Add(new ReleasedBranch(child.Row, child.Identity ??
                        throw new InvalidOperationException("A released child requires a captured identity.")) { Replacement = child.Replacement });
            }
        }

        var released = ImmutableArray.CreateBuilder<ReleasedBranch>();
        foreach (var (parent, branches) in children)
        {
            if (branches.Count != 0)
                released.Add(new ReleasedBranch.Ancestor(parent.Root.Row, parent.Identity, branches.ToImmutable())
                {
                    Keep = parent.Pending != 0 || parent.Keep
                });
        }
        return released.ToImmutable();
    }

    private static IEnumerable<DeleteRoot> ReleaseGroup(HeldDelete group, HeldFolder? parent, List<DeleteIssue> issues,
        CancellationToken token)
    {
        foreach (var root in group.Roots)
        {
            if (token.IsCancellationRequested)
                yield break;
            if (group.TryRelease(root, token))
            {
                root.AcceptAbsent = true;
                yield return root;
                continue;
            }

            var path = root.Row.Name;
            if (parent is not null)
            {
                parent.Keep = true;
                path = Path.Join(parent.Root.Row.Name, path);
            }
            issues.Add(new DeleteIssue(path, new DeleteOutcome.KeptForTransfer()));
            root.Dispose();
        }
    }

    private static async ValueTask<bool> WaitForAnyAsync(OperationWork work, IReadOnlyDictionary<TransferBlocker, Task> blocking,
        CancellationToken token)
    {
        var first = blocking.First();
        if (blocking.Count == 1)
            return await work.Queue.WaitForTransferAsync(work.Turn, first.Key, first.Value, token).ConfigureAwait(false);

        var stop = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancel = token.Register(static signal => ((TaskCompletionSource)signal!).TrySetResult(), stop);
        var next = Task.WhenAny(blocking.Values.Append(stop.Task));
        return await work.Queue.WaitForTransferAsync(work.Turn, first.Key, next, token).ConfigureAwait(false);
    }

    private async Task<DeleteReport> RemoveBatchAsync(EntryHandle parent, Roots roots,
        Operation<DeleteProgress, DeleteReport> progress, CancellationToken cancellationToken)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var run = new Run(this, parent, stop, progress);
        run.Enqueue(roots);
        var workers = new Task[_workers];
        for (var index = 0; index < workers.Length; index++)
            workers[index] = Task.Run(run.WorkAsync);
        await Task.WhenAll(workers).ConfigureAwait(false);
        await run.RetryHeldAsync().ConfigureAwait(false);
        return run.Report();
    }

    private sealed class Run(DeleteWalk walk, EntryHandle parent, CancellationTokenSource stop,
        Operation<DeleteProgress, DeleteReport> progress)
    {
        private readonly Channel<Job> _queue = Channel.CreateBounded<Job>(walk._workers);
        private readonly ConcurrentQueue<DeleteIssue> _issues = new();
        private readonly ConcurrentQueue<string> _finished = new();
        private readonly ConcurrentQueue<HeldFile> _held = new();
        private long _heldAt;
        private int _outstanding;
        private ExceptionDispatchInfo? _fault;

        internal bool Enqueue(Job job)
        {
            Interlocked.Increment(ref _outstanding);
            if (_queue.Writer.TryWrite(job))
                return true;
            Retire();
            return false;
        }

        private void Retire()
        {
            if (Interlocked.Decrement(ref _outstanding) == 0)
                _queue.Writer.TryComplete();
        }

        internal async Task WorkAsync()
        {
            var frames = new Stack<IEnumerator<Job>>();
            // Keep draining on Stop so queued children release their parents.
            await foreach (var job in _queue.Reader.ReadAllAsync().ConfigureAwait(false))
            {
                try
                {
                    await ProcessAsync(job, frames).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (stop.IsCancellationRequested)
                {
                }
                catch (Exception error)
                {
                    Fail(error);
                }
                finally
                {
                    Retire();
                }
            }
        }

        internal DeleteReport Report()
        {
            _fault?.Throw();
            var counts = progress.ReadProgress().Progress;
            return new DeleteReport(counts.Items, counts.Bytes, stop.IsCancellationRequested, _issues.ToArray()) { Finished = _finished.ToArray() };
        }

        private async ValueTask ProcessAsync(Job first, Stack<IEnumerator<Job>> frames)
        {
            Job? job = first;
            try
            {
                while (true)
                {
                    var admitted = false;
                    if (walk._operation is { } work && !stop.IsCancellationRequested)
                    {
                        admitted = await work.Queue.EnterWorkAsync(work.Turn, stop.Token).ConfigureAwait(false);
                        if (!admitted)
                            stop.Cancel();
                    }

                    try
                    {
                        var current = job;
                        job = null;
                        if (current is not null)
                        {
                            if (stop.IsCancellationRequested)
                                Release(current.Parent, keep: true);
                            else if (current is Roots roots)
                                frames.Push(ListRoots(roots).GetEnumerator());
                            else if (current is Tree tree)
                                frames.Push(List(tree).GetEnumerator());
                            else if (current is Batch batch)
                                Delete(batch);
                        }

                        if (!frames.TryPeek(out var frame))
                            return;
                        if (!frame.MoveNext())
                        {
                            frames.Pop().Dispose();
                            continue;
                        }

                        // With a full queue the producer works locally instead of waiting for a worker.
                        var child = frame.Current;
                        if (!Enqueue(child))
                            job = child;
                    }
                    finally
                    {
                        if (admitted && walk._operation is { } held)
                            held.Queue.LeaveWork(held.Turn);
                    }
                }
            }
            finally
            {
                if (job is not null)
                    Release(job.Parent, keep: true);
                while (frames.TryPop(out var frame))
                    frame.Dispose();
            }
        }

        private IEnumerable<Job> ListRoots(Roots roots)
        {
            foreach (var root in roots.Entries)
            {
                if (stop.IsCancellationRequested)
                    yield break;
                yield return roots.Branches?.GetValueOrDefault(root) is { } branch
                    ? new SplitTree(null, root.Row, root, branch)
                    : new Tree(null, root.Row, root) { Path = ReadRootPath(root.Row) };
            }

            if (!roots.Released.IsDefaultOrEmpty)
            {
                foreach (var branch in roots.Released)
                {
                    if (stop.IsCancellationRequested)
                        yield break;
                    yield return ReleasedTree(null, branch);
                }
            }
        }

        private string? ReadRootPath(FolderEntry root)
        {
            if (walk.Unfinished is not { } unfinished)
                return null;
            var path = Path.Join(unfinished.Folder, root.Name);
            return unfinished.Entries.Named(path) is null ? path : null;
        }

        private IEnumerable<Job> List(Tree tree)
        {
            Folder? folder = null;
            var finished = false;
            try
            {
                folder = Open(tree);
                if (folder is null)
                {
                    finished = true;
                    yield break;
                }

                if (tree is CleanupTree cleanup)
                {
                    folder.Keep = cleanup.Branch.Keep;
                    foreach (var branch in cleanup.Branch.Children)
                    {
                        if (stop.IsCancellationRequested)
                            yield break;
                        folder.AddChild();
                        yield return ReleasedTree(folder, branch);
                    }
                    finished = true;
                    yield break;
                }

                var branches = (tree as SplitTree)?.Branch.Children;
                if (branches is not null)
                    folder.Keep = true;
                using var scan = new DirectoryScan(folder.View);
                List<FolderEntry>? files = null;
                while (!stop.IsCancellationRequested && Read(scan, folder))
                {
                    var row = scan.Current;
                    if (branches?.GetValueOrDefault(row.Name) is { } branch)
                    {
                        if (branch is DeleteBranch.Split split)
                        {
                            folder.AddChild();
                            yield return new SplitTree(folder, row, null, split);
                        }
                        continue;
                    }
                    string? path = null;
                    if (tree.Path is { } above && walk.Unfinished is { Entries: var unfinished })
                    {
                        path = Path.Join(above, row.Name);
                        if (unfinished.Named(path) is not null)
                            path = null;
                        else if (!row.IsDirectory || !unfinished.IsAbove(path))
                        {
                            folder.Keep = true;
                            continue;
                        }
                    }
                    if (row.IsDirectory)
                    {
                        folder.AddChild();
                        yield return new Tree(folder, row) { Path = path };
                    }
                    else
                    {
                        (files ??= []).Add(row);
                        if (files.Count == BatchSize)
                        {
                            folder.AddChild();
                            yield return new Batch(folder, files);
                            files = null;
                        }
                    }
                }

                if (files is not null && !stop.IsCancellationRequested)
                {
                    folder.AddChild();
                    yield return new Batch(folder, files);
                }
                finished = true;
            }
            finally
            {
                Release(folder ?? tree.Parent, keep: !finished || stop.IsCancellationRequested);
            }
        }

        private static Tree ReleasedTree(Folder? parent, ReleasedBranch branch)
        {
            return branch is ReleasedBranch.Ancestor ancestor ? new CleanupTree(parent, ancestor)
                : new Tree(parent, branch.Row, new DeleteRoot(branch.Row, branch.Identity)
                {
                    AcceptAbsent = true,
                    Replacement = branch.Replacement
                });
        }

        private void Delete(Batch batch)
        {
            var folder = batch.Folder;
            var finished = false;
            DeleteProgress deleted = default;
            try
            {
                foreach (var file in batch.Files)
                {
                    var outcome = walk._delete.Remove(folder.View, file, out var busy, stop.Token);
                    if (busy is not null)
                        SetAside(folder, busy, file);
                    else if (outcome is DeleteOutcome.Accepted)
                    {
                        deleted = deleted.Add(file);
                        Finish(folder, file);
                    }
                    else
                        Record(outcome, folder, file);
                }
                finished = true;
            }
            finally
            {
                Publish(deleted);
                Release(folder, keep: !finished);
            }
        }

        /// <summary>Leaves a file that another program holds to <see cref="RetryHeldAsync"/>, which closes it.</summary>
        private void SetAside(Folder? folder, EntryHandle entry, FolderEntry row)
        {
            folder?.AddChild();
            Volatile.Write(ref _heldAt, Stopwatch.GetTimestamp());
            _held.Enqueue(new(folder, entry, row));
        }

        /// <summary>Tries the files that another program held again, after all other entries. The files wait together until
        /// 200 ms have passed since the last refusal, so many held files cost no more than one.</summary>
        /// <remarks>Runs after the workers have ended.</remarks>
        internal async Task RetryHeldAsync()
        {
            const int limitMilliseconds = 200;
            const int pauseMilliseconds = 20;
            try
            {
                while (!_held.IsEmpty)
                {
                    var isLastTry = Stopwatch.GetElapsedTime(_heldAt).TotalMilliseconds >= limitMilliseconds;
                    for (var left = _held.Count; left > 0; left--)
                    {
                        if (walk._operation is { } work &&
                            !await work.Queue.EnterWorkAsync(work.Turn, stop.Token).ConfigureAwait(false))
                        {
                            stop.Cancel();
                            return;
                        }
                        try
                        {
                            RetryHeld(isLastTry);
                        }
                        finally
                        {
                            if (walk._operation is { } held)
                                held.Queue.LeaveWork(held.Turn);
                        }
                    }
                    if (!_held.IsEmpty)
                        await Task.Delay(pauseMilliseconds, stop.Token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
            }
            catch (Exception error)
            {
                Fail(error);
            }
            finally
            {
                while (_held.TryDequeue(out var file))
                {
                    file.Entry.Dispose();
                    Release(file.Folder, keep: true);
                }
            }
        }

        private void RetryHeld(bool isLastTry)
        {
            if (!_held.TryPeek(out var file))
                return;
            var outcome = walk._delete.TryRemoveOpened(file.Entry, file.Row.Attributes, out var isBusy, stop.Token);
            _held.TryDequeue(out _);
            if (isBusy && !isLastTry)
            {
                _held.Enqueue(file);
                return;
            }
            // Classic disposition removes the name only when the last handle closes, and the folder must be empty by then.
            file.Entry.Dispose();
            Record(outcome, file.Folder, file.Row);
            Release(file.Folder, keep: false);
        }

        private Folder? Open(Tree tree)
        {
            var container = tree.Parent?.View ?? parent;
            var row = tree.Row;
            stop.Token.ThrowIfCancellationRequested();
            var opened = container.OpenChild(row.Name, EntryAccess.Inspect);
            if (opened is EntryOpen.Failed failure)
            {
                tree.Root?.Dispose();
                if (failure.WindowsError != FileNotFound || tree.Root is not { } root ||
                    !walk._continues && walk.Unfinished is null && !root.AcceptAbsent)
                    Record(new DeleteOutcome.Failed(failure.WindowsError), tree.Parent, row);
                return null;
            }

            var entry = ((EntryOpen.Opened)opened).Entry;
            var transferred = false;
            try
            {
                if (tree.Root is { } root && CheckIdentity(entry, root) is { } refused)
                {
                    Record(refused, tree.Parent, row);
                    return null;
                }

                var error = entry.ReadTag(out var tag);
                if (error != 0)
                {
                    Record(new DeleteOutcome.Failed(error), tree.Parent, row);
                    return null;
                }
                if (tree.Root is { } selected && CheckNamed(entry, selected, tag) is { } changed)
                {
                    Record(changed, tree.Parent, row);
                    return null;
                }

                if (!tag.IsDirectory || tag.IsNameSurrogate)
                {
                    if (tree is SplitTree or CleanupTree || tree.Path is not null)
                    {
                        Record(new DeleteOutcome.Changed(), tree.Parent, row);
                        return null;
                    }
                    var outcome = walk._delete.TryRemoveOpened(entry, tag.Attributes, out var isBusy, stop.Token);
                    if (isBusy)
                    {
                        SetAside(tree.Parent, entry, row with { Attributes = tag.Attributes });
                        transferred = true;
                    }
                    else
                        Record(outcome, tree.Parent, row);
                    return null;
                }
                if (tree.Path is { } path && walk.Unfinished?.Entries.IsEmptied(path) == true)
                {
                    Record(walk._delete.RemoveOpened(entry, tag.Attributes, stop.Token), tree.Parent, row, isEmptied: true);
                    return null;
                }

                stop.Token.ThrowIfCancellationRequested();
                var view = entry.OpenDirectoryView(container, row.Name, tag,
                    new(tree is CleanupTree ? EntryAccess.Traverse : EntryAccess.List));
                if (view is EntryOpen.Failed unavailable)
                {
                    Record(new DeleteOutcome.Failed(unavailable.WindowsError), tree.Parent, row);
                    return null;
                }

                var folder = new Folder(tree.Parent, entry, ((EntryOpen.Opened)view).Entry,
                    row with { Attributes = tag.Attributes, Size = null }) { IsCleanup = tree is CleanupTree };
                transferred = true;
                return folder;
            }
            finally
            {
                tree.Root?.Dispose();
                if (!transferred)
                    entry.Dispose();
            }
        }

        private DeleteOutcome? CheckIdentity(EntryHandle entry, DeleteRoot root)
        {
            var captured = root.Identity;
            var listed = root.Row.Identity;
            if (!captured.HasValue && !listed.HasValue)
                return null;
            if (listed.HasValue && !walk._volumeGuid.HasValue)
                return new DeleteOutcome.VolumeUnavailable();
            if (listed is { } selected && walk._volumeGuid != selected.Volume)
                return new DeleteOutcome.Changed();

            var error = entry.ReadIdentity(out var actual);
            if (error != 0)
                return new DeleteOutcome.Failed(error);
            if (root.Replacement is { } replacement && replacement.After == actual)
                return null;

            if (captured is { } held && actual != held || listed is { } row && actual.FileId != row.FileId)
                return new DeleteOutcome.Changed();

            return null;
        }

        /// <summary>Checks a file that was selected without an identity, so only its name says that it is the same one.</summary>
        /// <remarks>A folder that took the name of a file holds entries that nobody selected. A Continue can run days later,
        /// when a new file can have the name, so it also compares the size and the date.</remarks>
        private DeleteOutcome? CheckNamed(EntryHandle entry, DeleteRoot root, EntryTag tag)
        {
            var row = root.Row;
            if (root.Identity.HasValue || row.Identity.HasValue)
                return null;
            if (tag.IsDirectory != row.IsDirectory)
                return new DeleteOutcome.Changed();
            if (!walk._continues)
                return null;

            var error = entry.ReadTransferEntry(row.Name, out var found, out _);
            if (error != 0)
                return new DeleteOutcome.Failed(error);
            var isKnown = row.Size.HasValue || row.Modified.HasValue;
            return isKnown && (row.Size ?? found.Size) == found.Size && (row.Modified ?? found.Modified) == found.Modified
                ? null : new DeleteOutcome.Changed();
        }

        private bool Read(DirectoryScan scan, Folder folder)
        {
            try
            {
                return scan.MoveNext();
            }
            catch (Win32Exception error)
            {
                Record(new DeleteOutcome.Failed(error.NativeErrorCode), folder.Parent, folder.Row);
            }
            catch (InvalidDataException)
            {
                Record(new DeleteOutcome.Failed(InvalidData), folder.Parent, folder.Row);
            }
            folder.Keep = true;
            return false;
        }

        private void Release(Folder? folder, bool keep)
        {
            while (folder is not null)
            {
                if (keep)
                    folder.Keep = true;
                if (!folder.ReleaseChild())
                    return;

                // The final release closes the listing handle before removing the directory.
                folder.View.Dispose();
                keep = folder.Keep || stop.IsCancellationRequested;
                try
                {
                    if (!keep)
                    {
                        var removal = folder.IsCleanup ? EntryDelete.OpenedRemoval.EmptyAncestor : EntryDelete.OpenedRemoval.Ordinary;
                        var outcome = walk._delete.RemoveOpened(folder.Entry, folder.Row.Attributes, stop.Token, removal);
                        keep = outcome is not DeleteOutcome.Accepted;
                        Record(outcome, folder.Parent, folder.Row, isEmptied: true);
                    }
                }
                catch (OperationCanceledException) when (stop.IsCancellationRequested)
                {
                    keep = true;
                }
                catch (Exception error)
                {
                    keep = true;
                    Fail(error);
                }
                finally
                {
                    folder.Entry.Dispose();
                }

                folder = folder.Parent;
            }
        }

        private void Record(DeleteOutcome result, Folder? parent, FolderEntry row, bool isEmptied = false)
        {
            if (result is DeleteOutcome.Accepted)
            {
                Publish(default(DeleteProgress).Add(row));
                Finish(parent, row);
                return;
            }

            if (parent is not null)
                parent.Keep = true;
            _issues.Enqueue(new DeleteIssue(PathOf(parent, row), result) { IsEmptied = isEmptied });
        }

        // Only a run that finishes an earlier Delete says which of its entries are gone, because that run has few of them.
        private void Finish(Folder? parent, FolderEntry row)
        {
            if (walk.Unfinished is not { } unfinished)
                return;
            var entry = PathOf(parent, row);
            var path = Path.Join(unfinished.Folder, entry);
            if (unfinished.Entries.Named(path) is not null || unfinished.Entries.IsEmptied(path))
                _finished.Enqueue(entry);
        }

        private static string PathOf(Folder? parent, FolderEntry row)
        {
            var names = new Stack<string>();
            names.Push(row.Name);
            for (var folder = parent; folder is not null; folder = folder.Parent)
                names.Push(folder.Row.Name);
            return string.Join(Path.DirectorySeparatorChar, names);
        }

        private void Publish(DeleteProgress deleted)
        {
            if (deleted.Items != 0)
                progress.Update(deleted, static (current, batch) => current.Add(batch));
        }

        private void Fail(Exception error)
        {
            if (Interlocked.CompareExchange(ref _fault, ExceptionDispatchInfo.Capture(error), null) is null)
                stop.Cancel();
        }
    }

    private abstract record Job(Folder? Parent);
    private sealed record Roots(IEnumerable<DeleteRoot> Entries, ImmutableDictionary<DeleteRoot, DeleteBranch.Split>? Branches = null,
        ImmutableArray<ReleasedBranch> Released = default)
        : Job(Parent: null);
    private record Tree(Folder? Parent, FolderEntry Row, DeleteRoot? Root = null) : Job(Parent)
    {
        /// <summary>The path of a folder that only leads to the entries of <see cref="Unfinished"/>; null for one that goes
        /// with everything in it.</summary>
        internal string? Path { get; init; }
    }
    private sealed record SplitTree(Folder? Parent, FolderEntry Row, DeleteRoot? Root, DeleteBranch.Split Branch)
        : Tree(Parent, Row, Root);
    private sealed record CleanupTree(Folder? Parent, ReleasedBranch.Ancestor Branch)
        : Tree(Parent, Branch.Row, new DeleteRoot(Branch.Row, Branch.Identity));
    private sealed record Batch(Folder Folder, List<FolderEntry> Files) : Job(Folder);

    /// <summary>A file that another program holds. It keeps its folder, as a queued child does.</summary>
    private sealed record HeldFile(Folder? Folder, EntryHandle Entry, FolderEntry Row);

    private sealed class HeldFolder(DeleteRoot root)
    {
        internal DeleteRoot Root { get; } = root;
        internal EntryIdentity Identity { get; } = root.Identity ?? throw new InvalidOperationException("A held folder requires a captured identity.");
        internal ImmutableDictionary<string, DeleteBranch>.Builder Children { get; } =
            ImmutableDictionary.CreateBuilder<string, DeleteBranch>(StringComparer.OrdinalIgnoreCase);
        internal int Pending { get; set; }
        internal bool Keep { get; set; }
    }

    private sealed class Folder(Folder? parent, EntryHandle entry, EntryHandle view, FolderEntry row)
    {
        // The listing starts with one hold. Each queued child adds a hold of its own.
        private int _children = 1;
        private volatile bool _keep;

        internal Folder? Parent { get; } = parent;
        internal EntryHandle Entry { get; } = entry;
        internal EntryHandle View { get; } = view;
        internal FolderEntry Row { get; } = row;
        internal bool IsCleanup { get; init; }
        internal bool Keep { get => _keep; set => _keep = value; }

        internal void AddChild() => Interlocked.Increment(ref _children);
        internal bool ReleaseChild() => Interlocked.Decrement(ref _children) == 0;
    }
}
