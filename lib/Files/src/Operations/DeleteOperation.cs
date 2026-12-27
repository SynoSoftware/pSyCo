using System.Collections.Immutable;
using Syno.Index;

namespace Syno.Files;

/// <param name="Folders">The selected entries by the folder that holds them, each folder once.</param>
/// <param name="Review">The accepted overlap review of a selection from one folder.</param>
internal sealed record DeleteSelection(ImmutableArray<SourceFolder> Folders, ReviewedDelete? Review = null)
{
    /// <summary>The only entries to delete below the selected ones, when this run finishes an earlier Delete.</summary>
    internal EntryPaths? Unfinished { get; init; }

    /// <summary>What the first run of the Delete left, when it has a recovery record.</summary>
    internal DeleteLeftovers? Leftovers { get; init; }

    /// <summary>Has Windows ask the person, for a run as administrator; null for an ordinary run.</summary>
    internal Func<CancellationToken, Task<(Administrator.Session?, int)>>? Ask { get; init; }
}

/// <summary>What a Delete with a recovery record left. The later runs of the Delete and the skips of the person share it, and the
/// record is needed until nothing is left.</summary>
internal sealed class DeleteLeftovers(Guid record, IEnumerable<string> entries)
{
    private readonly Lock _gate = new();
    private readonly HashSet<string> _entries = new(entries, StringComparer.OrdinalIgnoreCase);

    internal Guid Record => record;

    /// <param name="settled">Entries that are deleted now, or that the person gave up.</param>
    /// <param name="left">What a later run could not do. A folder above entries that are still left adds nothing to them.</param>
    /// <returns>Whether nothing is left, so the record is not needed any more.</returns>
    internal bool Settle(IEnumerable<string> settled, IEnumerable<string> left)
    {
        lock (_gate)
        {
            _entries.ExceptWith(settled);
            var still = new EntryPaths(_entries);
            _entries.UnionWith(left.Where(path => !still.IsAbove(path)));
            return _entries.Count == 0;
        }
    }
}

/// <summary>Schedules a captured selection of one or more folders for permanent Delete.</summary>
internal sealed class DeleteOperation(OperationQueue queue, int workers, OperationRecovery? recovery = null, IndexClient? index = null)
{
    private const int InvalidName = 123;
    private static readonly TimeSpan EstimateTimeout = TimeSpan.FromSeconds(3);

    internal Operation<DeleteProgress, DeleteReport> Start(DeleteSelection selection, CancellationToken cancellationToken,
        CancellationToken laneToken) =>
        new((operation, stop) => RemoveAsync(selection, operation, stop), cancellationToken, laneToken)
        {
            Taken = Task.FromResult<TakenEntries?>(new(selection.Folders))
        };

    internal Operation<DeleteProgress, DeleteReport> Continue(Guid id, CancellationToken token, CancellationToken laneToken)
    {
        var taken = new TaskCompletionSource<TakenEntries?>(TaskCreationOptions.RunContinuationsAsynchronously);
        return new((operation, stop) => ContinueAsync(id, operation, taken, stop), token, laneToken) { Taken = taken.Task };
    }

    private async Task<DeleteReport> RemoveAsync(DeleteSelection selection,
        Operation<DeleteProgress, DeleteReport> operation, CancellationToken cancellationToken)
    {
        var review = selection.Review;
        ImmutableArray<SourceFolder> folders = [.. selection.Folders.Where(static folder => !folder.Entries.IsDefaultOrEmpty)];
        if (cancellationToken.IsCancellationRequested || folders.IsEmpty)
            return new DeleteReport(0, 0, cancellationToken.IsCancellationRequested, []);

        Administrator.Session? administrator = null;
        if (selection.Ask is { } ask)
        {
            int refused;
            operation.Update(true, static (progress, asks) => progress with { AwaitsPermission = asks });
            try
            {
                (administrator, refused) = await ask(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                refused = Administrator.Cancelled;
            }
            operation.Update(false, static (progress, asks) => progress with { AwaitsPermission = asks });
            if (administrator is null)
                return new DeleteReport(0, 0, refused == Administrator.Cancelled, [])
                {
                    Failure = refused == Administrator.Cancelled ? null : new EntryEditOutcome.Refused(Environment.ProcessPath!, refused),
                    RecoveryId = selection.Leftovers?.Record, Leftovers = selection.Leftovers
                };
        }
        await using var process = administrator;
        if (selection.Leftovers is not null)
            operation.SetRecoveryRecord(true);

        // A folder that cannot be read is reported, and the other folders still run.
        List<PreparedFolder> prepared = [];
        List<DeleteIssue> issues = [];
        try
        {
            if (administrator is not null)
                return Settle(await FollowAsync(administrator, folders, operation, cancellationToken).ConfigureAwait(false)).From(folders);
            foreach (var folder in folders)
            {
                if (cancellationToken.IsCancellationRequested)
                    break;
                if (Prepare(folder) is { } ready)
                    prepared.Add(ready);
            }
            if (cancellationToken.IsCancellationRequested || prepared.Count == 0)
                return Settle(new DeleteReport(0, 0, cancellationToken.IsCancellationRequested, issues.AsReadOnly())).From(folders);

            // A finishing run has no record of its own, because a record names whole selected entries. The earlier run's
            // record says what is left until this run has finished it.
            var finishes = selection.Unfinished is not null;
            if (!finishes)
                Estimate(prepared, operation, cancellationToken);
            using var record = finishes ? null : recovery?.PrepareDelete(new([.. prepared.Select(static folder => folder.Save())])
            {
                Holds = review?.SaveHolds(prepared[0].Roots, cancellationToken),
                HeldChildren = review?.SaveChildren(prepared[0].Roots, cancellationToken)
            }, cancellationToken);
            record?.ObserveRecord(operation.SetRecoveryRecord);
            var report = await RunAsync(prepared, review, restored: null, selection.Unfinished, continues: false, operation, record,
                cancellationToken).ConfigureAwait(false);
            report = WithIssues(report, issues);
            report = record?.Finish(report) ?? report;
            return Settle(report).From(folders);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new DeleteReport(0, 0, true, issues.AsReadOnly());
        }
        finally
        {
            foreach (var folder in prepared)
                folder.Dispose();
        }

        // Says which entries of the earlier Delete are gone, and retires its record once nothing is left.
        DeleteReport Settle(DeleteReport report)
        {
            if (selection.Unfinished is not { } wanted)
                return report;
            string[] left = [.. report.Issues.Select(static issue => issue.Path)];
            var settled = report.Finished;
            // The walk names what it deleted. One that reached the end has also met every entry that was gone already.
            if (report is { Stopped: false, Failure: null })
            {
                var paths = new EntryPaths(left);
                var deleted = settled.ToHashSet(StringComparer.OrdinalIgnoreCase);
                settled = [.. wanted.All.Where(entry => deleted.Contains(entry) || !paths.Covers(entry))];
                // What is left in a folder takes the folder's place in the list, but the folder is not gone.
                report = report with { Finished = [.. settled.Where(entry => deleted.Contains(entry) || !paths.IsAbove(entry))] };
            }
            if (selection.Leftovers is not { } leftovers)
                return report;
            // A stopped run can have left an emptied folder that no list names.
            if (!leftovers.Settle(settled, left) || report.Stopped)
                return report with { RecoveryId = leftovers.Record, Leftovers = leftovers };
            recovery?.Supersede(leftovers.Record);
            return report;
        }

        PreparedFolder? Prepare(SourceFolder source)
        {
            var parentPath = source.Folder.Path;
            var opened = EntryHandle.OpenParent(parentPath);
            if (opened is EntryOpen.Failed failure)
            {
                const int accessDenied = 5;
                // An administrator can delete the entries, so each one is listed for a retry.
                issues.AddRange((failure.WindowsError == accessDenied ? source.Entries.Select(entry => Path.Join(parentPath, entry.Name)) : [parentPath])
                    .Select(path => new DeleteIssue(path, new DeleteOutcome.Failed(failure.WindowsError))));
                return null;
            }

            var parent = ((EntryOpen.Opened)opened).Entry;
            List<DeleteRoot> roots = [];
            var accepted = false;
            try
            {
                var volume = OperationVolume.Read(parent);
                if (volume is null)
                {
                    issues.Add(new(parentPath, new DeleteOutcome.VolumeUnavailable()));
                    return null;
                }
                EntryIdentity parentIdentity = default;
                if (recovery is not null || source.Folder.Identity.HasValue)
                {
                    var error = parent.ReadIdentity(out parentIdentity);
                    if (error != 0)
                    {
                        issues.Add(new(parentPath, new DeleteOutcome.Failed(error)));
                        return null;
                    }
                }
                if (source.Folder.Identity is { } expected &&
                    (volume.VolumeGuid != expected.Volume || parentIdentity.FileId != expected.FileId))
                {
                    issues.Add(new(parentPath, new DeleteOutcome.Changed()));
                    return null;
                }

                var names = new HashSet<string>(StringComparer.Ordinal);
                List<string>? directories = index is null ? null : [];
                var hasFolders = false;
                foreach (var row in source.Entries)
                {
                    if (cancellationToken.IsCancellationRequested)
                        return null;
                    if (!names.Add(row.Name))
                        continue;

                    var count = roots.Count;
                    var path = Path.Join(parentPath, row.Name);
                    if (row.Identity is not { } listed)
                    {
                        // A folder's identity protects everything inside it. A file goes by its name, without a look at it first.
                        if (row.IsDirectory)
                            Capture(parent, row, path, roots, issues, acceptsAbsent: selection.Unfinished is not null);
                        else if (WindowsPath.IsLeaf(row.Name))
                            roots.Add(new DeleteRoot(row));
                        else
                            issues.Add(new DeleteIssue(path, new DeleteOutcome.Failed(InvalidName)));
                    }
                    else if (recovery is null && review is null)
                        roots.Add(new DeleteRoot(row));
                    else if (!WindowsPath.IsLeaf(row.Name))
                        issues.Add(new DeleteIssue(path, new DeleteOutcome.Failed(InvalidName)));
                    else if (volume.VolumeGuid is null)
                        issues.Add(new DeleteIssue(path, new DeleteOutcome.VolumeUnavailable()));
                    else if (volume.VolumeGuid != listed.Volume)
                        issues.Add(new DeleteIssue(path, new DeleteOutcome.Changed()));
                    else
                        roots.Add(new DeleteRoot(row, new EntryIdentity(parentIdentity.Volume,
                            unchecked((ulong)listed.FileId), (ulong)(listed.FileId >> 64))));

                    if (row.IsDirectory && roots.Count != count)
                    {
                        hasFolders = true;
                        if (directories is not null)
                        {
                            if (directories.Count == IndexClient.FolderSizeNameLimit ||
                                (row.Attributes & FileAttributes.ReparsePoint) != 0 || !WindowsPath.IsLeaf(row.Name))
                                directories = null;
                            else
                                directories.Add(row.Name);
                        }
                    }
                }
                if (roots.Count == 0)
                    return null;
                accepted = true;
                return new PreparedFolder(new(parentPath, parent), volume, parentIdentity, roots)
                {
                    Directories = hasFolders ? directories : []
                };
            }
            finally
            {
                if (!accepted)
                {
                    foreach (var root in roots)
                        root.Dispose();
                    parent.Dispose();
                }
            }
        }
    }

    /// <summary>Publishes the planned item count: the selected entries and, from the index, everything inside selected folders.</summary>
    /// <remarks>Without a count for every folder, the Delete shows no planned count.</remarks>
    private void Estimate(List<PreparedFolder> folders, Operation<DeleteProgress, DeleteReport> operation, CancellationToken token)
    {
        ulong selected = 0;
        List<PreparedFolder> lookups = [];
        foreach (var folder in folders)
        {
            selected += (ulong)folder.Roots.Count;
            if (folder.Directories is null)
                return;
            if (folder.Directories.Count != 0)
                lookups.Add(folder);
        }

        if (lookups.Count == 0)
            operation.Update(selected, static (progress, total) => progress with { EstimatedItems = total });
        else if (index is { } client)
            operation.UpdateInBackground<ulong>(async stop =>
            {
                var total = selected;
                foreach (var folder in lookups)
                {
                    var result = await client.ReadTreeTotalsAsync(folder.Parent.Path, folder.Directories!, EstimateTimeout, stop)
                        .ConfigureAwait(false);
                    if (result is not IndexOutcome<IndexedTreeTotals>.Available { Value.Items: var descendants } ||
                        descendants > ulong.MaxValue - total)
                        return null;
                    total += descendants;
                }
                return total;
            }, static (progress, total) => progress with { EstimatedItems = total }, token);
    }

    private async Task<DeleteReport> ContinueAsync(Guid id, Operation<DeleteProgress, DeleteReport> operation,
        TaskCompletionSource<TakenEntries?> taken, CancellationToken token)
    {
        List<PreparedFolder> prepared = [];
        try
        {
            token.ThrowIfCancellationRequested();
            var failure = recovery!.Claim(id, FileOperationKind.Delete, token, out var claimed);
            if (failure is not null)
                return new DeleteReport(0, 0, false, []) { Failure = failure };
            using var record = claimed!;
            record.ObserveRecord(operation.SetRecoveryRecord);
            var saved = (OperationRecovery.Saved.Delete)record.Intent;

            // A folder that changed or cannot be read is reported, and the other folders still run.
            List<DeleteIssue> issues = [];
            var entries = ImmutableArray.CreateBuilder<SourceFolder>(saved.Folders.Length);
            foreach (var folder in saved.Folders)
            {
                var path = folder.Root.Path;
                var opened = EntryHandle.OpenParent(path);
                if (opened is EntryOpen.Failed unavailable)
                {
                    issues.Add(new(path, new DeleteOutcome.Failed(unavailable.WindowsError)));
                    continue;
                }
                var parent = ((EntryOpen.Opened)opened).Entry;
                var error = parent.ReadIdentity(out var identity);
                var volume = error == 0 && identity == folder.Root.Identity ? OperationVolume.Read(parent) : null;
                DeleteOutcome? refused = error != 0 ? new DeleteOutcome.Failed(error)
                    : identity != folder.Root.Identity ? new DeleteOutcome.Changed()
                    : volume is null ? new DeleteOutcome.VolumeUnavailable()
                    : volume.Id != folder.Volume ? new DeleteOutcome.Changed() : null;
                if (refused is not null)
                {
                    parent.Dispose();
                    issues.Add(new(path, refused));
                    continue;
                }

                var guid = volume!.VolumeGuid;
                entries.Add(new(new FolderReference(path, guid is Guid local ? new FileIdentity(local, identity.FileId) : null),
                    [.. folder.Roots.Select(root => guid is Guid localVolume && root.Identity is { } entry
                        ? root.Row with { Identity = new FileIdentity(localVolume, entry.FileId) } : root.Row)]));
                prepared.Add(new PreparedFolder(new(path, parent), volume, identity, folder.Roots));
            }
            taken.TrySetResult(entries.Count == 0 ? null : new(entries.ToImmutable()));
            if (prepared.Count == 0)
                return new DeleteReport(0, 0, false, issues.AsReadOnly());

            var restored = saved.HasHolds ? RestoreHolds(saved, prepared[0].Volume.VolumeGuid, token) : null;
            var report = await RunAsync(prepared, review: null, restored, unfinished: null, continues: true, operation, record, token)
                .ConfigureAwait(false);
            return record.Finish(WithIssues(report, issues)).From(entries.ToImmutable());
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return new DeleteReport(0, 0, true, []);
        }
        finally
        {
            taken.TrySetResult(null);
            foreach (var folder in prepared)
                folder.Parent.Handle.Dispose();
        }
    }

    private DeleteWork RestoreHolds(OperationRecovery.Saved.Delete saved, Guid? volume, CancellationToken token)
    {
        var ready = new List<DeleteRoot>();
        var held = ImmutableArray.CreateBuilder<HeldDelete>();
        var decisions = new Dictionary<HeldTransfer, TransferDependency>();
        for (var index = 0; index < saved.Roots.Count; index++)
        {
            token.ThrowIfCancellationRequested();
            var root = saved.Roots[index];
            if (saved.HeldChildren?.TryGetValue(index, out var children) == true)
            {
                var parent = root.Identity!.Value;
                foreach (var child in children)
                {
                    token.ThrowIfCancellationRequested();
                    held.Add(new HeldDelete([Identify(child.Row, child.Identity)], Dependencies(child.Transfers, parent)) { Parent = root });
                }
            }
            else if (saved.Holds?.TryGetValue(index, out var links) == true)
                held.Add(new HeldDelete([Identify(root.Row, root.Identity!.Value)], Dependencies(links, saved.Source.Identity)));
            else
                ready.Add(root);
        }
        return new DeleteWork(ready, held.ToImmutable());

        DeleteRoot Identify(FolderEntry row, EntryIdentity identity) =>
            new(volume is { } id ? row with { Identity = new FileIdentity(id, identity.FileId) } : row, identity);

        ImmutableArray<TransferDependency> Dependencies(ImmutableArray<OperationRecovery.SavedDependency> links, EntryIdentity parent)
        {
            var dependencies = ImmutableArray.CreateBuilder<TransferDependency>(links.Length);
            foreach (var link in links)
            {
                var key = new HeldTransfer(link, parent);
                if (!decisions.TryGetValue(key, out var dependency))
                {
                    dependency = new TransferDependency.Restored(link, recovery!.ObserveTransfer(link.Transfer), parent);
                    decisions.Add(key, dependency);
                }
                dependencies.Add(dependency);
            }
            return dependencies.MoveToImmutable();
        }
    }

    private readonly record struct HeldTransfer(OperationRecovery.SavedDependency Link, EntryIdentity Parent);

    /// <summary>Removes every folder's entries in one turn that holds the devices of all their volumes.</summary>
    /// <param name="review">The overlap review of a Delete of one folder.</param>
    /// <param name="restored">The saved holds of a Delete of one folder.</param>
    /// <param name="unfinished">The only entries to delete, when the run finishes an earlier Delete.</param>
    private async Task<DeleteReport> RunAsync(IReadOnlyList<PreparedFolder> folders, ReviewedDelete? review, DeleteWork? restored,
        EntryPaths? unfinished, bool continues, Operation<DeleteProgress, DeleteReport> operation, OperationRecovery.Lease? record,
        CancellationToken token)
    {
        foreach (var folder in folders)
        {
            if (recovery?.CheckLocation(folder.Parent, folder.Roots) is { } failure)
                return new DeleteReport(0, 0, false, []) { Failure = failure };
        }
        var id = queue.Enqueue(OperationLane.Deletes, folders.SelectMany(static folder => folder.Volume.Devices), operation.Id);
        return await queue.RunAsync(id, async (work, stop) =>
        {
            try
            {
                if (record is not null && !continues)
                {
                    if (!await queue.EnterWorkAsync(work.Turn, stop).ConfigureAwait(false))
                        return new DeleteReport(0, 0, true, []);
                    try
                    {
                        if (record.BeforeChange(stop) is { } saveFailure)
                            return new DeleteReport(0, 0, false, []) { Failure = saveFailure };
                    }
                    finally
                    {
                        queue.LeaveWork(work.Turn);
                    }
                }

                if (folders is [var only])
                {
                    var removed = await Walk(only).RemoveAsync(only.Parent.Handle,
                        restored ?? review?.Bind(only.Roots, stop) ?? new DeleteWork(only.Roots), operation, stop).ConfigureAwait(false);
                    return removed with { Issues = [.. IssuesOf(only, removed)], Finished = [.. FinishedBy(only, removed)] };
                }

                List<DeleteIssue> issues = [];
                List<string> finished = [];
                var stopped = false;
                foreach (var folder in folders)
                {
                    var report = await Walk(folder).RemoveAsync(folder.Parent.Handle, new DeleteWork(folder.Roots), operation, stop)
                        .ConfigureAwait(false);
                    issues.AddRange(IssuesOf(folder, report));
                    finished.AddRange(FinishedBy(folder, report));
                    stopped = report.Stopped;
                    if (stopped)
                        break;
                }
                var counts = operation.ReadProgress().Progress;
                return new DeleteReport(counts.Items, counts.Bytes, stopped || stop.IsCancellationRequested, issues.AsReadOnly())
                {
                    Finished = finished
                };

                static IEnumerable<DeleteIssue> IssuesOf(PreparedFolder folder, DeleteReport report) =>
                    report.Issues.Select(issue => issue with { Path = Path.Join(folder.Parent.Path, issue.Path) });

                static IEnumerable<string> FinishedBy(PreparedFolder folder, DeleteReport report) =>
                    report.Finished.Select(entry => Path.Join(folder.Parent.Path, entry));

                DeleteWalk Walk(PreparedFolder folder) => new(workers, work, folder.Volume.VolumeGuid, continues)
                {
                    Unfinished = unfinished is null ? null : (unfinished, folder.Parent.Path)
                };
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                return new DeleteReport(0, 0, true, []);
            }
        }, token).ConfigureAwait(false);
    }

    /// <summary>Holds the drives while the second process deletes. Windows can refuse this process the folders, so only the second one
    /// opens them.</summary>
    private async Task<DeleteReport> FollowAsync(Administrator.Session administrator, ImmutableArray<SourceFolder> folders,
        Operation<DeleteProgress, DeleteReport> operation, CancellationToken token)
    {
        List<DeviceId> devices = [];
        foreach (var folder in folders)
        {
            if (FolderPlace.Find(folder.Folder.Path) is not { } place)
                return new DeleteReport(0, 0, false, []) { Failure = new EntryEditOutcome.UnresolvedPath(folder.Folder.Path) };
            devices.AddRange(place.Volume.Devices);
        }
        var turn = queue.Enqueue(OperationLane.Deletes, devices, operation.Id);
        return await queue.RunAsync(turn, async (work, stop) =>
        {
            var end = await administrator.RunAsync(work, answers: null,
                told => operation.Update(told.Delete!.Value, static (_, progress) => progress), stop).ConfigureAwait(false);
            return end?.EndedDelete?.Report ?? new DeleteReport(0, 0, administrator.Lost is null, []) { Failure = administrator.Lost };
        }, token).ConfigureAwait(false);
    }

    private static DeleteReport WithIssues(DeleteReport report, List<DeleteIssue> issues)
    {
        if (issues.Count == 0)
            return report;
        issues.AddRange(report.Issues);
        return report with { Issues = issues.AsReadOnly() };
    }

    /// <param name="Directories">The selected folders' names for the index's count; null when the count cannot be read.</param>
    private sealed record PreparedFolder(EntryEdits.EditParent Parent, OperationVolume Volume, EntryIdentity Identity,
        IReadOnlyList<DeleteRoot> Roots) : IDisposable
    {
        internal List<string>? Directories { get; init; } = [];

        internal OperationRecovery.SavedDeleteFolder Save() => new(new(Parent.Path, Identity), Volume.Id, Roots);

        public void Dispose()
        {
            foreach (var root in Roots)
                root.Dispose();
            Parent.Handle.Dispose();
        }
    }

    /// <param name="acceptsAbsent">A folder that is gone is done.</param>
    private static void Capture(EntryHandle parent, FolderEntry row, string path, List<DeleteRoot> roots, List<DeleteIssue> issues, bool acceptsAbsent)
    {
        const int fileNotFound = 2;
        var child = parent.OpenChild(row.Name, EntryAccess.Inspect);
        if (child is EntryOpen.Failed unavailable)
        {
            if (acceptsAbsent && unavailable.WindowsError == fileNotFound)
                return;
            issues.Add(new DeleteIssue(path, new DeleteOutcome.Failed(unavailable.WindowsError)));
            return;
        }

        var selected = ((EntryOpen.Opened)child).Entry;
        var retained = false;
        try
        {
            var error = selected.ReadIdentity(out var identity);
            if (error != 0)
                issues.Add(new DeleteIssue(path, new DeleteOutcome.Failed(error)));
            else
            {
                // Keep the ID pinned until the walk verifies its own handle.
                roots.Add(new DeleteRoot(row, identity, selected));
                retained = true;
            }
        }
        finally
        {
            if (!retained)
                selected.Dispose();
        }
    }
}
