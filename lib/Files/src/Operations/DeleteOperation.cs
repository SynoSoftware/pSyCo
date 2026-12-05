using System.Collections.Immutable;
using System.Runtime.Versioning;
using Syno.Index;

namespace Syno.Files;

internal sealed record DeleteSelection(FolderReference Folder, ImmutableArray<FolderEntry> Entries, ReviewedDelete? Review = null);

/// <summary>Schedules a captured folder selection for permanent Delete.</summary>
[SupportedOSPlatform("windows")]
internal sealed class DeleteOperation(OperationQueue queue, int workers, OperationRecovery? recovery = null, IndexClient? index = null)
{
    private const int InvalidName = 123;
    private static readonly TimeSpan EstimateTimeout = TimeSpan.FromSeconds(3);

    internal Operation<DeleteProgress, DeleteReport> Start(DeleteSelection selection, CancellationToken cancellationToken,
        CancellationToken laneToken) =>
        new((operation, stop) => RemoveAsync(selection, operation, stop), cancellationToken, laneToken)
        {
            Taken = Task.FromResult<TakenEntries?>(new(selection.Folder, selection.Entries))
        };

    internal Operation<DeleteProgress, DeleteReport> Continue(Guid id, CancellationToken token, CancellationToken laneToken)
    {
        var taken = new TaskCompletionSource<TakenEntries?>(TaskCreationOptions.RunContinuationsAsynchronously);
        return new((operation, stop) => ContinueAsync(id, operation, taken, stop), token, laneToken) { Taken = taken.Task };
    }

    private async Task<DeleteReport> RemoveAsync(DeleteSelection selection,
        Operation<DeleteProgress, DeleteReport> operation, CancellationToken cancellationToken)
    {
        var (folder, entries, review) = selection;
        var parentPath = folder.Path;
        if (cancellationToken.IsCancellationRequested || entries.IsDefaultOrEmpty)
            return new DeleteReport(0, 0, cancellationToken.IsCancellationRequested, []);

        var opened = EntryHandle.OpenParent(parentPath);
        if (opened is EntryOpen.Failed failure)
            return new DeleteReport(0, 0, cancellationToken.IsCancellationRequested,
                [new(parentPath, new DeleteOutcome.Failed(failure.WindowsError))]);

        List<DeleteRoot> roots = [];
        List<DeleteIssue> issues = [];
        try
        {
            using var parent = ((EntryOpen.Opened)opened).Entry;
            var volume = OperationVolume.Read(parent);
            if (cancellationToken.IsCancellationRequested)
                return new DeleteReport(0, 0, true, []);
            if (volume is null)
                return new DeleteReport(0, 0, false, [new(parentPath, new DeleteOutcome.VolumeUnavailable())]);
            EntryIdentity parentIdentity = default;
            if (recovery is not null || folder.Identity.HasValue)
            {
                var error = parent.ReadIdentity(out parentIdentity);
                if (error != 0)
                    return new DeleteReport(0, 0, false, [new(parentPath, new DeleteOutcome.Failed(error))]);
            }
            if (folder.Identity is { } expected && (volume.VolumeGuid != expected.Volume || parentIdentity.FileId != expected.FileId))
                return new DeleteReport(0, 0, false, [new(parentPath, new DeleteOutcome.Changed())]);

            var names = new HashSet<string>(StringComparer.Ordinal);
            List<string>? directories = index is null ? null : [];
            var hasFolders = false;
            foreach (var row in entries)
            {
                if (cancellationToken.IsCancellationRequested)
                    break;
                if (!names.Add(row.Name))
                    continue;

                var accepted = roots.Count;
                if (row.Identity is not { } listed)
                    Capture(parent, row, roots, issues);
                else if (recovery is null && review is null)
                    roots.Add(new DeleteRoot(row));
                else if (!WindowsPath.IsLeaf(row.Name))
                    issues.Add(new DeleteIssue(row.Name, new DeleteOutcome.Failed(InvalidName)));
                else if (volume.VolumeGuid is null)
                    issues.Add(new DeleteIssue(row.Name, new DeleteOutcome.VolumeUnavailable()));
                else if (volume.VolumeGuid != listed.Volume)
                    issues.Add(new DeleteIssue(row.Name, new DeleteOutcome.Changed()));
                else
                    roots.Add(new DeleteRoot(row, new EntryIdentity(parentIdentity.Volume,
                        unchecked((ulong)listed.FileId), (ulong)(listed.FileId >> 64))));

                if (row.IsDirectory && roots.Count != accepted)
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

            if (cancellationToken.IsCancellationRequested || roots.Count == 0)
                return new DeleteReport(0, 0, cancellationToken.IsCancellationRequested, issues.AsReadOnly());

            var rootCount = (ulong)roots.Count;
            if (!hasFolders)
                operation.Update(rootCount, static (progress, total) => progress with { EstimatedItems = total });
            else if (directories is { Count: > 0 } folderNames && index is { } client)
                operation.UpdateInBackground<ulong>(async stop =>
                {
                    var result = await client.ReadTreeTotalsAsync(parentPath, folderNames, EstimateTimeout, stop).ConfigureAwait(false);
                    return result is IndexOutcome<IndexedTreeTotals>.Available { Value.Items: var descendants } &&
                        descendants <= ulong.MaxValue - rootCount ? descendants + rootCount : null;
                }, static (progress, total) => progress with { EstimatedItems = total }, cancellationToken);

            using var record = recovery?.PrepareDelete(new(new(parentPath, parentIdentity), volume.Id, roots)
            {
                Holds = review?.SaveHolds(roots, cancellationToken),
                HeldChildren = review?.SaveChildren(roots, cancellationToken)
            }, cancellationToken);
            record?.ObserveRecord(operation.SetRecoveryRecord);
            var prepared = new Prepared(new(parentPath, parent), volume, roots, Continues: false) { Review = review };
            var report = await RunAsync(prepared, operation, record, cancellationToken).ConfigureAwait(false);
            if (issues.Count != 0)
            {
                issues.AddRange(report.Issues);
                report = report with { Issues = issues.AsReadOnly() };
            }
            return record?.Finish(report) ?? report;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new DeleteReport(0, 0, true, issues.AsReadOnly());
        }
        finally
        {
            foreach (var root in roots)
                root.Dispose();
        }
    }

    private async Task<DeleteReport> ContinueAsync(Guid id, Operation<DeleteProgress, DeleteReport> operation,
        TaskCompletionSource<TakenEntries?> taken, CancellationToken token)
    {
        try
        {
            token.ThrowIfCancellationRequested();
            var failure = recovery!.Claim(id, FileOperationKind.Delete, token, out var claimed);
            if (failure is not null)
                return new DeleteReport(0, 0, false, []) { Failure = failure };
            using var record = claimed!;
            record.ObserveRecord(operation.SetRecoveryRecord);
            var saved = (OperationRecovery.Saved.Delete)record.Intent;
            var path = saved.Source.Path;
            var opened = EntryHandle.OpenParent(path);
            if (opened is EntryOpen.Failed unavailable)
                return new DeleteReport(0, 0, false, [new(path, new DeleteOutcome.Failed(unavailable.WindowsError))]);
            using var parent = ((EntryOpen.Opened)opened).Entry;
            var error = parent.ReadIdentity(out var identity);
            if (error != 0)
                return new DeleteReport(0, 0, false, [new(path, new DeleteOutcome.Failed(error))]);
            if (identity != saved.Source.Identity)
                return new DeleteReport(0, 0, false, [new(path, new DeleteOutcome.Changed())]);

            var volume = OperationVolume.Read(parent);
            if (volume is null)
                return new DeleteReport(0, 0, false, [new(path, new DeleteOutcome.VolumeUnavailable())]);
            if (volume.Id != saved.SourceVolume)
                return new DeleteReport(0, 0, false, [new(path, new DeleteOutcome.Changed())]);

            var guid = volume.VolumeGuid;
            var folder = new FolderReference(path, guid is Guid local ? new FileIdentity(local, identity.FileId) : null);
            taken.TrySetResult(new(folder, saved.Roots.Select(root => guid is Guid localVolume && root.Identity is { } entry
                ? root.Row with { Identity = new FileIdentity(localVolume, entry.FileId) } : root.Row)));
            var prepared = new Prepared(new(path, parent), volume, saved.Roots, Continues: true)
            {
                Restored = saved.HasHolds ? RestoreHolds(saved, volume.VolumeGuid, token) : null
            };
            var report = await RunAsync(prepared, operation, record, token).ConfigureAwait(false);
            return record.Finish(report);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return new DeleteReport(0, 0, true, []);
        }
        finally
        {
            taken.TrySetResult(null);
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

    private async Task<DeleteReport> RunAsync(Prepared prepared, Operation<DeleteProgress, DeleteReport> operation,
        OperationRecovery.Lease? record, CancellationToken token)
    {
        if (recovery?.CheckLocation(prepared.Parent, prepared.Roots) is { } failure)
            return new DeleteReport(0, 0, false, []) { Failure = failure };
        var id = queue.Enqueue(OperationLane.Deletes, prepared.Volume.Devices, operation.Id);
        return await queue.RunAsync(id, async (work, stop) =>
        {
            try
            {
                if (record is not null && !prepared.Continues)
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
                return await new DeleteWalk(workers, work, prepared.Volume.VolumeGuid, prepared.Continues)
                    .RemoveAsync(prepared.Parent.Handle, prepared.Restored ?? prepared.Review?.Bind(prepared.Roots, stop) ?? new DeleteWork(prepared.Roots),
                        operation, stop).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                return new DeleteReport(0, 0, true, []);
            }
        }, token).ConfigureAwait(false);
    }

    private sealed record Prepared(EntryEdits.EditParent Parent, OperationVolume Volume, IReadOnlyList<DeleteRoot> Roots,
        bool Continues)
    {
        internal ReviewedDelete? Review { get; init; }
        internal DeleteWork? Restored { get; init; }
    }

    private static void Capture(EntryHandle parent, FolderEntry row, List<DeleteRoot> roots, List<DeleteIssue> issues)
    {
        var child = parent.OpenChild(row.Name, EntryAccess.Inspect);
        if (child is EntryOpen.Failed unavailable)
        {
            issues.Add(new DeleteIssue(row.Name, new DeleteOutcome.Failed(unavailable.WindowsError)));
            return;
        }

        var selected = ((EntryOpen.Opened)child).Entry;
        var retained = false;
        try
        {
            var error = selected.ReadIdentity(out var identity);
            if (error != 0)
                issues.Add(new DeleteIssue(row.Name, new DeleteOutcome.Failed(error)));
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
