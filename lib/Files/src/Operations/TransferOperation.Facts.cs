using System.Collections.Immutable;
using System.ComponentModel;
using Syno.Index;
using static Syno.Files.EntryEdits;

namespace Syno.Files;

internal sealed partial class TransferOperation
{
    private static readonly TimeSpan CompareTimeout = TimeSpan.FromSeconds(10);

    /// <summary>Reads what a Copy or Move costs before it starts: one listing of the destination folder, and one question to the
    /// index for the selected folders.</summary>
    /// <param name="replaced">The waiting transfer that this one would replace; null for a new one.</param>
    /// <param name="ahead">The bytes that the other transfers will still write to a volume.</param>
    internal async Task<TransferFacts> ReadFactsAsync(TransferSource from, TransferDestination target, ExistingFiles policy, TransferAction action,
        OperationId? replaced, Func<OperationVolume, ulong> ahead, CancellationToken token)
    {
        TransferSource.Selection[] selections = [.. from.Parts.Cast<TransferSource.Selection>()];
        List<(TransferSource.Selection Selection, EditParent Parent, EntryIdentity Identity, OperationVolume Volume)> sources = [];
        try
        {
            foreach (var selection in selections)
            {
                token.ThrowIfCancellationRequested();
                if (OpenParent(selection.Path, EntryAccess.Traverse) is not EditParentOpen.Opened { Parent: var parent })
                    continue;
                if (parent.Handle.ReadIdentity(out var id) == 0 && OperationVolume.Read(parent.Handle) is { } volume)
                    sources.Add((selection, parent, id, volume));
                else
                    parent.Handle.Dispose();
            }
            if (sources.Count == 0)
                return Unavailable(new EntryEditOutcome.InvalidParent(from.Path));

            string? newName = null;
            EditParentOpen opened;
            if (target is TransferDestination.Typed typed && selections is [{ Entries: [var only] }])
            {
                var resolved = OpenSelectedDestination(sources[0].Parent, typed, only);
                (opened, newName) = (resolved.Parent, resolved.Name);
            }
            else
                opened = OpenParent(target.Path, EntryAccess.Traverse);
            var missing = new Stack<string>();
            if (opened is EditParentOpen.Failed { Outcome: EntryEditOutcome.Refused { Path: var gone } refused } && IsMissing(refused))
                opened = FindDestinationAnchor(gone, missing, token);
            if (opened is EditParentOpen.Failed { Outcome: var failure })
                return Unavailable(failure);
            var into = ((EditParentOpen.Opened)opened).Parent;
            using var intoHandle = into.Handle;
            var error = into.Handle.ReadIdentity(out var intoId);
            if (error != 0)
                return Unavailable(new EntryEditOutcome.Refused(into.Path, error));
            if (OperationVolume.Read(into.Handle) is not { } to)
                return Unavailable(new EntryEditOutcome.UnresolvedPath(into.Path));

            // Entries that keep their folders go to many places, which one listing does not show.
            var keepsFolders = from.KeptFoldersBase is not null;
            var existing = missing.Count != 0 ? new Dictionary<string, TransferEntry>(StringComparer.OrdinalIgnoreCase)
                : keepsFolders ? null : ListExisting(into, token);
            var taken = new Dictionary<string, TransferKind>(existing?.Comparer ?? StringComparer.OrdinalIgnoreCase);
            var intoPath = UsedFiles.PathOf(into.Handle, into.Path);
            // The transfer can then write under other names than those of its entries.
            var takesNumbers = policy == ExistingFiles.KeepBoth || missing.Count == 0 && sources.Exists(source => source.Identity == intoId);
            var entries = ImmutableArray.CreateBuilder<EntryCost>();
            List<(EntryCost Cost, string Name, bool Merges)> folders = [];
            foreach (var selection in selections)
            {
                var opening = sources.FindIndex(source => ReferenceEquals(source.Selection, selection));
                if (opening < 0)
                {
                    entries.AddRange(selection.Taken.Select(entry => Unread(selection, entry)));
                    continue;
                }
                var (_, parent, id, volume) = sources[opening];
                var sourcePath = UsedFiles.PathOf(parent.Handle, parent.Path);
                var match = new FileMatch { AllowsHourApart = volume.KeepsLocalTime != to.KeepsLocalTime };
                var isSameVolume = id.Volume == intoId.Volume;
                var mayTakeLess = into.Handle.CanStoreSmaller(isSameVolume);
                foreach (var entry in selection.Taken)
                {
                    token.ThrowIfCancellationRequested();
                    var name = newName ?? entry.Name;
                    var staysHome = missing.Count == 0 && !keepsFolders && id == intoId && name.Equals(entry.Name, StringComparison.OrdinalIgnoreCase);
                    TransferEntry? found = existing is not null && !staysHome && existing.TryGetValue(name, out var row) ? row : null;
                    var kind = (entry.IsDirectory, entry.IsLink) switch
                    {
                        (true, true) => TransferKind.FolderLink,
                        (false, true) => TransferKind.FileLink,
                        (true, false) => TransferKind.Folder,
                        _ => TransferKind.File
                    };
                    // A listing from the index does not tell a link from another reparse point.
                    var isKindKnown = entry.IsLink || (entry.Attributes & FileAttributes.ReparsePoint) == 0;
                    var isFolder = kind == TransferKind.Folder;
                    var sharesName = !keepsFolders && !taken.TryAdd(name, kind);
                    var cost = new EntryCost
                    {
                        Folder = selection.Path,
                        Entry = entry,
                        Existing = existing is null ? ExistingKind.Unknown : found?.Kind switch
                        {
                            null => ExistingKind.None,
                            TransferKind.File => ExistingKind.File,
                            TransferKind.Folder => ExistingKind.Folder,
                            _ => ExistingKind.Link
                        },
                        ExistingSize = found is { Kind: TransferKind.File, Size: var size } ? size : null,
                        IsNumbered = sharesName || staysHome && action == TransferAction.Copy,
                        IsInOwnFolder = staysHome,
                        IsInsideItself = isFolder && UsedFiles.IsAtOrBelow(intoPath, Path.Join(sourcePath, entry.Name)),
                        IsRenamed = action == TransferAction.Move && isSameVolume,
                        MayTakeLess = mayTakeLess,
                        IsDifferentKind = isKindKnown && (found is { } other && other.Kind != kind || sharesName && taken[name] != kind),
                        // A link takes no room that counts.
                        Files = new() { IsComplete = entry.IsLink }
                    };
                    entries.Add(cost);
                    if (isFolder)
                        folders.Add((cost, name, found is { Kind: TransferKind.Folder } && !sharesName));
                    else if (kind == TransferKind.File)
                        cost.Files = CompareFile(entry, existing is null, sharesName ? null : found, match);
                }
            }

            var filter = from.CopyFilter;
            if (filter is null)
                await CompareFoldersAsync(folders, into, intoId, to, token).ConfigureAwait(false);

            return new(entries.ToImmutable())
            {
                Drive = ReadDrive(into, to, ahead(to)),
                Volume = to.Id,
                // A Move within one volume only waits in the queue when it creates its destination.
                WaitsFor = action == TransferAction.Move && missing.Count == 0 && sources.TrueForAll(source => source.Identity.Volume == intoId.Volume)
                    ? null : queue.FindBlocker(OperationVolume.HeldBy(sources.Select(static source => source.Volume), to), Use(into, missing, newName, takesNumbers), replaced)
            };
        }
        finally
        {
            foreach (var source in sources)
                source.Parent.Handle.Dispose();
        }

        TransferFacts Unavailable(EntryEditOutcome reason) =>
            new([.. selections.SelectMany(static selection => selection.Taken.Select(entry => Unread(selection, entry)))]) { Refusal = reason };

        // An entry whose folder or destination was not read.
        static EntryCost Unread(TransferSource.Selection selection, FolderEntry entry) => new()
        {
            Folder = selection.Path,
            Entry = entry,
            Files = entry.IsDirectory ? new() : CompareFile(entry, isUnknown: true, existing: null, default)
        };

        UsedFiles Use(EditParent folder, Stack<string> missing, string? newName, bool takesNumbers)
        {
            var parts = sources.Select(static source => (UsedFiles.PathOf(source.Parent.Handle, source.Parent.Path),
                (IEnumerable<string>?)source.Selection.Entries.Select(static entry => entry.Name)));
            IEnumerable<string>? written = missing.Count != 0 ? [missing.Peek()] : takesNumbers || from.KeptFoldersBase is not null ? null
                : newName is not null ? [newName] : sources.SelectMany(static source => source.Selection.Entries.Select(static entry => entry.Name));
            return UsedFiles.OfTransfer(parts, action, UsedFiles.PathOf(folder.Handle, folder.Path), written);
        }
    }

    /// <returns>The entries of the folder by name; null when it cannot be listed.</returns>
    private static Dictionary<string, TransferEntry>? ListExisting(EditParent folder, CancellationToken token)
    {
        if (folder.Handle.Reopen(EntryAccess.List) is not EntryOpen.Opened { Entry: var handle })
            return null;
        using (handle)
        {
            var rows = new Dictionary<string, TransferEntry>(handle.IsCaseSensitiveDirectory() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase);
            using var scan = new DirectoryScan(handle);
            try
            {
                while (scan.MoveNext())
                {
                    token.ThrowIfCancellationRequested();
                    rows[scan.Current.Name] = TransferEntry.From(scan.Current, scan.Tag);
                }
                return rows;
            }
            catch (Exception failure) when (failure is Win32Exception or InvalidDataException)
            {
                return null;
            }
        }
    }

    /// <summary>Puts a selected file in the class that the file of its name at the destination gives it.</summary>
    private static IndexedComparison CompareFile(FolderEntry entry, bool isUnknown, TransferEntry? existing, FileMatch match)
    {
        var files = new ComparedFiles(1, (ulong)Math.Max(entry.Size.GetValueOrDefault(), 0),
            existing is { Kind: TransferKind.File, Size: { } size } ? (ulong)Math.Max(size, 0) : 0);
        var none = new IndexedComparison { IsComplete = entry.Size is not null };
        if (isUnknown)
            return none with { Unknown = files };
        if (existing is not { } found)
            return none with { Missing = files };
        if (found.Kind != TransferKind.File)
            return none with { Blocked = files };
        if (entry.Modified is null || found.Modified is null)
            return none with { Unknown = files };
        // Every rule finishes what an earlier copy left, and nothing of the person's is replaced.
        if (UnfinishedFile.IsUnfinished(new(entry.Name, TransferKind.File, entry.Size, entry.Modified), found))
            return none with { Missing = files };
        if (match.IsSameTime(entry.Modified, found.Modified))
            return entry.Size == found.Size ? none with { Same = files } : none with { Resized = files };
        return found.Modified < entry.Modified ? none with { Older = files } : none with { Newer = files };
    }

    private async Task CompareFoldersAsync(List<(EntryCost Cost, string Name, bool Merges)> folders, EditParent into, EntryIdentity intoId,
        OperationVolume to, CancellationToken token)
    {
        if (index is not { } client)
            return;
        foreach (var merges in new[] { true, false })
        {
            // A folder that merges into one on a drive without an index still has its size.
            IndexedIdentity? destination = merges && to.VolumeGuid is { } guid ? new(guid, intoId.FileId) : null;
            foreach (var volume in folders.Where(folder => folder.Merges == merges && folder.Cost.Entry.Identity is not null)
                         .GroupBy(static folder => folder.Cost.Entry.Identity!.Value.Volume))
            {
                (EntryCost Cost, string Name, bool Merges)[] asked = [.. volume];
                var reply = await client.CompareAsync(volume.Key, [.. asked.Select(static folder => (folder.Cost.Entry.Identity!.Value.FileId, folder.Name))],
                    destination, CompareTimeout, token).ConfigureAwait(false);
                if (reply is not IndexOutcome<IReadOnlyList<IndexedComparison?>>.Available { Value: var answers })
                    continue;
                for (var place = 0; place < asked.Length; place++)
                {
                    if (answers[place] is { } answer)
                        asked[place].Cost.Files = destination is not null ? answer : Place(asked[place].Cost, answer);
                }
            }
        }

        // An older service compares nothing, and still knows the size of each folder.
        foreach (var parent in folders.Where(static folder => folder.Cost.Files == new IndexedComparison()).GroupBy(static folder => folder.Cost.Folder))
        {
            // The sizes do not say that the person keeps some files out of the index.
            bool? hasEverything = null;
            foreach (var part in parent.Chunk(IndexClient.FolderSizeNameLimit))
            {
                var reply = await client.ReadFolderSizesAsync(parent.Key, CompareTimeout, token, [.. part.Select(static folder => folder.Cost.Entry.Name)])
                    .ConfigureAwait(false);
                if (reply is not IndexOutcome<IndexedFolderSizes>.Available { Value: var sizes })
                    break;
                hasEverything ??= sizes.IsComplete && !sizes.MetadataPending &&
                    await client.CheckCoverageAsync(parent.Key, descendants: true, CompareTimeout, token).ConfigureAwait(false)
                        is IndexOutcome<bool>.Available { Value: true };
                var bySize = sizes.Entries.ToLookup(static entry => entry.Name, StringComparer.Ordinal);
                foreach (var (cost, _, _) in part)
                {
                    if (bySize[cost.Entry.Name].FirstOrDefault() is { Bytes: { } bytes, Files: { } files })
                        cost.Files = Place(cost, new() { Missing = new(files, bytes), IsComplete = hasEverything.Value && sizes.IsComplete && !sizes.MetadataPending });
                }
            }
        }

        // The files of a folder that was compared with nothing meet what has the folder's name.
        static IndexedComparison Place(EntryCost cost, IndexedComparison files) => cost switch
        {
            { IsNumbered: true } or { Existing: ExistingKind.None } => files,
            { Existing: ExistingKind.File or ExistingKind.Link } => files with { Missing = default, Blocked = files.Missing },
            _ => files with { Missing = default, Unknown = files.Missing }
        };
    }

    private static TransferDrive ReadDrive(EditParent folder, OperationVolume volume, ulong ahead)
    {
        var free = OperationVolume.ReadSpace(folder.Path, out var size);
        return new(Path.TrimEndingDirectorySeparator(Path.GetPathRoot(folder.Path) ?? folder.Path).TrimEnd('\\'), size, free,
            free is { } bytes ? bytes > ahead ? bytes - ahead : 0 : null, folder.Handle.IsOnFat() ? uint.MaxValue : null);
    }
}
