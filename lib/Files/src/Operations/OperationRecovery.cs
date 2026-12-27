using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Runtime.InteropServices;
using System.Text;
using static Syno.Files.EntryEdits;

namespace Syno.Files;

public enum FileOperationKind { Sync, Mirror, Copy, Move, Delete, Rename, Extract, Attributes, Checksums, Pack, Test }

public sealed record InterruptedOperation(Guid Id, FileOperationKind Kind, string Source, string? Destination)
{
    /// <summary>The copy filter of a Copy or Move, or the "Files to unpack" mask of a copy out, as the person wrote it,
    /// which Continue applies again; null without one.</summary>
    public string? Filter { get; init; }
}

public sealed record OperationRecoveryIssue(Guid Id, int HResult);

public sealed record OperationRecoverySnapshot(ImmutableArray<InterruptedOperation> Operations,
    ImmutableArray<OperationRecoveryIssue> Issues);

/// <remarks><see cref="Incomplete"/>: a Multi-Rename entry kept its temporary name, so its record stays.</remarks>
public enum InterruptedDismissal { Dismissed, Missing, InUse, Incomplete }

/// <summary>Stores the intent and verified roots of a started operation.</summary>
internal sealed class OperationRecovery(string directory)
{
    private const int LegacyFormat = 1;
    private const int Format = 2;
    private const int HeldDeleteFormat = 3;
    private const int HeldChildrenFormat = 4;
    private const int NamedTransferFormat = 5;
    private const int RenameFormat = 6;
    private const int ExtractFormat = 7;
    private const int FilteredTransferFormat = 8;
    // A Copy or Move of entries from several folders; a single folder keeps the earlier formats.
    private const int FoldersTransferFormat = 9;
    // A Delete of entries from several folders; it holds no entry for a transfer.
    private const int FoldersDeleteFormat = 10;
    // A Copy or Move that keeps folder paths, verifies its copies or follows the rule of a Sync, from one folder or several.
    private const int OptionsTransferFormat = 11;
    // A Sync or Mirror that compares by content or ignores dates; a record without it compares sizes and dates. Its runs
    // append the outputs they leave cut off, then an end marker when every such output is named.
    private const int MatchedSyncFormat = 12;
    // A copy out with a "Files to unpack" mask, which follows the selected names; a copy out without one keeps format 7.
    private const int MaskedExtractFormat = 13;
    private const byte VerifiesCopies = 1;
    private const byte KeepsFolderPaths = 2;
    // The rule of the Sync or Mirror whose failures a Copy does again.
    private const byte ComparesCopiedContent = 4;
    private const byte IgnoresCopiedDates = 8;
    private const byte ComparesContent = 1;
    private const byte IgnoresDates = 2;
    private const int MaxPathLength = 32_767;
    private const int SharingViolation = unchecked((int)0x80070020);
    private readonly ConcurrentDictionary<Guid, TaskCompletionSource<CompletedTransfer?>> _transfers = new();
    // The transfers that this engine session started or continued. Their records are not interrupted work of an earlier session.
    private readonly ConcurrentDictionary<Guid, byte> _ownTransfers = new();

    /// <param name="sources">Every source folder with its selected entries; a Sync's one folder has none.</param>
    internal Lease Prepare(TransferScope scope, ImmutableArray<SavedSource> sources, TransferRoot destination,
        VolumeId destinationVolume, ExistingFiles policy, CancellationToken token)
    {
        var id = Guid.NewGuid();
        _ownTransfers.TryAdd(id, 0);
        var completion = _transfers.GetOrAdd(id, static _ => new(TaskCreationOptions.RunContinuationsAsynchronously));
        var saved = new Saved.Transfer(scope.Kind, sources, destination, destinationVolume, policy)
        {
            DestinationName = scope.DestinationName,
            Filter = scope.Source.CopyFilter,
            RelativeBase = scope.Source.KeptFoldersBase,
            Verify = scope.Source.Verifies,
            Match = scope.Source.MatchRule
        };
        return new(this, id, saved, token, completion: completion);
    }

    internal Lease PrepareDelete(Saved.Delete intent, CancellationToken token) => new(this, Guid.NewGuid(), intent, token);

    /// <remarks>A batch retires its record when no entry holds a temporary name, also while the engine closes.</remarks>
    internal Lease PrepareRename(Saved.Rename intent) => new(this, Guid.NewGuid(), intent, CancellationToken.None);

    internal Lease PrepareExtract(Saved.Extract intent, CancellationToken token) => new(this, Guid.NewGuid(), intent, token);

    internal EntryEditOutcome? Claim(Guid id, FileOperationKind kind, CancellationToken token, out Lease? lease)
    {
        lease = null;
        var path = PathFor(id);
        try
        {
            var stream = Open(path);
            try
            {
                var saved = Read(stream, includeSelection: true, token);
                if (saved.Kind != kind)
                    throw new InvalidDataException("The recovery record has a different operation kind.");
                if (stream.Position < stream.Length)
                    stream.SetLength(stream.Position);
                // The end marker belongs to the run that wrote it. This run writes its own when it ends cleanly.
                if (saved is Saved.Transfer { RunEnded: true })
                {
                    stream.SetLength(stream.Length - sizeof(int));
                    stream.Position = stream.Length;
                    stream.Flush(flushToDisk: true);
                }
                if (saved is Saved.Transfer)
                    _ownTransfers.TryAdd(id, 0);
                var completion = saved is Saved.Transfer ? _transfers.AddOrUpdate(id,
                    static _ => new(TaskCreationOptions.RunContinuationsAsynchronously),
                    static (_, waiting) => waiting.Task.IsCompleted
                        ? new(TaskCreationOptions.RunContinuationsAsynchronously) : waiting) : null;
                lease = new Lease(this, id, saved, token, stream, completion);
                return null;
            }
            finally
            {
                if (lease is null)
                    stream.Dispose();
            }
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            return new EntryEditOutcome.RecoveryFailed(path, error.HResult);
        }
    }

    internal EntryEditOutcome? CheckLocation(EditParent source, EditParent destination) =>
        CheckStorage(storage => CheckOverlap(source, storage) ?? CheckOverlap(destination, storage));

    internal EntryEditOutcome? CheckLocation(EditParent source, string resolvedDestination) =>
        CheckStorage(storage => CheckOverlap(source, storage) ?? CheckOverlap(resolvedDestination, storage));

    internal EntryEditOutcome? CheckLocation(EditParent source, IReadOnlyList<DeleteRoot> roots) =>
        CheckStorage(storage => CheckOverlap(source, storage, roots));

    /// <summary>Refuses a copy out whose files could land among the records.</summary>
    internal EntryEditOutcome? CheckLocation(string resolvedDestination) =>
        CheckStorage(storage => CheckOverlap(resolvedDestination, storage));

    private EntryEditOutcome? CheckStorage(Func<EditParent, EntryEditOutcome?> check)
    {
        try
        {
            Directory.CreateDirectory(directory);
            var opened = OpenParent(directory);
            if (opened is EditParentOpen.Failed unavailable)
                return unavailable.Outcome;
            var storage = ((EditParentOpen.Opened)opened).Parent;
            using var handle = storage.Handle;
            return check(storage);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return new EntryEditOutcome.RecoveryFailed(directory, error.HResult);
        }
    }

    private static EntryEditOutcome? CheckOverlap(EditParent folder, EditParent storage, IReadOnlyList<DeleteRoot>? roots = null)
    {
        if (folder.Handle.ReadResolvedPath() is not { } folderPath)
            return new EntryEditOutcome.UnresolvedPath(folder.Path);
        return CheckOverlap(folderPath, storage, roots);
    }

    private static EntryEditOutcome? CheckOverlap(string folderPath, EditParent storage, IReadOnlyList<DeleteRoot>? roots = null)
    {
        if (storage.Handle.ReadResolvedPath() is not { } storagePath)
            return new EntryEditOutcome.UnresolvedPath(storage.Path);

        var source = folderPath.AsSpan().TrimEnd('\\');
        var recovery = storagePath.AsSpan().TrimEnd('\\');
        if (Contains(recovery, source))
            return new EntryEditOutcome.RecoveryStorageOverlap(storage.Path);
        if (!Contains(source, recovery))
            return null;
        if (roots is null)
            return new EntryEditOutcome.RecoveryStorageOverlap(storage.Path);

        var relative = recovery[(source.Length + 1)..];
        var separator = relative.IndexOf('\\');
        var name = separator < 0 ? relative : relative[..separator];
        foreach (var root in roots)
        {
            if (name.Equals(root.Row.Name, StringComparison.OrdinalIgnoreCase))
                return new EntryEditOutcome.RecoveryStorageOverlap(storage.Path);
        }
        return null;
    }

    private static bool Contains(ReadOnlySpan<char> folder, ReadOnlySpan<char> path) =>
        path.StartsWith(folder, StringComparison.OrdinalIgnoreCase) &&
        (path.Length == folder.Length || path[folder.Length] == '\\');

    internal OperationRecoverySnapshot Read(CancellationToken token)
    {
        var operations = ImmutableArray.CreateBuilder<InterruptedOperation>();
        var issues = ImmutableArray.CreateBuilder<OperationRecoveryIssue>();
        Directory.CreateDirectory(directory);
        foreach (var path in Directory.EnumerateFiles(directory, "*.transfer"))
        {
            token.ThrowIfCancellationRequested();
            if (!Guid.TryParseExact(Path.GetFileNameWithoutExtension(path), "N", out var id))
                continue;
            try
            {
                using var stream = Open(path);
                var saved = Read(stream, includeSelection: false, token);
                operations.Add(new(id, saved.Kind, saved.DisplayPath, saved switch
                {
                    Saved.Transfer transfer => transfer.DestinationPath,
                    Saved.Extract extract => extract.Destination.Path,
                    _ => null
                })
                {
                    Filter = saved switch
                    {
                        Saved.Transfer transfer => transfer.Filter?.Text,
                        Saved.Extract extract => extract.Mask?.Text,
                        _ => null
                    }
                });
            }
            catch (FileNotFoundException)
            {
            }
            catch (IOException error) when (error.HResult == SharingViolation)
            {
            }
            catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                issues.Add(new(id, error.HResult));
            }
        }
        return new(operations.ToImmutable(), issues.ToImmutable());
    }

    /// <summary>Reads, with their selections, the Copy, Move, Sync and Mirror records of an earlier session that
    /// no run continues and Dismiss has not removed.</summary>
    /// <remarks>A record that cannot be read is left out; <see cref="Read(CancellationToken)"/> reports it.</remarks>
    internal List<(Guid Id, Saved.Transfer Saved)> ReadInterruptedTransfers(CancellationToken token)
    {
        List<(Guid, Saved.Transfer)> transfers = [];
        if (!Directory.Exists(directory))
            return transfers;
        foreach (var path in Directory.EnumerateFiles(directory, "*.transfer"))
        {
            token.ThrowIfCancellationRequested();
            if (!Guid.TryParseExact(Path.GetFileNameWithoutExtension(path), "N", out var id) || _ownTransfers.ContainsKey(id))
                continue;
            try
            {
                // A record that a run claims refuses to open, so a continued transfer is left out.
                using var stream = Open(path);
                if (Read(stream, includeSelection: false, token) is not Saved.Transfer)
                    continue;
                stream.Position = 0;
                transfers.Add((id, (Saved.Transfer)Read(stream, includeSelection: true, token)));
            }
            catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException)
            {
            }
        }
        return transfers;
    }

    /// <param name="restore">
    /// Returns the entries of a Multi-Rename record to their old names, or removes the temporary files of a copy out.
    /// True if nothing is left to restore.
    /// </param>
    internal InterruptedDismissal Dismiss(Guid id, Func<Lease, bool> restore, CancellationToken token)
    {
        var path = PathFor(id);
        var outcome = InterruptedDismissal.Dismissed;
        try
        {
            using var claim = Open(path);
            if (ReadRestorable(claim, token) is { } saved)
            {
                using var lease = new Lease(this, id, saved, CancellationToken.None, claim);
                return restore(lease) ? InterruptedDismissal.Dismissed : InterruptedDismissal.Incomplete;
            }
            File.Delete(path);
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            outcome = InterruptedDismissal.Missing;
        }
        catch (IOException error) when (error.HResult == SharingViolation)
        {
            return InterruptedDismissal.InUse;
        }
        if (_transfers.TryGetValue(id, out var waiting))
            waiting.TrySetResult(null);
        return outcome;
    }

    /// <summary>Deletes the record of an operation of this session whose rest another operation has taken over.</summary>
    /// <remarks>A record that cannot be deleted stays, and the next session offers it again.</remarks>
    internal void Supersede(Guid id)
    {
        try
        {
            File.Delete(PathFor(id));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
        }
    }

    internal Task<CompletedTransfer?> ObserveTransfer(Guid id)
    {
        if (_transfers.TryGetValue(id, out var existing))
            return existing.Task;
        var decision = new TaskCompletionSource<CompletedTransfer?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var waiting = _transfers.GetOrAdd(id, decision);
        if (waiting != decision)
            return waiting.Task;
        _ = Task.Run(() =>
        {
            try
            {
                _ = File.GetAttributes(PathFor(id));
            }
            catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
            {
                decision.TrySetResult(null);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                // A record whose state is unknown must keep its dependency.
            }
        });
        return decision.Task;
    }

    /// <returns>A Multi-Rename or copy out record, whose temporary names Dismiss restores; null for another kind or a
    /// record that cannot be read.</returns>
    private static Saved? ReadRestorable(FileStream stream, CancellationToken token)
    {
        Span<byte> format = stackalloc byte[sizeof(int)];
        if (stream.Read(format) != format.Length ||
            BinaryPrimitives.ReadInt32LittleEndian(format) is not (RenameFormat or ExtractFormat or MaskedExtractFormat))
            return null;
        stream.Position = 0;
        try
        {
            var saved = Read(stream, includeSelection: true, token);
            if (stream.Position < stream.Length)
                stream.SetLength(stream.Position);
            return saved;
        }
        catch (Exception error) when (error is InvalidDataException or EndOfStreamException)
        {
            // Nothing can be restored from an unreadable record, so Dismiss removes it.
            return null;
        }
    }

    private string PathFor(Guid id) => Path.Join(directory, id.ToString("N") + ".transfer");

    private static FileStream Open(string path) => new(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Delete);

    private static Saved Read(FileStream stream, bool includeSelection, CancellationToken token)
    {
        using var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);
        var format = reader.ReadInt32();
        if (format is not (LegacyFormat or Format or HeldDeleteFormat or HeldChildrenFormat or NamedTransferFormat or RenameFormat
            or ExtractFormat or FilteredTransferFormat or FoldersTransferFormat or FoldersDeleteFormat or OptionsTransferFormat
            or MatchedSyncFormat or MaskedExtractFormat))
            throw new InvalidDataException("Unknown operation recovery format.");
        var kind = (FileOperationKind)reader.ReadByte();
        if (!Enum.IsDefined(kind) || kind is FileOperationKind.Attributes or FileOperationKind.Test ||
            (format is HeldDeleteFormat or HeldChildrenFormat or FoldersDeleteFormat) && kind != FileOperationKind.Delete ||
            format is (NamedTransferFormat or FilteredTransferFormat or FoldersTransferFormat or OptionsTransferFormat) &&
            kind is not (FileOperationKind.Copy or FileOperationKind.Move) ||
            format == MatchedSyncFormat && kind is not (FileOperationKind.Sync or FileOperationKind.Mirror) ||
            (format == RenameFormat) != (kind == FileOperationKind.Rename) ||
            (format is ExtractFormat or MaskedExtractFormat) != (kind == FileOperationKind.Extract))
            throw new InvalidDataException("Unknown operation kind.");
        var source = ReadRoot(reader, stream);
        var volume = new VolumeId(ReadText(reader, stream));
        if (kind == FileOperationKind.Extract)
            return ReadExtract(reader, stream, source, volume, masked: format == MaskedExtractFormat, token);
        if (kind == FileOperationKind.Rename)
        {
            var rename = new Saved.Rename(source, volume);
            return includeSelection ? ReadStaged(reader, stream, rename, token) : rename;
        }
        if (kind == FileOperationKind.Delete)
        {
            if (format == FoldersDeleteFormat)
                return ReadDeleteFolders(reader, stream, new(source, volume, []), includeSelection, token);
            var count = ReadCount(reader, stream, MinimumRowBytes + 3 * sizeof(ulong));
            if (!includeSelection)
                return new Saved.Delete([new(source, volume, [])]);
            var roots = ReadDeleteRoots(reader, stream, count, token);
            var holds = format is HeldDeleteFormat or HeldChildrenFormat ? ReadHolds(reader, stream, roots, token) : null;
            var children = format == HeldChildrenFormat ? ReadHeldChildren(reader, stream, roots, token) : null;
            if (format == HeldDeleteFormat && holds!.Count == 0 ||
                children is not null && holds is not null && children.Keys.Any(holds.ContainsKey))
                throw new InvalidDataException("Invalid held selection in the Delete record.");
            RequireEnd(stream);
            return new Saved.Delete([new(source, volume, roots)]) { Holds = holds, HeldChildren = children };
        }
        var saved = new Saved.Transfer(kind, [new(source, volume, [])],
            ReadRoot(reader, stream), new(ReadText(reader, stream)), ExistingFiles.UpdateChanged);
        if (format == MatchedSyncFormat)
        {
            var match = reader.ReadByte();
            if ((match & ~(ComparesContent | IgnoresDates)) != 0 || match == 0)
                throw new InvalidDataException("Unknown file match in the transfer record.");
            saved = saved with { Match = new((match & ComparesContent) != 0, (match & IgnoresDates) != 0) };
            return includeSelection ? ReadTransferTail(reader, stream, saved, token) : saved;
        }
        if (format == OptionsTransferFormat)
            return ReadOptionsTransfer(reader, stream, saved, includeSelection, token);
        if (format is NamedTransferFormat or FilteredTransferFormat)
        {
            // The filtered format writes an empty name when the transfer keeps the entry's own name.
            var name = ReadText(reader, stream, allowEmpty: format == FilteredTransferFormat);
            if (name.Length != 0)
            {
                if (NormalizeName(name) != name)
                    throw new InvalidDataException("Invalid destination name in the transfer record.");
                saved = saved with { DestinationName = name };
            }
        }
        if (format is FilteredTransferFormat or FoldersTransferFormat)
        {
            // The format of several folders writes an empty filter when the transfer has none.
            var text = ReadText(reader, stream, allowEmpty: format == FoldersTransferFormat);
            if (text.Length != 0)
                saved = saved with
                {
                    Filter = NameMask.Parse(text) ?? throw new InvalidDataException("Invalid copy filter in the transfer record.")
                };
        }
        if (kind is FileOperationKind.Copy or FileOperationKind.Move)
        {
            var policy = (ExistingFiles)reader.ReadByte();
            if (!Enum.IsDefined(policy))
                throw new InvalidDataException("Unknown existing-file policy.");
            if (format == FoldersTransferFormat)
                return ReadTransferFolders(reader, stream, saved with { Policy = policy }, includeSelection, token);
            var count = ReadCount(reader, stream, MinimumRowBytes);
            if (saved.DestinationName is not null && count != 1)
                throw new InvalidDataException("A named transfer must have one selected entry.");
            if (!includeSelection)
                return saved;
            var rows = ImmutableArray.CreateBuilder<FolderEntry>();
            for (var index = 0; index < count; index++)
            {
                token.ThrowIfCancellationRequested();
                rows.Add(ReadEntry(reader, stream));
            }
            saved = saved with { Policy = policy, Sources = [saved.Sources[0] with { Entries = rows.ToImmutable() }] };
            return ReadTransferTail(reader, stream, saved, token);
        }
        RequireEnd(stream);
        return saved;
    }

    private const int MinimumFolderBytes = 2 * (sizeof(int) + sizeof(char)) + 3 * sizeof(ulong);

    /// <summary>Reads a Copy or Move with its options: the destination name, the copy filter, the options, the base folder
    /// when it keeps folder paths, the policy, then every folder with its entries.</summary>
    private static Saved.Transfer ReadOptionsTransfer(BinaryReader reader, FileStream stream, Saved.Transfer saved,
        bool includeSelection, CancellationToken token)
    {
        var name = ReadText(reader, stream, allowEmpty: true);
        if (name.Length != 0 && NormalizeName(name) != name)
            throw new InvalidDataException("Invalid destination name in the transfer record.");
        var filter = ReadText(reader, stream, allowEmpty: true);
        var options = reader.ReadByte();
        if ((options & ~(VerifiesCopies | KeepsFolderPaths | ComparesCopiedContent | IgnoresCopiedDates)) != 0 || options == 0)
            throw new InvalidDataException("Unknown transfer options in the transfer record.");
        saved = saved with
        {
            DestinationName = name.Length == 0 ? null : name,
            Filter = filter.Length == 0 ? null
                : NameMask.Parse(filter) ?? throw new InvalidDataException("Invalid copy filter in the transfer record."),
            Verify = (options & VerifiesCopies) != 0,
            Match = new((options & ComparesCopiedContent) != 0, (options & IgnoresCopiedDates) != 0),
            RelativeBase = (options & KeepsFolderPaths) != 0 ? ReadText(reader, stream) : null
        };
        var policy = (ExistingFiles)reader.ReadByte();
        if (!Enum.IsDefined(policy))
            throw new InvalidDataException("Unknown existing-file policy.");
        saved = ReadTransferFolders(reader, stream, saved with { Policy = policy }, includeSelection, token, least: 1);
        if (saved.DestinationName is not null && (saved.Sources.Length != 1 || includeSelection && saved.Sources[0].Entries.Length != 1))
            throw new InvalidDataException("A named transfer must have one selected entry.");
        return saved;
    }

    /// <summary>Reads the folders after the first one, whose root and volume open the record.</summary>
    /// <param name="least">The fewest folders the record may list.</param>
    private static ImmutableArray<(TransferRoot Root, VolumeId Volume)> ReadFolders(BinaryReader reader, FileStream stream,
        TransferRoot first, VolumeId volume, CancellationToken token, int least = 2)
    {
        var count = ReadCount(reader, stream, MinimumFolderBytes);
        if (count < least)
            throw new InvalidDataException("A record of folders lists too few of them.");
        var folders = ImmutableArray.CreateBuilder<(TransferRoot, VolumeId)>(count);
        folders.Add((first, volume));
        for (var index = 1; index < count; index++)
        {
            token.ThrowIfCancellationRequested();
            folders.Add((ReadRoot(reader, stream), new VolumeId(ReadText(reader, stream))));
        }
        return folders.MoveToImmutable();
    }

    private static Saved.Transfer ReadTransferFolders(BinaryReader reader, FileStream stream, Saved.Transfer saved,
        bool includeSelection, CancellationToken token, int least = 2)
    {
        var folders = ReadFolders(reader, stream, saved.Source, saved.SourceVolume, token, least);
        var sources = ImmutableArray.CreateBuilder<SavedSource>(folders.Length);
        foreach (var (root, volume) in folders)
        {
            var entries = ImmutableArray<FolderEntry>.Empty;
            if (includeSelection)
            {
                var rows = ImmutableArray.CreateBuilder<FolderEntry>(ReadCount(reader, stream, MinimumRowBytes));
                for (var index = 0; index < rows.Capacity; index++)
                {
                    token.ThrowIfCancellationRequested();
                    rows.Add(ReadEntry(reader, stream));
                }
                entries = rows.MoveToImmutable();
            }
            sources.Add(new(root, volume, entries));
        }
        saved = saved with { Sources = sources.MoveToImmutable() };
        return includeSelection ? ReadTransferTail(reader, stream, saved, token) : saved;
    }

    private static Saved.Delete ReadDeleteFolders(BinaryReader reader, FileStream stream, SavedDeleteFolder first,
        bool includeSelection, CancellationToken token)
    {
        var folders = ReadFolders(reader, stream, first.Root, first.Volume, token);
        var saved = ImmutableArray.CreateBuilder<SavedDeleteFolder>(folders.Length);
        foreach (var (root, volume) in folders)
        {
            saved.Add(new(root, volume, includeSelection
                ? ReadDeleteRoots(reader, stream, ReadCount(reader, stream, MinimumRowBytes + 3 * sizeof(ulong)), token) : []));
        }
        if (includeSelection)
            RequireEnd(stream);
        return new Saved.Delete(saved.MoveToImmutable());
    }

    private static List<DeleteRoot> ReadDeleteRoots(BinaryReader reader, FileStream stream, int count, CancellationToken token)
    {
        List<DeleteRoot> roots = [];
        for (var index = 0; index < count; index++)
        {
            token.ThrowIfCancellationRequested();
            var row = ReadEntry(reader, stream);
            var identity = ReadIdentity(reader);
            if (identity != default)
                roots.Add(new(row, identity));
            else if (!row.IsDirectory)
                roots.Add(new(row));
            else
                throw new InvalidDataException("A folder in the Delete record has no identity.");
        }
        return roots;
    }

    private const int MinimumRowBytes = sizeof(int) + sizeof(char) + sizeof(int) + 2 * sizeof(long) + sizeof(byte);
    private const int CaptureBytes = sizeof(int) + 3 * sizeof(ulong);
    private const int FragmentMarker = -1;
    private const int FragmentEntryBytes = 6 * sizeof(ulong) + sizeof(int);
    private const int MinFragmentBytes = 2 * (FragmentEntryBytes + sizeof(char));
    private const int MaxFragmentBytes = 2 * (FragmentEntryBytes + MaxPathLength * sizeof(char));
    private const int StagedMarker = -2;
    private const int SettledMarker = -3;
    private const int EndedMarker = -4;
    private const int NameMarker = -5;
    private const int MinNameBytes = sizeof(byte) + 2 * (sizeof(int) + sizeof(char));
    private const int MaxNameBytes = sizeof(byte) + 2 * (sizeof(int) + MaxPathLength * sizeof(char));
    private const byte StagedDirectory = 1;
    private const byte StagedNumbers = 2;
    private const int MinStagedBytes = sizeof(int) + 3 * sizeof(ulong) + 3 * (sizeof(int) + sizeof(char)) + sizeof(byte);
    private const int MaxStagedBytes = sizeof(int) + 3 * sizeof(ulong) + 3 * (sizeof(int) + MaxPathLength * sizeof(char)) + sizeof(byte);
    private const int HoldBytes = 16 + sizeof(byte);
    private const int MinimumHeldChildBytes = MinimumRowBytes + 3 * sizeof(ulong) + sizeof(int) + HoldBytes;

    private static Dictionary<int, ImmutableArray<SavedDependency>> ReadHolds(BinaryReader reader, FileStream stream,
        IReadOnlyList<DeleteRoot> roots, CancellationToken token)
    {
        var count = ReadCount(reader, stream, 2 * sizeof(int) + HoldBytes, allowEmpty: true);
        if (count > roots.Count)
            throw new InvalidDataException("More held roots than selected entries in the Delete record.");

        var holds = new Dictionary<int, ImmutableArray<SavedDependency>>();
        for (var index = 0; index < count; index++)
        {
            token.ThrowIfCancellationRequested();
            var root = reader.ReadInt32();
            if ((uint)root >= (uint)roots.Count || !roots[root].Identity.HasValue || holds.ContainsKey(root))
                throw new InvalidDataException("Invalid held root in the Delete record.");

            holds.Add(root, ReadDependencies(reader, stream, token));
        }
        return holds;
    }

    private static Dictionary<int, ImmutableArray<SavedChild>> ReadHeldChildren(BinaryReader reader, FileStream stream,
        IReadOnlyList<DeleteRoot> roots, CancellationToken token)
    {
        var count = ReadCount(reader, stream, 2 * sizeof(int) + MinimumHeldChildBytes);
        if (count > roots.Count)
            throw new InvalidDataException("More held folders than selected entries in the Delete record.");

        var folders = new Dictionary<int, ImmutableArray<SavedChild>>();
        for (var index = 0; index < count; index++)
        {
            token.ThrowIfCancellationRequested();
            var root = reader.ReadInt32();
            if ((uint)root >= (uint)roots.Count || folders.ContainsKey(root) || !IsHeldFolder(roots[root]))
                throw new InvalidDataException("Invalid parent of a held child in the Delete record.");

            var volume = roots[root].Identity!.Value.Volume;
            var length = ReadCount(reader, stream, MinimumHeldChildBytes);
            var children = ImmutableArray.CreateBuilder<SavedChild>();
            var names = new HashSet<string>(StringComparer.Ordinal);
            for (var child = 0; child < length; child++)
            {
                token.ThrowIfCancellationRequested();
                var row = ReadEntry(reader, stream);
                var identity = ReadIdentity(reader);
                if (row.Identity.HasValue || identity.Volume != volume || !names.Add(row.Name))
                    throw new InvalidDataException("Invalid held child in the Delete record.");
                children.Add(new(row, identity, ReadDependencies(reader, stream, token)));
            }
            folders.Add(root, children.ToImmutable());
        }
        return folders;
    }

    private static bool IsHeldFolder(DeleteRoot root) => root.Identity.HasValue && root.Row.IsDirectory &&
        (root.Row.Attributes & FileAttributes.ReparsePoint) == 0;

    private static ImmutableArray<SavedDependency> ReadDependencies(BinaryReader reader, FileStream stream, CancellationToken token)
    {
        var count = ReadCount(reader, stream, HoldBytes);
        var dependencies = ImmutableArray.CreateBuilder<SavedDependency>();
        HashSet<SavedDependency>? seen = count > 1 ? [] : null;
        Span<byte> bytes = stackalloc byte[16];
        for (var index = 0; index < count; index++)
        {
            token.ThrowIfCancellationRequested();
            stream.ReadExactly(bytes);
            var hold = new SavedDependency(new Guid(bytes), (TransferAccess)reader.ReadByte());
            if (hold.Transfer == Guid.Empty || !Enum.IsDefined(hold.Access) || seen?.Add(hold) == false)
                throw new InvalidDataException("Invalid transfer dependency in the Delete record.");
            dependencies.Add(hold);
        }
        return dependencies.ToImmutable();
    }

    private static Saved.Transfer ReadTransferTail(BinaryReader reader, FileStream stream, Saved.Transfer saved,
        CancellationToken token)
    {
        Dictionary<int, EntryIdentity>? captures = null;
        Dictionary<FragmentEntry, FragmentEntry>? fragments = null;
        List<SavedName> names = [];
        FolderEntry[] entries = [.. saved.Sources.SelectMany(static source => source.Entries)];
        var synchronizes = saved.Kind is FileOperationKind.Sync or FileOperationKind.Mirror;
        var ended = false;
        var recordEnd = stream.Length;
        // Only complete appends can establish an entry's identity on Continue.
        while (recordEnd - stream.Position >= sizeof(int))
        {
            token.ThrowIfCancellationRequested();
            var start = stream.Position;
            var index = reader.ReadInt32();
            if (index == EndedMarker && synchronizes)
            {
                ended = true;
                continue;
            }
            ended = false;
            // The length of a fragment or a name, or the capture's identity, is not complete.
            if (recordEnd - stream.Position < ((index is FragmentMarker or NameMarker) ? sizeof(int) : CaptureBytes - sizeof(int)))
            {
                stream.Position = start;
                break;
            }
            if (index == FragmentMarker)
            {
                var length = reader.ReadInt32();
                if (length is < MinFragmentBytes or > MaxFragmentBytes)
                    throw new InvalidDataException("Invalid interrupted output length in the operation recovery record.");
                if (length > recordEnd - stream.Position)
                {
                    stream.Position = start;
                    break;
                }

                var end = stream.Position + length;
                var source = ReadFragmentEntry(reader, stream);
                var destination = ReadFragmentEntry(reader, stream);
                if (stream.Position != end || !saved.Sources.Any(folder => folder.Root.Identity.Volume == source.Parent.Volume) ||
                    destination.Parent.Volume != saved.Destination.Identity.Volume)
                    throw new InvalidDataException("Invalid interrupted output in the operation recovery record.");
                (fragments ??= [])[source] = destination;
                continue;
            }
            if (index == NameMarker)
            {
                var length = reader.ReadInt32();
                if (synchronizes || length is < MinNameBytes or > MaxNameBytes)
                    throw new InvalidDataException("Invalid entry name in the operation recovery record.");
                if (length > recordEnd - stream.Position)
                {
                    stream.Position = start;
                    break;
                }

                var end = stream.Position + length;
                var isNumberedFolder = reader.ReadByte();
                var name = new SavedName(ReadText(reader, stream), ReadText(reader, stream), isNumberedFolder == 1);
                if (stream.Position != end || isNumberedFolder > 1 || !IsEntryPath(name.Source) || !IsEntryPath(name.Path))
                    throw new InvalidDataException("Invalid entry name in the operation recovery record.");
                names.Add(name);
                continue;
            }

            var identity = ReadIdentity(reader);
            // A power loss can leave the end of the file as zeros, and no entry has an identity of zeros.
            if (index == 0 && identity == default)
            {
                stream.Position = start;
                break;
            }
            if ((uint)index >= (uint)entries.Length || entries[index].Identity.HasValue ||
                !(captures ??= []).TryAdd(index, identity))
                throw new InvalidDataException("Invalid captured selection identity in the operation recovery record.");
        }
        return saved with { Captures = captures, Fragments = fragments, Names = names, RunEnded = ended };
    }

    private static bool IsEntryPath(string path) =>
        WindowsPath.Extend(path) is not null && Path.GetDirectoryName(path) is not null && WindowsPath.IsLeaf(Path.GetFileName(path));

    private static Saved.Rename ReadStaged(BinaryReader reader, FileStream stream, Saved.Rename saved, CancellationToken token)
    {
        var staged = new Dictionary<int, StagedRename>();
        var recordEnd = stream.Length;
        // A torn last append is dropped. A staged append is flushed before its rename, so only a settled one can be lost,
        // and recovery then finds that entry by its identity.
        while (recordEnd - stream.Position >= 2 * sizeof(int))
        {
            token.ThrowIfCancellationRequested();
            var start = stream.Position;
            var marker = reader.ReadInt32();
            // No append starts with zero: a power loss can leave the unflushed end of the file as zeros.
            if (marker == 0)
            {
                stream.Position = start;
                break;
            }
            if (marker == SettledMarker)
            {
                staged.Remove(reader.ReadInt32());
                continue;
            }
            var length = reader.ReadInt32();
            if (marker != StagedMarker || length is < MinStagedBytes or > MaxStagedBytes)
                throw new InvalidDataException("Invalid entry in the Multi-Rename recovery record.");
            if (length > recordEnd - stream.Position)
            {
                stream.Position = start;
                break;
            }

            var end = stream.Position + length;
            var row = reader.ReadInt32();
            var identity = ReadIdentity(reader);
            var origin = ReadText(reader, stream);
            var temporary = ReadText(reader, stream);
            var destination = ReadText(reader, stream);
            var flags = reader.ReadByte();
            if (stream.Position != end || row < 0 || flags > (StagedDirectory | StagedNumbers) || !WindowsPath.IsLeaf(temporary) ||
                !IsEntryPath(origin) || !IsEntryPath(destination))
                throw new InvalidDataException("Invalid entry in the Multi-Rename recovery record.");
            staged[row] = new(row, identity, origin, temporary, destination,
                (flags & StagedDirectory) != 0, (flags & StagedNumbers) != 0);
        }
        return saved with { Staged = [.. staged.Values.OrderBy(static entry => entry.Row)] };
    }

    /// <remarks>The record lists no temporary files: their names carry the record's id, so recovery finds them.</remarks>
    private static Saved.Extract ReadExtract(BinaryReader reader, FileStream stream, TransferRoot archive, VolumeId volume,
        bool masked, CancellationToken token)
    {
        var destination = ReadRoot(reader, stream);
        var destinationVolume = new VolumeId(ReadText(reader, stream));
        var folder = ReadText(reader, stream, allowEmpty: true);
        var policy = (ExistingFiles)reader.ReadByte();
        if (!Enum.IsDefined(policy) || folder.Length > 0 && ArchiveCatalog.MapPath(folder, out _) != folder)
            throw new InvalidDataException("Invalid archive folder or policy in the copy out record.");
        var count = ReadCount(reader, stream, sizeof(int) + sizeof(char));
        var names = ImmutableArray.CreateBuilder<string>(count);
        for (var index = 0; index < count; index++)
        {
            token.ThrowIfCancellationRequested();
            var name = ReadText(reader, stream);
            if (!WindowsPath.IsLeaf(name))
                throw new InvalidDataException("Invalid selected name in the copy out record.");
            names.Add(name);
        }
        var mask = masked ? NameMask.Parse(ReadText(reader, stream))
            ?? throw new InvalidDataException("Invalid Files to unpack mask in the copy out record.") : null;
        RequireEnd(stream);
        return new Saved.Extract(archive, volume, destination, destinationVolume, folder, names.MoveToImmutable(), policy)
        {
            Mask = mask
        };
    }

    private static FragmentEntry ReadFragmentEntry(BinaryReader reader, FileStream stream)
    {
        var parent = ReadIdentity(reader);
        var identity = ReadIdentity(reader);
        var name = ReadText(reader, stream);
        if (parent.Volume != identity.Volume || !WindowsPath.IsLeaf(name))
            throw new InvalidDataException("Invalid interrupted output entry in the operation recovery record.");
        return new(parent, name, identity);
    }

    private static int ReadCount(BinaryReader reader, FileStream stream, int minimumRowBytes, bool allowEmpty = false)
    {
        var count = reader.ReadInt32();
        if (count < 0 || !allowEmpty && count == 0 || count > (stream.Length - stream.Position) / minimumRowBytes)
            throw new InvalidDataException("Invalid selection length in the operation recovery record.");
        return count;
    }

    private static void RequireEnd(FileStream stream)
    {
        if (stream.Position != stream.Length)
            throw new InvalidDataException("Unexpected data in the operation recovery record.");
    }

    private static FolderEntry ReadEntry(BinaryReader reader, FileStream stream)
    {
        var name = ReadText(reader, stream);
        if (!WindowsPath.IsLeaf(name))
            throw new InvalidDataException("Invalid selection name in the transfer recovery record.");
        var attributes = (FileAttributes)reader.ReadInt32();
        var size = reader.ReadInt64();
        var ticks = reader.ReadInt64();
        if (size < -1 || ticks < -1 || ticks > DateTime.MaxValue.Ticks)
            throw new InvalidDataException("Invalid file metadata in the transfer recovery record.");
        FileIdentity? identity = null;
        switch (reader.ReadByte())
        {
            case 1:
                Span<byte> guid = stackalloc byte[16];
                stream.ReadExactly(guid);
                var low = reader.ReadUInt64();
                var high = reader.ReadUInt64();
                identity = new(new Guid(guid), new UInt128(high, low));
                break;
            case 0:
                break;
            default:
                throw new InvalidDataException("Invalid file identity in the transfer recovery record.");
        }
        return new(name, attributes, size < 0 ? null : size, ticks < 0 ? null : new DateTimeOffset(ticks, TimeSpan.Zero), identity);
    }

    private static void WriteEntry(BinaryWriter writer, FolderEntry entry)
    {
        WriteText(writer, entry.Name);
        writer.Write((int)entry.Attributes);
        writer.Write(entry.Size ?? -1);
        writer.Write(entry.Modified?.UtcTicks ?? -1);
        writer.Write(entry.Identity.HasValue);
        if (entry.Identity is { } identity)
        {
            Span<byte> guid = stackalloc byte[16];
            identity.Volume.TryWriteBytes(guid);
            writer.Write(guid);
            writer.Write(unchecked((ulong)identity.FileId));
            writer.Write((ulong)(identity.FileId >> 64));
        }
    }

    private static TransferRoot ReadRoot(BinaryReader reader, FileStream stream)
    {
        var path = ReadText(reader, stream);
        if (WindowsPath.Extend(path) is null)
            throw new InvalidDataException("Invalid root in the folder transfer recovery record.");
        return new(path, ReadIdentity(reader));
    }

    private static EntryIdentity ReadIdentity(BinaryReader reader) =>
        new(reader.ReadUInt64(), reader.ReadUInt64(), reader.ReadUInt64());

    private static void WriteRoot(BinaryWriter writer, TransferRoot root)
    {
        WriteText(writer, root.Path);
        WriteIdentity(writer, root.Identity);
    }

    private static void WriteIdentity(BinaryWriter writer, EntryIdentity identity)
    {
        writer.Write(identity.Volume);
        writer.Write(identity.Low);
        writer.Write(identity.High);
    }

    private static string ReadText(BinaryReader reader, FileStream stream, bool allowEmpty = false)
    {
        var length = reader.ReadInt32();
        if (length is < 0 or > MaxPathLength || length == 0 && !allowEmpty)
            throw new InvalidDataException("Invalid text length in the folder transfer recovery record.");
        return string.Create(length, stream, static (chars, file) => file.ReadExactly(MemoryMarshal.AsBytes(chars)));
    }

    private static void WriteText(BinaryWriter writer, string text, bool allowEmpty = false)
    {
        if (text.Length is < 0 or > MaxPathLength || text.Length == 0 && !allowEmpty)
            throw new InvalidDataException("Text in the folder transfer recovery record is too long.");
        writer.Write(text.Length);
        writer.Write(MemoryMarshal.AsBytes(text.AsSpan()));
    }

    /// <param name="Source">The first source folder; a record of several folders lists the others after it.</param>
    internal abstract record Saved(FileOperationKind Kind, TransferRoot Source, VolumeId SourceVolume)
    {
        /// <summary>The folder the operation reads, as the list of interrupted operations names it.</summary>
        internal virtual string DisplayPath => Source.Path;

        /// <param name="Sources">The source folders in order. A capture's index counts the entries of every folder before it.</param>
        internal sealed record Transfer(FileOperationKind Kind, ImmutableArray<SavedSource> Sources,
            TransferRoot Destination, VolumeId DestinationVolume, ExistingFiles Policy)
            : Saved(Kind, Sources[0].Root, Sources[0].Volume)
        {
            internal IReadOnlyDictionary<int, EntryIdentity>? Captures { get; init; }
            internal IReadOnlyDictionary<FragmentEntry, FragmentEntry>? Fragments { get; init; }

            /// <summary>The names that the order of the selection does not tell, oldest first.</summary>
            internal IReadOnlyList<SavedName> Names { get; init; } = [];

            /// <summary>Every run of a Sync or Mirror ended with its cut-off outputs in <see cref="Fragments"/>. False after
            /// a run that ended without a clean exit, which can have left an output that nothing names.</summary>
            internal bool RunEnded { get; init; }

            internal string? DestinationName { get; init; }
            internal NameMask? Filter { get; init; }
            internal string? RelativeBase { get; init; }
            internal bool Verify { get; init; }
            internal FileMatch Match { get; init; }
            internal bool HasMatch => Match.ByContent || Match.IgnoreDate;
            /// <summary>What a Copy or Move saves in <see cref="OptionsTransferFormat"/>.</summary>
            internal bool HasOptions => RelativeBase is not null || Verify || HasMatch && Kind is FileOperationKind.Copy or FileOperationKind.Move;
            internal string DestinationPath => DestinationName is { } name ? Path.Join(Destination.Path, name) : Destination.Path;
            internal override string DisplayPath => DescribeSource().Path;

            /// <summary>The destination files that the runs left cut off; null when the record may not name all of them.</summary>
            internal IReadOnlySet<EntryIdentity>? CutOffOutputs() => RunEnded
                ? Fragments?.Values.Select(static output => output.Identity).ToHashSet() ?? []
                : null;

            internal TransferSource DescribeSource()
            {
                if (Kind is not (FileOperationKind.Copy or FileOperationKind.Move))
                    return new TransferSource.Folder(Source.Path) { Match = Match };
                return Sources is [var only] ? Selection(only)
                    : new TransferSource.Selections([.. Sources.Select(Selection)]);

                TransferSource.Selection Selection(SavedSource source) => new(source.Root.Path, source.Entries)
                {
                    Filter = Filter,
                    RelativeBase = RelativeBase,
                    Verify = Verify,
                    Match = Match
                };
            }
        }

        /// <param name="Folders">The folders in order. Only a Delete of one folder holds entries for a transfer.</param>
        internal sealed record Delete(ImmutableArray<SavedDeleteFolder> Folders)
            : Saved(FileOperationKind.Delete, Folders[0].Root, Folders[0].Volume)
        {
            /// <summary>The first folder's entries, which <see cref="Holds"/> and <see cref="HeldChildren"/> index.</summary>
            internal IReadOnlyList<DeleteRoot> Roots => Folders[0].Roots;
            internal IReadOnlyDictionary<int, ImmutableArray<SavedDependency>>? Holds { get; init; }
            internal IReadOnlyDictionary<int, ImmutableArray<SavedChild>>? HeldChildren { get; init; }
            internal bool HasHolds => Holds is { Count: > 0 } || HeldChildren is { Count: > 0 };
            internal override string DisplayPath => SourceFolder.CommonFolder(Folders.Select(static folder => folder.Root.Path));
        }

        /// <summary>A copy out. <see cref="Saved.Source"/> is the archive file.</summary>
        /// <param name="Folder">The archive folder the names were selected in; empty for the archive's root.</param>
        internal sealed record Extract(TransferRoot Source, VolumeId SourceVolume, TransferRoot Destination, VolumeId DestinationVolume,
            string Folder, ImmutableArray<string> Names, ExistingFiles Policy) : Saved(FileOperationKind.Extract, Source, SourceVolume)
        {
            /// <summary>See <see cref="ExtractSelection.Mask"/>.</summary>
            internal NameMask? Mask { get; init; }
        }

        /// <summary>A Multi-Rename batch. <see cref="Saved.Source"/> is the folder of its first temporary name.</summary>
        internal sealed record Rename(TransferRoot Source, VolumeId SourceVolume) : Saved(FileOperationKind.Rename, Source, SourceVolume)
        {
            /// <summary>The entries that the record still lists at a temporary name.</summary>
            internal ImmutableArray<StagedRename> Staged { get; init; } = [];
        }
    }

    /// <summary>An entry that a batch moves to <see cref="Temporary"/>, a name in the folder of <see cref="Origin"/>.</summary>
    /// <param name="Row">Names the entry within the record.</param>
    /// <param name="Numbers">A taken destination gets a number instead of failing.</param>
    internal sealed record StagedRename(int Row, EntryIdentity Identity, string Origin, string Temporary, string Destination,
        bool IsDirectory, bool Numbers);

    /// <summary>A source folder of a Copy or Move and its selected entries.</summary>
    internal sealed record SavedSource(TransferRoot Root, VolumeId Volume, ImmutableArray<FolderEntry> Entries);

    /// <summary>A folder of a Delete and its selected entries with the identities captured before the record was written.</summary>
    internal sealed record SavedDeleteFolder(TransferRoot Root, VolumeId Volume, IReadOnlyList<DeleteRoot> Roots);

    internal enum TransferAccess : byte { Read, Write }
    internal readonly record struct SavedDependency(Guid Transfer, TransferAccess Access);
    internal sealed record SavedChild(FolderEntry Row, EntryIdentity Identity, ImmutableArray<SavedDependency> Transfers);
    internal sealed record CompletedTransfer(EntryIdentity SourceParent, EntryIdentity DestinationParent, TransferSource Source,
        TransferReport Report);
    internal readonly record struct Capture(int Index, EntryIdentity Identity);
    internal readonly record struct FragmentEntry(EntryIdentity Parent, string Name, EntryIdentity Identity);

    /// <summary>The destination path that a selected entry of a Copy or Move has.</summary>
    /// <param name="IsNumberedFolder">The path is the folder that was made under a number for the source folder.</param>
    internal readonly record struct SavedName(string Source, string Path, bool IsNumberedFolder);

    internal sealed class Lease(OperationRecovery owner, Guid id, Saved saved, CancellationToken token,
        FileStream? claim = null, TaskCompletionSource<CompletedTransfer?>? completion = null) : IDisposable
    {
        private readonly bool _startedHere = claim is null;
        // A run names every output it cuts off, so the record names them all when no earlier run ended without the marker.
        private readonly bool _namesCutOff = claim is null || saved is Saved.Transfer { RunEnded: true };
        // The names to write with the record, until it is written.
        private readonly List<SavedName> _names = [];
        private FileStream? _claim = claim;
        private EntryEditOutcome? _failure;
        private bool _goesOn;
        private Action<bool>? _publish;

        internal bool WriteFailed => _failure is not null;
        internal bool IsWritten => _claim is not null;
        internal Guid Id => id;
        internal Saved Intent => saved;

        internal void ObserveRecord(Action<bool> publish)
        {
            _publish = publish;
            if (_claim is not null)
                publish(true);
        }

        internal EntryEditOutcome? SaveFragment(FragmentEntry source, FragmentEntry destination)
        {
            if (_claim is not { } file || !AppendsOutputs)
                return null;

            try
            {
                if (source.Name.Length is <= 0 or > MaxPathLength || destination.Name.Length is <= 0 or > MaxPathLength)
                    throw new InvalidDataException("Invalid name length for an interrupted output.");
                var length = 2 * FragmentEntryBytes + (source.Name.Length + destination.Name.Length) * sizeof(char);
                using var writer = new BinaryWriter(file, Encoding.UTF8, leaveOpen: true);
                writer.Write(FragmentMarker);
                writer.Write(length);
                WriteFragmentEntry(writer, source);
                WriteFragmentEntry(writer, destination);
                file.Flush(flushToDisk: true);
                return null;
            }
            catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                return _failure = new EntryEditOutcome.RecoveryFailed(owner.PathFor(id), error.HResult);
            }
        }

        /// <summary>Saves the name of a selected entry. A record that is not written yet takes the name when it is.</summary>
        /// <remarks>After a failed write, <see cref="BeforeChange"/> refuses every change.</remarks>
        internal void SaveName(SavedName name)
        {
            if (_failure is not null)
                return;
            if (_claim is not { } file)
            {
                _names.Add(name);
                return;
            }
            try
            {
                using var writer = new BinaryWriter(file, Encoding.UTF8, leaveOpen: true);
                WriteName(writer, name);
                file.Flush(flushToDisk: true);
            }
            catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                _failure = new EntryEditOutcome.RecoveryFailed(owner.PathFor(id), error.HResult);
            }
        }

        private static void WriteName(BinaryWriter writer, SavedName name)
        {
            writer.Write(NameMarker);
            writer.Write(sizeof(byte) + 2 * sizeof(int) + (name.Source.Length + name.Path.Length) * sizeof(char));
            writer.Write(name.IsNumberedFolder);
            WriteText(writer, name.Source);
            WriteText(writer, name.Path);
        }

        // A plain Sync's record ends after its header, which older versions require.
        private bool AppendsOutputs => saved is Saved.Transfer transfer &&
            (transfer.Kind is FileOperationKind.Copy or FileOperationKind.Move || transfer.Match != default);

        /// <summary>Marks that this run ended with every output it cut off saved, so Continue trusts the rule for the others.</summary>
        /// <remarks>Writes nothing after an append of this record failed or after an earlier run that ended without the
        /// marker; a failed write leaves none either. Continue then reads every file that the rule alone would keep.</remarks>
        private void SaveEnded()
        {
            if (_claim is not { } file || _failure is not null || !_namesCutOff || !AppendsOutputs ||
                saved.Kind is not (FileOperationKind.Sync or FileOperationKind.Mirror))
                return;
            try
            {
                using var writer = new BinaryWriter(file, Encoding.UTF8, leaveOpen: true);
                writer.Write(EndedMarker);
                file.Flush(flushToDisk: true);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                _failure = new EntryEditOutcome.RecoveryFailed(owner.PathFor(id), error.HResult);
            }
        }

        /// <summary>Saves a temporary name before the rename that uses it.</summary>
        internal EntryEditOutcome? SaveStaged(StagedRename entry)
        {
            if (_failure is not null)
                return _failure;
            var file = _claim ?? throw new InvalidOperationException("The Multi-Rename record has not been written.");
            try
            {
                var length = sizeof(int) + 3 * sizeof(ulong) + 3 * sizeof(int) +
                    (entry.Origin.Length + entry.Temporary.Length + entry.Destination.Length) * sizeof(char) + sizeof(byte);
                using var writer = new BinaryWriter(file, Encoding.UTF8, leaveOpen: true);
                writer.Write(StagedMarker);
                writer.Write(length);
                writer.Write(entry.Row);
                WriteIdentity(writer, entry.Identity);
                WriteText(writer, entry.Origin);
                WriteText(writer, entry.Temporary);
                WriteText(writer, entry.Destination);
                writer.Write((byte)((entry.IsDirectory ? StagedDirectory : 0) | (entry.Numbers ? StagedNumbers : 0)));
                file.Flush(flushToDisk: true);
                return null;
            }
            catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                return _failure = new EntryEditOutcome.RecoveryFailed(owner.PathFor(id), error.HResult);
            }
        }

        /// <remarks>
        /// Not flushed to disk: after a power loss, the entry is found by its identity at its destination or old name.
        /// A failure here leaves a record that recovery settles the same way.
        /// </remarks>
        internal EntryEditOutcome? SaveSettled(int row)
        {
            if (_claim is not { } file || _failure is not null)
                return null;
            try
            {
                using var writer = new BinaryWriter(file, Encoding.UTF8, leaveOpen: true);
                writer.Write(SettledMarker);
                writer.Write(row);
                file.Flush(flushToDisk: false);
                return null;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                return new EntryEditOutcome.RecoveryFailed(owner.PathFor(id), error.HResult);
            }
        }

        private static void WriteFragmentEntry(BinaryWriter writer, FragmentEntry entry)
        {
            WriteIdentity(writer, entry.Parent);
            WriteIdentity(writer, entry.Identity);
            WriteText(writer, entry.Name);
        }

        internal EntryEditOutcome? BeforeChange(CancellationToken stop, Capture? capture = null)
        {
            stop.ThrowIfCancellationRequested();
            if (_failure is not null || _claim is not null && capture is null)
                return _failure;

            var path = owner.PathFor(id);
            var staging = Path.ChangeExtension(path, ".pending");
            try
            {
                if (_claim is not null && capture is { } next)
                {
                    using var writer = new BinaryWriter(_claim, Encoding.UTF8, leaveOpen: true);
                    WriteCapture(writer, next);
                    // Continue of a Move must not take a new file that has the name of one already moved. A Copy
                    // compares the content, so it does not wait for the disk at each entry.
                    _claim.Flush(flushToDisk: saved.Kind == FileOperationKind.Move);
                    return null;
                }

                var stream = new FileStream(staging, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Delete);
                try
                {
                    using (var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true))
                    {
                        writer.Write(saved switch
                        {
                            Saved.Delete { Folders.Length: > 1 } => FoldersDeleteFormat,
                            Saved.Delete { HeldChildren.Count: > 0 } => HeldChildrenFormat,
                            Saved.Delete { Holds.Count: > 0 } => HeldDeleteFormat,
                            Saved.Transfer { HasOptions: true } => OptionsTransferFormat,
                            Saved.Transfer { HasMatch: true } => MatchedSyncFormat,
                            Saved.Transfer { Sources.Length: > 1 } => FoldersTransferFormat,
                            Saved.Transfer { Filter: not null } => FilteredTransferFormat,
                            Saved.Transfer { DestinationName: not null } => NamedTransferFormat,
                            Saved.Rename => RenameFormat,
                            Saved.Extract { Mask: not null } => MaskedExtractFormat,
                            Saved.Extract => ExtractFormat,
                            _ => Format
                        });
                        writer.Write((byte)saved.Kind);
                        WriteRoot(writer, saved.Source);
                        WriteText(writer, saved.SourceVolume.Value);
                        WriteSelection(writer, stop);
                        if (capture is { } first)
                            WriteCapture(writer, first);
                        foreach (var name in _names)
                            WriteName(writer, name);
                    }
                    stop.ThrowIfCancellationRequested();
                    stream.Flush(flushToDisk: true);
                    stop.ThrowIfCancellationRequested();
                    File.Move(staging, path);
                    _claim = stream;
                    _publish?.Invoke(true);
                }
                finally
                {
                    if (_claim is null)
                    {
                        stream.Dispose();
                        File.Delete(staging);
                    }
                }
                return null;
            }
            catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                return _failure = new EntryEditOutcome.RecoveryFailed(path, error.HResult);
            }
        }

        private static void WriteCapture(BinaryWriter writer, Capture capture)
        {
            writer.Write(capture.Index);
            WriteIdentity(writer, capture.Identity);
        }

        private void WriteSelection(BinaryWriter writer, CancellationToken stop)
        {
            if (saved is Saved.Delete { Folders.Length: > 1 } folders)
            {
                if (folders.HasHolds)
                    throw new InvalidDataException("A Delete of several folders cannot hold entries for a transfer.");
                WriteFolders(writer, [.. folders.Folders.Select(static folder => (folder.Root, folder.Volume))]);
                foreach (var folder in folders.Folders)
                    WriteDeleteRoots(writer, folder.Roots, stop);
            }
            else if (saved is Saved.Delete delete)
            {
                WriteDeleteRoots(writer, delete.Roots, stop);
                if (delete.Holds is { Count: > 0 } holds)
                    WriteHolds(writer, holds, delete.Roots.Count, stop);
                else if (delete.HeldChildren is { Count: > 0 })
                    writer.Write(0);
                if (delete.HeldChildren is { Count: > 0 } children)
                    WriteHeldChildren(writer, delete, children, stop);
            }
            else if (saved is Saved.Extract extract)
            {
                WriteRoot(writer, extract.Destination);
                WriteText(writer, extract.DestinationVolume.Value);
                WriteText(writer, extract.Folder, allowEmpty: true);
                writer.Write((byte)extract.Policy);
                writer.Write(extract.Names.Length);
                foreach (var name in extract.Names)
                    WriteText(writer, name);
                if (extract.Mask is { } mask)
                    WriteText(writer, mask.Text);
            }
            else if (saved is Saved.Transfer transfer)
            {
                WriteRoot(writer, transfer.Destination);
                WriteText(writer, transfer.DestinationVolume.Value);
                if (transfer is { HasMatch: true, HasOptions: false })
                {
                    writer.Write((byte)((transfer.Match.ByContent ? ComparesContent : 0) | (transfer.Match.IgnoreDate ? IgnoresDates : 0)));
                    return;
                }
                if (transfer.HasOptions)
                {
                    WriteText(writer, transfer.DestinationName ?? string.Empty, allowEmpty: true);
                    WriteText(writer, transfer.Filter?.Text ?? string.Empty, allowEmpty: true);
                    writer.Write((byte)((transfer.Verify ? VerifiesCopies : 0) | (transfer.RelativeBase is null ? 0 : KeepsFolderPaths) |
                        (transfer.Match.ByContent ? ComparesCopiedContent : 0) | (transfer.Match.IgnoreDate ? IgnoresCopiedDates : 0)));
                    if (transfer.RelativeBase is { } relativeBase)
                        WriteText(writer, relativeBase);
                    writer.Write((byte)transfer.Policy);
                    WriteFolders(writer, [.. transfer.Sources.Select(static source => (source.Root, source.Volume))]);
                    foreach (var source in transfer.Sources)
                        WriteEntries(writer, source.Entries, stop);
                    return;
                }
                if (transfer.Sources.Length > 1)
                {
                    if (transfer.DestinationName is not null)
                        throw new InvalidDataException("A transfer of several folders keeps the entries' own names.");
                    WriteText(writer, transfer.Filter?.Text ?? string.Empty, allowEmpty: true);
                    writer.Write((byte)transfer.Policy);
                    WriteFolders(writer, [.. transfer.Sources.Select(static source => (source.Root, source.Volume))]);
                    foreach (var source in transfer.Sources)
                        WriteEntries(writer, source.Entries, stop);
                    return;
                }
                if (transfer.Filter is { } filter)
                {
                    WriteText(writer, transfer.DestinationName ?? string.Empty, allowEmpty: true);
                    WriteText(writer, filter.Text);
                }
                else if (transfer.DestinationName is { } name)
                    WriteText(writer, name);
                var entries = transfer.Sources[0].Entries;
                if (entries.IsEmpty)
                    return;
                writer.Write((byte)transfer.Policy);
                WriteEntries(writer, entries, stop);
            }
        }

        private static void WriteEntries(BinaryWriter writer, ImmutableArray<FolderEntry> entries, CancellationToken stop)
        {
            writer.Write(entries.Length);
            foreach (var entry in entries)
            {
                stop.ThrowIfCancellationRequested();
                WriteEntry(writer, entry);
            }
        }

        private static void WriteDeleteRoots(BinaryWriter writer, IReadOnlyList<DeleteRoot> roots, CancellationToken stop)
        {
            writer.Write(roots.Count);
            foreach (var root in roots)
            {
                stop.ThrowIfCancellationRequested();
                WriteEntry(writer, root.Row with { Identity = null });
                // Zeros stand for a file that was selected without an identity.
                WriteIdentity(writer, root.Identity ?? (root.Row.IsDirectory
                    ? throw new InvalidDataException("A folder of a Delete has no verified identity.") : default(EntryIdentity)));
            }
        }

        /// <summary>Writes the count of folders and every folder after the first, which the record's header holds.</summary>
        private static void WriteFolders(BinaryWriter writer, ImmutableArray<(TransferRoot Root, VolumeId Volume)> folders)
        {
            writer.Write(folders.Length);
            foreach (var (root, volume) in folders.AsSpan()[1..])
            {
                WriteRoot(writer, root);
                WriteText(writer, volume.Value);
            }
        }

        private static void WriteHolds(BinaryWriter writer, IReadOnlyDictionary<int, ImmutableArray<SavedDependency>> holds,
            int roots, CancellationToken stop)
        {
            writer.Write(holds.Count);
            foreach (var (root, dependencies) in holds)
            {
                stop.ThrowIfCancellationRequested();
                if ((uint)root >= (uint)roots)
                    throw new InvalidDataException("Invalid held root in the Delete record.");
                writer.Write(root);
                WriteDependencies(writer, dependencies, stop);
            }
        }

        private static void WriteHeldChildren(BinaryWriter writer, Saved.Delete delete,
            IReadOnlyDictionary<int, ImmutableArray<SavedChild>> children, CancellationToken stop)
        {
            writer.Write(children.Count);
            foreach (var (root, entries) in children)
            {
                stop.ThrowIfCancellationRequested();
                if ((uint)root >= (uint)delete.Roots.Count || !IsHeldFolder(delete.Roots[root]) || entries.IsDefaultOrEmpty ||
                    delete.Holds?.ContainsKey(root) == true)
                    throw new InvalidDataException("Invalid parent of a held child in the Delete record.");
                var volume = delete.Roots[root].Identity!.Value.Volume;
                writer.Write(root);
                writer.Write(entries.Length);
                var names = new HashSet<string>(StringComparer.Ordinal);
                foreach (var child in entries)
                {
                    stop.ThrowIfCancellationRequested();
                    if (child.Identity.Volume != volume || !WindowsPath.IsLeaf(child.Row.Name) || !names.Add(child.Row.Name))
                        throw new InvalidDataException("Invalid held child in the Delete record.");
                    WriteEntry(writer, child.Row with { Identity = null });
                    WriteIdentity(writer, child.Identity);
                    WriteDependencies(writer, child.Transfers, stop);
                }
            }
        }

        private static void WriteDependencies(BinaryWriter writer, ImmutableArray<SavedDependency> dependencies, CancellationToken stop)
        {
            if (dependencies.IsDefaultOrEmpty)
                throw new InvalidDataException("A held entry requires a transfer dependency.");
            writer.Write(dependencies.Length);
            HashSet<SavedDependency>? seen = dependencies.Length > 1 ? [] : null;
            Span<byte> bytes = stackalloc byte[16];
            foreach (var dependency in dependencies)
            {
                stop.ThrowIfCancellationRequested();
                if (dependency.Transfer == Guid.Empty || !Enum.IsDefined(dependency.Access) || seen?.Add(dependency) == false)
                    throw new InvalidDataException("Invalid transfer dependency in the Delete record.");
                dependency.Transfer.TryWriteBytes(bytes);
                writer.Write(bytes);
                writer.Write((byte)dependency.Access);
            }
        }

        internal TransferReport Finish(TransferReport report)
        {
            // The transfer goes on under this record, so a Delete that waits for it waits on.
            if (report.Lost is not null)
            {
                _goesOn = IsWritten;
                return report with { RecoveryId = IsWritten ? id : null };
            }
            if (saved is Saved.Transfer transfer)
                completion?.TrySetResult(new(transfer.Source.Identity, transfer.Destination.Identity, transfer.DescribeSource(), report));
            if (!report.CanRetireRecovery || report.Mirror is { Failure: not null } or { Refusals.IsEmpty: false })
            {
                SaveEnded();
                return report with { RecoveryId = IsWritten ? id : null };
            }
            return Retire() is { } failure ? report with { RecoveryFailure = failure } : report;
        }

        internal DeleteReport Finish(DeleteReport report)
        {
            if (report.Stopped || report.Failure is not null ||
                report.Issues.Any(static issue => issue.Outcome is not DeleteOutcome.KeptForTransfer))
                return report with { RecoveryId = IsWritten ? id : null };
            return Retire() is { } failure ? report with { Failure = failure } : report;
        }

        /// <summary>Retires the record when every selected entry reached its end state; otherwise Continue can finish it.</summary>
        internal ExtractReport Finish(ExtractReport report)
        {
            if (report.Stopped || report.Failure is not null || report.Items.Any(static item =>
                    item.Outcome is ExtractOutcome.Failed or ExtractOutcome.ReadFailed or ExtractOutcome.Damaged or ExtractOutcome.NameInUse))
                return report;
            return Retire() is { } failure ? report with { RecoveryFailure = failure } : report;
        }

        internal RenameReport Finish(RenameReport report)
        {
            if (report.HoldsTemporary)
                return report;
            return Retire() is { } failure ? report with { RecoveryFailure = failure } : report;
        }

        private EntryEditOutcome? Retire()
        {
            if (_claim is null || token.IsCancellationRequested)
                return null;
            var path = owner.PathFor(id);
            try
            {
                File.Delete(path);
                _publish?.Invoke(false);
                return null;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                return new EntryEditOutcome.RecoveryFailed(path, error.HResult);
            }
        }

        public void Dispose()
        {
            if (!_goesOn)
                completion?.TrySetResult(null);
            try
            {
                _claim?.Dispose();
            }
            finally
            {
                if (_startedHere && !_goesOn && completion is not null)
                    owner._transfers.TryRemove(new KeyValuePair<Guid, TaskCompletionSource<CompletedTransfer?>>(id, completion));
            }
        }
    }
}
