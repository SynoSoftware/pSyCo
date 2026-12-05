using System.Collections.Immutable;
using System.Runtime.Versioning;

namespace Syno.Files;

internal sealed record DeleteWork(IReadOnlyList<DeleteRoot> Ready, ImmutableArray<HeldDelete> Held = default)
{
    internal ImmutableDictionary<DeleteRoot, DeleteBranch.Split>? Branches { get; init; }
    internal ImmutableArray<ReleasedBranch> Released { get; init; }
}

internal abstract record DeleteBranch
{
    internal sealed record Held : DeleteBranch;
    internal sealed record Split(ImmutableDictionary<string, DeleteBranch> Children) : DeleteBranch;
}

internal record ReleasedBranch(FolderEntry Row, EntryIdentity Identity)
{
    internal TransferReport.Replacement? Replacement { get; init; }

    internal sealed record Ancestor(FolderEntry Row, EntryIdentity Identity, ImmutableArray<ReleasedBranch> Children)
        : ReleasedBranch(Row, Identity)
    {
        internal bool Keep { get; init; }
    }
}

internal sealed record HeldDelete(IReadOnlyList<DeleteRoot> Roots, ImmutableArray<TransferDependency> Transfers)
{
    // Groups under one selected folder share its captured root.
    internal DeleteRoot? Parent { get; init; }

    internal bool TryRelease(DeleteRoot root, CancellationToken token)
    {
        foreach (var dependency in Transfers)
        {
            if (!dependency.MayDelete(root.Row, token))
                return false;
        }

        if (root.Row.Identity is { } selected)
            root.Replacement = FindReplacement(root, selected);
        return true;
    }

    private TransferReport.Replacement? FindReplacement(DeleteRoot root, FileIdentity selected)
    {
        TransferReport.Replacement? latest = null;
        var current = root.Identity;
        var fileId = selected.FileId;
        for (var step = 0; step < Transfers.Length; step++)
        {
            TransferReport.Replacement? next = null;
            foreach (var transfer in Transfers)
            {
                if (transfer.FindReplacement(root.Row.Name) is not { } replaced || replaced.Before.FileId != fileId ||
                    current is { } held && replaced.Before != held)
                    continue;
                if (next is not null && next.After != replaced.After)
                    return null;
                next = replaced;
            }
            if (next is null)
                break;
            if (next.After.FileId == selected.FileId)
                return null;
            latest = next;
            current = next.After;
            fileId = next.After.FileId;
        }
        return latest;
    }
}

internal abstract class TransferDependency(TransferBlocker blocker, Task completion)
{
    internal TransferBlocker Blocker { get; } = blocker;
    internal Task Completion { get; } = completion;
    internal OperationRecovery.SavedDependency? Recovery { get; init; }

    internal abstract bool MayDelete(FolderEntry entry, CancellationToken token);

    internal virtual TransferReport.Replacement? FindReplacement(string name) => null;

    internal sealed class Write(TransferBlocker blocker, Task<TransferReport> completion, UInt128 folderId)
        : TransferDependency(blocker, completion)
    {
        internal override bool MayDelete(FolderEntry entry, CancellationToken token) => true;

        internal override TransferReport.Replacement? FindReplacement(string name) => Completion.IsCompletedSuccessfully
            ? ((Task<TransferReport>)Completion).GetAwaiter().GetResult().Replacements?.GetValueOrDefault(new(folderId, name)) : null;
    }

    /// <summary>Matches completed files in a captured, direct source selection by name and identity.</summary>
    [SupportedOSPlatform("windows")]
    internal sealed class Read(TransferBlocker blocker, Task<TransferReport> completion, TransferSource.Selection source)
        : TransferDependency(blocker, completion)
    {
        private Dictionary<string, ReadFile>? _files;

        internal override bool MayDelete(FolderEntry entry, CancellationToken token)
        {
            if (entry.IsDirectory || (entry.Attributes & FileAttributes.ReparsePoint) != 0 ||
                entry.Identity is not { } identity || !Completion.IsCompletedSuccessfully)
                return false;

            _files ??= ReadCompleted(token);
            return _files.TryGetValue(entry.Name, out var file) && file.Copied && file.Identity == identity;
        }

        private Dictionary<string, ReadFile> ReadCompleted(CancellationToken token)
        {
            var files = new Dictionary<string, ReadFile>(StringComparer.Ordinal);
            if (EntryEdits.NormalizeParent(source.Path) is not { } path)
                return files;

            foreach (var row in source.Entries)
            {
                token.ThrowIfCancellationRequested();
                var file = !row.IsDirectory && (row.Attributes & FileAttributes.ReparsePoint) == 0 ? row.Identity : null;
                if (!files.TryAdd(row.Name, new ReadFile(file, Copied: false)))
                    files[row.Name] = default;
            }
            if (files.Count == 0)
                return files;

            var parent = Path.TrimEndingDirectorySeparator(path);
            var names = files.GetAlternateLookup<ReadOnlySpan<char>>();
            var unconfirmed = files.Count;
            var report = ((Task<TransferReport>)Completion).GetAwaiter().GetResult();
            foreach (var item in report.Details)
            {
                token.ThrowIfCancellationRequested();
                if (item is not TransferItem.Edit { Outcome: EntryEditOutcome.Applied })
                    continue;
                var directory = Path.TrimEndingDirectorySeparator(Path.GetDirectoryName(item.Source.AsSpan()));
                if (!directory.Equals(parent.AsSpan(), StringComparison.Ordinal))
                    continue;
                if (!names.TryGetValue(Path.GetFileName(item.Source.AsSpan()), out var name, out var file) ||
                    !file.Identity.HasValue || file.Copied)
                    continue;
                files[name] = file with { Copied = true };
                if (--unconfirmed == 0)
                    break;
            }
            return files;
        }

        private readonly record struct ReadFile(FileIdentity? Identity, bool Copied);
    }

    [SupportedOSPlatform("windows")]
    internal sealed class Restored(OperationRecovery.SavedDependency dependency, Task<OperationRecovery.CompletedTransfer?> decision,
        EntryIdentity parent) : TransferDependency(new(dependency.Transfer), decision)
    {
        private TransferDependency? _resolved;

        internal override bool MayDelete(FolderEntry entry, CancellationToken token) =>
            dependency.Access == OperationRecovery.TransferAccess.Write || Resolve()?.MayDelete(entry, token) == true;

        internal override TransferReport.Replacement? FindReplacement(string name) =>
            dependency.Access == OperationRecovery.TransferAccess.Write ? Resolve()?.FindReplacement(name) : null;

        private TransferDependency? Resolve()
        {
            if (_resolved is not null)
                return _resolved;
            if (!Completion.IsCompletedSuccessfully ||
                ((Task<OperationRecovery.CompletedTransfer?>)Completion).GetAwaiter().GetResult() is not { } completed)
                return null;

            return _resolved = dependency.Access switch
            {
                OperationRecovery.TransferAccess.Write when completed.DestinationParent.Volume == parent.Volume =>
                    new Write(Blocker, Task.FromResult(completed.Report), parent.FileId),
                OperationRecovery.TransferAccess.Read when completed.SourceParent == parent && completed.Source is TransferSource.Selection source =>
                    new Read(Blocker, Task.FromResult(completed.Report), source),
                _ => null
            };
        }
    }
}
