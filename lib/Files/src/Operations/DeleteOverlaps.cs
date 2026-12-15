using System.Collections;
using System.Collections.Immutable;
using System.Runtime.Versioning;

namespace Syno.Files;

/// <param name="Transfer">The transfer of this session; null for an interrupted one, which <see cref="Interrupted"/> names.</param>
public sealed record DeleteTransferOverlap(OperationId? Transfer, FileOperationKind Kind, string Destination, int SelectedEntries)
{
    /// <summary>The interrupted transfer, as <see cref="InterruptedOperation.Id"/> names it, that waits for Continue or Dismiss.</summary>
    public Guid? Interrupted { get; init; }
}

public sealed record DeleteOverlaps(int SelectedEntries, ImmutableArray<DeleteTransferOverlap> Transfers)
{
    internal ReviewedDelete? Reviewed { get; init; }
    public bool CanQueue => Reviewed?.IsAvailable == true;
}

internal sealed class ReviewedDelete(FileOperations session, FolderReference folder, ImmutableArray<FolderEntry> entries,
    ImmutableDictionary<string, ImmutableArray<TransferDependency>> holds)
{
    private int _accepted;
    internal FileOperations Session { get; } = session;
    internal FolderReference Folder { get; } = folder;
    internal ImmutableArray<FolderEntry> Entries { get; } = entries;
    internal IReadOnlyDictionary<string, Dictionary<string, ReviewedChild>>? Children { get; init; }
    internal bool IsAvailable => Volatile.Read(ref _accepted) == 0;
    internal bool TryAccept() => Interlocked.Exchange(ref _accepted, 1) == 0;

    internal IReadOnlyDictionary<int, ImmutableArray<OperationRecovery.SavedDependency>> SaveHolds(
        IReadOnlyList<DeleteRoot> roots, CancellationToken token)
    {
        var saved = new Dictionary<int, ImmutableArray<OperationRecovery.SavedDependency>>();
        for (var index = 0; index < roots.Count; index++)
        {
            token.ThrowIfCancellationRequested();
            if (!holds.TryGetValue(roots[index].Row.Name, out var transfers))
                continue;
            saved.Add(index, SaveDependencies(transfers));
        }
        return saved;
    }

    internal IReadOnlyDictionary<int, ImmutableArray<OperationRecovery.SavedChild>>? SaveChildren(IReadOnlyList<DeleteRoot> roots,
        CancellationToken token)
    {
        if (Children is null || Children.Count == 0)
            return null;

        var saved = new Dictionary<int, ImmutableArray<OperationRecovery.SavedChild>>();
        for (var index = 0; index < roots.Count; index++)
        {
            token.ThrowIfCancellationRequested();
            var root = roots[index];
            if (!Children.TryGetValue(root.Row.Name, out var children))
                continue;
            var entries = ImmutableArray.CreateBuilder<OperationRecovery.SavedChild>(children.Count);
            foreach (var child in children.Values)
            {
                token.ThrowIfCancellationRequested();
                entries.Add(new(child.Row, Identify(child.Row, root), SaveDependencies(child.Transfers)));
            }
            saved.Add(index, entries.MoveToImmutable());
        }
        return saved;
    }

    private static ImmutableArray<OperationRecovery.SavedDependency> SaveDependencies(IEnumerable<TransferDependency> transfers) =>
        transfers.Select(static transfer => transfer.Recovery ??
            throw new InvalidOperationException("A held entry lacks a recovery dependency.")).ToImmutableArray();

    private static EntryIdentity Identify(FolderEntry row, DeleteRoot parent)
    {
        var identity = row.Identity ?? throw new InvalidOperationException("A held child lacks a captured identity.");
        var folder = parent.Identity ?? throw new InvalidOperationException("A held folder lacks a captured identity.");
        return new EntryIdentity(folder.Volume, unchecked((ulong)identity.FileId), (ulong)(identity.FileId >> 64));
    }

    internal DeleteWork Bind(IReadOnlyList<DeleteRoot> roots, CancellationToken token)
    {
        var ready = new List<DeleteRoot>();
        var held = ImmutableArray.CreateBuilder<HeldDelete>();
        var single = new Dictionary<SingleHold, List<DeleteRoot>>();
        foreach (var root in roots)
        {
            token.ThrowIfCancellationRequested();
            if (Children?.TryGetValue(root.Row.Name, out var children) == true)
            {
                foreach (var child in children.Values)
                {
                    token.ThrowIfCancellationRequested();
                    Hold(new DeleteRoot(child.Row, Identify(child.Row, root)), child.Transfers, root);
                }
            }
            else if (holds.TryGetValue(root.Row.Name, out var transfers))
                Hold(root, transfers, parent: null);
            else
                ready.Add(root);
        }
        foreach (var (key, group) in single)
            held.Add(new HeldDelete(group, [key.Transfer]) { Parent = key.Parent });
        return new DeleteWork(ready, held.ToImmutable());

        void Hold(DeleteRoot root, IReadOnlyList<TransferDependency> transfers, DeleteRoot? parent)
        {
            if (transfers.Count > 1)
                held.Add(new HeldDelete([root], [.. transfers]) { Parent = parent });
            else
            {
                var key = new SingleHold(transfers[0], parent);
                if (!single.TryGetValue(key, out var group))
                    single.Add(key, group = []);
                group.Add(root);
            }
        }
    }

    internal sealed record ReviewedChild(FolderEntry Row, List<TransferDependency> Transfers);
    private readonly record struct SingleHold(TransferDependency Transfer, DeleteRoot? Parent);
}

/// <summary>A transfer that has not ended, whose entries a new Delete can share.</summary>
internal abstract record ActiveTransfer(TransferScope Scope)
{
    /// <summary>Waits until the transfer has read the entries of <paramref name="source"/>.</summary>
    internal abstract TransferDependency Reads(TransferSource.Selection source);

    /// <summary>Waits until the transfer has written into the folder <paramref name="folderId"/>.</summary>
    internal abstract TransferDependency Writes(UInt128 folderId);

    internal abstract DeleteTransferOverlap Name(string destination, int selectedEntries);
}

/// <summary>A transfer that this session accepted.</summary>
[SupportedOSPlatform("windows")]
internal sealed record RunningTransfer(TransferScope Scope, Task<TransferReport> Completion) : ActiveTransfer(Scope)
{
    internal override TransferDependency Reads(TransferSource.Selection source) =>
        new TransferDependency.Read(new(Scope.Id), Completion, source) { Recovery = Link(OperationRecovery.TransferAccess.Read) };

    internal override TransferDependency Writes(UInt128 folderId) =>
        new TransferDependency.Write(new(Scope.Id), Completion, folderId) { Recovery = Link(OperationRecovery.TransferAccess.Write) };

    internal override DeleteTransferOverlap Name(string destination, int selectedEntries) =>
        new(Scope.Id, Scope.Kind, destination, selectedEntries);

    private OperationRecovery.SavedDependency? Link(OperationRecovery.TransferAccess access) =>
        Scope.RecoveryId is { } id ? new(id, access) : null;
}

/// <summary>A Copy, Move, Sync or Mirror of an earlier session that waits for Continue or Dismiss.</summary>
/// <param name="Decision">Ends when a continued run of the record finishes, or when the record is dismissed.</param>
[SupportedOSPlatform("windows")]
internal sealed record InterruptedTransfer(TransferScope Scope, Guid Id, OperationRecovery.Saved.Transfer Saved,
    Task<OperationRecovery.CompletedTransfer?> Decision) : ActiveTransfer(Scope)
{
    /// <remarks>The scope's operation ID is unset, because no operation of this session runs the record.</remarks>
    internal static InterruptedTransfer From(Guid id, OperationRecovery.Saved.Transfer saved,
        Task<OperationRecovery.CompletedTransfer?> decision)
    {
        var source = saved.DescribeSource();
        if (source is TransferSource.Selections several)
            source = new TransferSource.Selections([.. several.Folders.Select((folder, index) =>
                folder with { Identity = Identify(saved.Sources[index].Root, saved.Sources[index].Volume) })]);
        var scope = new TransferScope(default, saved.Kind, source, saved.Destination.Path)
        {
            SourceIdentity = source is TransferSource.Selections ? null : Identify(saved.Source, saved.SourceVolume),
            DestinationIdentity = Identify(saved.Destination, saved.DestinationVolume),
            DestinationName = saved.DestinationName
        };
        return new(scope, id, saved, decision);
    }

    // A continued run reports the selection it read, so the dependency does not keep the captured one.
    internal override TransferDependency Reads(TransferSource.Selection source) =>
        Hold(OperationRecovery.TransferAccess.Read, Saved.Source.Identity);

    internal override TransferDependency Writes(UInt128 folderId) => Hold(OperationRecovery.TransferAccess.Write,
        new EntryIdentity(Saved.Destination.Identity.Volume, unchecked((ulong)folderId), (ulong)(folderId >> 64)));

    internal override DeleteTransferOverlap Name(string destination, int selectedEntries) =>
        new(null, Scope.Kind, destination, selectedEntries) { Interrupted = Id };

    private TransferDependency.Restored Hold(OperationRecovery.TransferAccess access, EntryIdentity parent)
    {
        var link = new OperationRecovery.SavedDependency(Id, access);
        return new TransferDependency.Restored(link, Decision, parent) { Recovery = link };
    }

    /// <returns>Null on a share, which has no volume GUID, as for a transfer of this session.</returns>
    private static FileIdentity? Identify(TransferRoot root, VolumeId volume) =>
        // A local volume's ID is its volume GUID path without the final separator.
        WindowsPath.VolumeRootLength(volume.Value + '\\', out var guid) > 0 ? new FileIdentity(guid, root.Identity.FileId) : null;
}

internal sealed record TransferScope(OperationId Id, FileOperationKind Kind, TransferSource Source, string Destination)
{
    internal FileIdentity? SourceIdentity { get; init; }
    internal FileIdentity? DestinationIdentity { get; init; }
    internal string? ResolvedSource { get; init; }
    internal string? ResolvedDestination { get; init; }
    internal string? DestinationName { get; init; }
    internal DestinationReservations? Reservations { get; init; }
    internal Guid? RecoveryId { get; init; }
}

/// <summary>Compares a captured Delete selection with the transfers that have not ended, interrupted ones included.</summary>
[SupportedOSPlatform("windows")]
internal static class DeleteOverlapReview
{
    internal static DeleteOverlaps Read(FolderReference folder, ImmutableArray<FolderEntry> selection,
        ImmutableArray<ActiveTransfer> transfers, FileOperations session, CancellationToken token)
    {
        if (selection.IsDefaultOrEmpty || transfers.IsEmpty || Normalize(folder.Path) is not { } parent)
            return new(0, []);

        var captured = folder with { Path = parent };
        var result = ImmutableArray.CreateBuilder<DeleteTransferOverlap>();
        Dictionary<string, List<TransferDependency>>? holds = folder.Identity.HasValue
            ? new(StringComparer.Ordinal) : null;
        var children = new Dictionary<string, Dictionary<string, ReviewedDelete.ReviewedChild>>(StringComparer.Ordinal);
        BitArray? affected = null;
        HashSet<string>? markedNames = null;
        var total = 0;
        foreach (var active in transfers)
        {
            token.ThrowIfCancellationRequested();
            var transfer = active.Scope;
            var source = transfer.Source as TransferSource.Selection;
            Func<string, bool>? reads;
            ImmutableArray<FolderEntry>? roots;
            if (transfer.Source is TransferSource.Selections several)
            {
                // A transfer from several folders holds no identity for a held Delete, so it is counted and never queued behind.
                roots = several.Folders.SelectMany(static folder => folder.Entries).ToImmutableArray();
                List<Func<string, bool>> folders = [];
                foreach (var part in several.Folders)
                {
                    if (Match(captured, new FolderReference(part.Path, part.Identity), part.Entries, selection, ref markedNames,
                            includesDescendants: true, token) is { } read)
                        folders.Add(read);
                }
                reads = folders.Count == 0 ? null : name => folders.Exists(read => read(name));
            }
            else
            {
                roots = source?.Entries;
                var sourceFolder = new FolderReference(transfer.Source.Path, transfer.SourceIdentity) { ResolvedPath = transfer.ResolvedSource };
                reads = Match(captured, sourceFolder, roots, selection, ref markedNames, includesDescendants: true, token);
            }
            var destination = new FolderReference(transfer.Destination, transfer.DestinationIdentity)
            {
                ResolvedPath = transfer.ResolvedDestination
            };
            var writeRoots = transfer.DestinationName is { } destinationName && roots is { } selectedRoots && selectedRoots is [var root]
                ? ImmutableArray.Create(root with { Name = destinationName }) : roots;
            var writes = Match(captured, destination, writeRoots, selection, ref markedNames,
                includesDescendants: transfer.Kind != FileOperationKind.Sync, token);
            var names = transfer.Reservations is { } tables && Normalize(destination.Path) is { } target
                ? tables.Find(captured, destination with { Path = target }) : null;
            var version = names?.WriteVersion ?? 0;
            if (reads is null && writes is null && version == 0)
                continue;

            var canHold = holds is not null && transfer.Kind is (FileOperationKind.Copy or FileOperationKind.Move) &&
                transfer.SourceIdentity.HasValue && transfer.DestinationIdentity.HasValue &&
                transfer.SourceIdentity != transfer.DestinationIdentity;
            var reader = canHold && reads is not null && source is not null ? active.Reads(source) : null;
            var directDestination = captured.Identity == transfer.DestinationIdentity;
            var writer = canHold && captured.Identity is { } folderId ? active.Writes(folderId.FileId) : null;
            var count = 0;
            for (var index = 0; index < selection.Length; index++)
            {
                token.ThrowIfCancellationRequested();
                var row = selection[index];
                var name = row.Name;
                var read = reads?.Invoke(name) == true;
                var write = writes?.Invoke(name) == true;
                var match = version != 0 && (!write || writer is not null && !directDestination)
                    ? names!.MatchWrite(name, version, row.Identity) : WriteMatch.None;
                write |= match != WriteMatch.None;
                if (!read && !write)
                    continue;
                if (read && !(captured.Identity == transfer.SourceIdentity ? Hold(name, reader)
                    : source is not null && HoldChildren(row, transfer.SourceIdentity, source, reader)))
                    holds = null;
                if (write && !Hold(name, directDestination || match == WriteMatch.Identified ? writer : null))
                    holds = null;
                count++;
                affected ??= new BitArray(selection.Length);
                if (!affected[index])
                {
                    affected[index] = true;
                    total++;
                }
            }
            if (count != 0)
                result.Add(active.Name(transfer.DestinationName is { } renamed
                    ? Path.Join(transfer.Destination, renamed) : transfer.Destination, count));
        }
        return new(total, result.ToImmutable())
        {
            Reviewed = holds is { } byName && (byName.Count != 0 || children.Count != 0) &&
                       selection.All(row => row.Identity.HasValue && (!row.IsDirectory || !byName.ContainsKey(row.Name)))
                ? new ReviewedDelete(session, folder, selection,
                    byName.ToImmutableDictionary(static pair => pair.Key, static pair => pair.Value.ToImmutableArray(), StringComparer.Ordinal))
                  { Children = children.Count != 0 ? children : null } : null
        };

        bool HoldChildren(FolderEntry parent, FileIdentity? sourceIdentity, TransferSource.Selection source, TransferDependency? dependency)
        {
            if (holds is null || dependency is null || session.HasRecovery && !dependency.Recovery.HasValue ||
                parent.Identity is not { } capturedParent || capturedParent != sourceIdentity || !parent.IsDirectory ||
                (parent.Attributes & FileAttributes.ReparsePoint) != 0)
                return false;
            if (!children.TryGetValue(parent.Name, out var entries))
                children.Add(parent.Name, entries = new(StringComparer.Ordinal));
            foreach (var child in source.Entries)
            {
                token.ThrowIfCancellationRequested();
                if (!WindowsPath.IsLeaf(child.Name) || child.IsDirectory || (child.Attributes & FileAttributes.ReparsePoint) != 0 ||
                    child.Identity is not { } id || id.Volume != capturedParent.Volume)
                    return false;
                if (!entries.TryGetValue(child.Name, out var existing))
                    entries.Add(child.Name, new(child, [dependency]));
                else if (existing.Row.Identity != child.Identity)
                    return false;
                else if (!existing.Transfers.Contains(dependency))
                    existing.Transfers.Add(dependency);
            }
            return true;
        }

        bool Hold(string name, TransferDependency? dependency)
        {
            if (holds is null || dependency is null || session.HasRecovery && !dependency.Recovery.HasValue)
                return false;
            if (!holds.TryGetValue(name, out var dependencies))
                holds.Add(name, dependencies = []);
            if (!dependencies.Contains(dependency))
                dependencies.Add(dependency);
            return true;
        }
    }

    private static Func<string, bool>? Match(FolderReference parent, FolderReference requested, ImmutableArray<FolderEntry>? roots,
        ImmutableArray<FolderEntry> marks, ref HashSet<string>? markedNames, bool includesDescendants, CancellationToken token)
    {
        if (Normalize(requested.Path) is not { } transfer || roots is { IsDefaultOrEmpty: true })
            return null;
        var same = parent.Identity is { } selected && requested.Identity is { } held
            ? selected == held : parent.Path.Equals(transfer, StringComparison.OrdinalIgnoreCase);
        if (same)
        {
            if (roots is not { } selection)
                return includesDescendants ? static _ => true : null;
            if (selection.Length <= marks.Length)
                return ReadNames(selection, token).Contains;

            var wanted = markedNames ??= ReadNames(marks, token);
            var matching = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in selection)
            {
                token.ThrowIfCancellationRequested();
                if (wanted.Contains(entry.Name) && matching.Add(entry.Name) && matching.Count == wanted.Count)
                    break;
            }
            return matching.Contains;
        }

        var resolvedParent = parent.ResolvedPath?.TrimEnd('\\');
        var resolvedTransfer = requested.ResolvedPath?.TrimEnd('\\');
        if (includesDescendants)
        {
            var ancestor = Child(transfer, parent.Path);
            var resolvedAncestor = Child(resolvedTransfer, resolvedParent);
            if (ancestor is not null || resolvedAncestor is not null)
            {
                if (roots is not { } candidates)
                    return static _ => true;
                foreach (var entry in candidates)
                {
                    token.ThrowIfCancellationRequested();
                    if (entry.IsDirectory && (entry.Attributes & FileAttributes.ReparsePoint) == 0 &&
                        Matches(entry.Name, ancestor, resolvedAncestor))
                        return static _ => true;
                }
            }
        }

        var child = Child(parent.Path, transfer);
        var resolvedChild = Child(resolvedParent, resolvedTransfer);
        return child is not null || resolvedChild is not null ? name => Matches(name, child, resolvedChild) : null;
    }

    private static bool Matches(string name, string? named, string? resolved) =>
        name.Equals(named, StringComparison.OrdinalIgnoreCase) || name.Equals(resolved, StringComparison.OrdinalIgnoreCase);

    private static HashSet<string> ReadNames(ImmutableArray<FolderEntry> entries, CancellationToken token)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in entries)
        {
            token.ThrowIfCancellationRequested();
            names.Add(entry.Name);
        }
        return names;
    }

    private static string? Normalize(string folder) =>
        EntryEdits.NormalizeParent(folder) is { } path ? WindowsPath.Extend(path)?.TrimEnd('\\') : null;

    private static string? Child(string? parent, string? descendant)
    {
        if (parent is null || descendant is null || descendant.Length <= parent.Length || descendant[parent.Length] != '\\' ||
            !descendant.StartsWith(parent, StringComparison.OrdinalIgnoreCase))
            return null;
        var relative = descendant.AsSpan(parent.Length + 1);
        var separator = relative.IndexOf('\\');
        return separator < 0 ? relative.ToString() : relative[..separator].ToString();
    }
}
