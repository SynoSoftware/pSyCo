using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using static Syno.Files.EntryEdits;

namespace Syno.Files;

public enum FileOperationKind { Sync, Mirror, Copy, Move, Delete, Rename, Extract, Attributes }

public sealed record InterruptedOperation(Guid Id, FileOperationKind Kind, string Source, string? Destination);

public sealed record OperationRecoveryIssue(Guid Id, int HResult);

public sealed record OperationRecoverySnapshot(ImmutableArray<InterruptedOperation> Operations,
    ImmutableArray<OperationRecoveryIssue> Issues);

/// <remarks><see cref="Incomplete"/>: a Multi-Rename entry kept its temporary name, so its record stays.</remarks>
public enum InterruptedDismissal { Dismissed, Missing, InUse, Incomplete }

/// <summary>Stores the intent and verified roots of a started operation.</summary>
[SupportedOSPlatform("windows")]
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
    private const int MaxPathLength = 32_767;
    private const int SharingViolation = unchecked((int)0x80070020);
    private readonly ConcurrentDictionary<Guid, TaskCompletionSource<CompletedTransfer?>> _transfers = new();

    internal Lease Prepare(TransferScope scope, TransferRoot source, VolumeId sourceVolume,
        TransferRoot destination, VolumeId destinationVolume, ExistingFiles policy,
        CancellationToken token)
    {
        var id = Guid.NewGuid();
        var completion = _transfers.GetOrAdd(id, static _ => new(TaskCreationOptions.RunContinuationsAsynchronously));
        var selection = scope.Source as TransferSource.Selection;
        var saved = new Saved.Transfer(scope.Kind, source, sourceVolume, destination, destinationVolume, policy,
            selection?.Entries ?? []) { DestinationName = scope.DestinationName, Filter = selection?.Filter };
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
                operations.Add(new(id, saved.Kind, saved.Source.Path, saved switch
                {
                    Saved.Transfer transfer => transfer.DestinationPath,
                    Saved.Extract extract => extract.Destination.Path,
                    _ => null
                }));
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
        if (stream.Read(format) != format.Length || BinaryPrimitives.ReadInt32LittleEndian(format) is not (RenameFormat or ExtractFormat))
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
            or ExtractFormat or FilteredTransferFormat))
            throw new InvalidDataException("Unknown operation recovery format.");
        var kind = (FileOperationKind)reader.ReadByte();
        if (!Enum.IsDefined(kind) || kind == FileOperationKind.Attributes || (format is HeldDeleteFormat or HeldChildrenFormat) && kind != FileOperationKind.Delete ||
            format is (NamedTransferFormat or FilteredTransferFormat) && kind is not (FileOperationKind.Copy or FileOperationKind.Move) ||
            (format == RenameFormat) != (kind == FileOperationKind.Rename) ||
            (format == ExtractFormat) != (kind == FileOperationKind.Extract))
            throw new InvalidDataException("Unknown operation kind.");
        var source = ReadRoot(reader, stream);
        var volume = new VolumeId(ReadText(reader, stream));
        if (kind == FileOperationKind.Extract)
            return ReadExtract(reader, stream, source, volume, token);
        if (kind == FileOperationKind.Rename)
        {
            var rename = new Saved.Rename(source, volume);
            return includeSelection ? ReadStaged(reader, stream, rename, token) : rename;
        }
        if (kind == FileOperationKind.Delete)
        {
            var count = ReadCount(reader, stream, MinimumRowBytes + 3 * sizeof(ulong));
            if (!includeSelection)
                return new Saved.Delete(source, volume, []);
            List<DeleteRoot> roots = [];
            for (var index = 0; index < count; index++)
            {
                token.ThrowIfCancellationRequested();
                roots.Add(new(ReadEntry(reader, stream), ReadIdentity(reader)));
            }
            var holds = format is HeldDeleteFormat or HeldChildrenFormat ? ReadHolds(reader, stream, count, token) : null;
            var children = format == HeldChildrenFormat ? ReadHeldChildren(reader, stream, roots, token) : null;
            if (format == HeldDeleteFormat && holds!.Count == 0 ||
                children is not null && holds is not null && children.Keys.Any(holds.ContainsKey))
                throw new InvalidDataException("Invalid held selection in the Delete record.");
            RequireEnd(stream);
            return new Saved.Delete(source, volume, roots) { Holds = holds, HeldChildren = children };
        }
        var saved = new Saved.Transfer(kind, source, volume,
            ReadRoot(reader, stream), new(ReadText(reader, stream)), ExistingFiles.UpdateChanged, []);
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
        if (format == FilteredTransferFormat)
        {
            var filter = NameMask.Parse(ReadText(reader, stream)) ??
                throw new InvalidDataException("Invalid copy filter in the transfer record.");
            saved = saved with { Filter = filter };
        }
        if (kind is FileOperationKind.Copy or FileOperationKind.Move)
        {
            var policy = (ExistingFiles)reader.ReadByte();
            if (!Enum.IsDefined(policy))
                throw new InvalidDataException("Unknown existing-file policy.");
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
            saved = saved with { Policy = policy, Entries = rows.ToImmutable() };
            return ReadTransferTail(reader, stream, saved, token);
        }
        RequireEnd(stream);
        return saved;
    }

    private const int MinimumRowBytes = sizeof(int) + sizeof(char) + sizeof(int) + 2 * sizeof(long) + sizeof(byte);
    private const int CaptureBytes = sizeof(int) + 3 * sizeof(ulong);
    private const int FragmentMarker = -1;
    private const int FragmentEntryBytes = 6 * sizeof(ulong) + sizeof(int);
    private const int MinFragmentBytes = 2 * (FragmentEntryBytes + sizeof(char));
    private const int MaxFragmentBytes = 2 * (FragmentEntryBytes + MaxPathLength * sizeof(char));
    private const int StagedMarker = -2;
    private const int SettledMarker = -3;
    private const byte StagedDirectory = 1;
    private const byte StagedNumbers = 2;
    private const int MinStagedBytes = sizeof(int) + 3 * sizeof(ulong) + 3 * (sizeof(int) + sizeof(char)) + sizeof(byte);
    private const int MaxStagedBytes = sizeof(int) + 3 * sizeof(ulong) + 3 * (sizeof(int) + MaxPathLength * sizeof(char)) + sizeof(byte);
    private const int HoldBytes = 16 + sizeof(byte);
    private const int MinimumHeldChildBytes = MinimumRowBytes + 3 * sizeof(ulong) + sizeof(int) + HoldBytes;

    private static Dictionary<int, ImmutableArray<SavedDependency>> ReadHolds(BinaryReader reader, FileStream stream,
        int roots, CancellationToken token)
    {
        var count = ReadCount(reader, stream, 2 * sizeof(int) + HoldBytes, allowEmpty: true);
        if (count > roots)
            throw new InvalidDataException("More held roots than selected entries in the Delete record.");

        var holds = new Dictionary<int, ImmutableArray<SavedDependency>>();
        for (var index = 0; index < count; index++)
        {
            token.ThrowIfCancellationRequested();
            var root = reader.ReadInt32();
            if ((uint)root >= (uint)roots || holds.ContainsKey(root))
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
        var recordEnd = stream.Length;
        // Only complete appends can establish an entry's identity on Continue.
        while (recordEnd - stream.Position >= CaptureBytes)
        {
            token.ThrowIfCancellationRequested();
            var start = stream.Position;
            var index = reader.ReadInt32();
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
                if (stream.Position != end || source.Parent.Volume != saved.Source.Identity.Volume ||
                    destination.Parent.Volume != saved.Destination.Identity.Volume)
                    throw new InvalidDataException("Invalid interrupted output in the operation recovery record.");
                (fragments ??= [])[source] = destination;
                continue;
            }

            var identity = ReadIdentity(reader);
            if ((uint)index >= (uint)saved.Entries.Length || saved.Entries[index].Identity.HasValue ||
                !(captures ??= []).TryAdd(index, identity))
                throw new InvalidDataException("Invalid captured selection identity in the operation recovery record.");
        }
        return saved with { Captures = captures, Fragments = fragments };
    }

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

        static bool IsEntryPath(string path) =>
            WindowsPath.Extend(path) is not null && Path.GetDirectoryName(path) is not null && WindowsPath.IsLeaf(Path.GetFileName(path));
    }

    /// <remarks>The record lists no temporary files: their names carry the record's id, so recovery finds them.</remarks>
    private static Saved.Extract ReadExtract(BinaryReader reader, FileStream stream, TransferRoot archive, VolumeId volume,
        CancellationToken token)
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
        RequireEnd(stream);
        return new Saved.Extract(archive, volume, destination, destinationVolume, folder, names.MoveToImmutable(), policy);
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

    internal abstract record Saved(FileOperationKind Kind, TransferRoot Source, VolumeId SourceVolume)
    {
        internal sealed record Transfer(FileOperationKind Kind, TransferRoot Source, VolumeId SourceVolume,
            TransferRoot Destination, VolumeId DestinationVolume, ExistingFiles Policy, ImmutableArray<FolderEntry> Entries)
            : Saved(Kind, Source, SourceVolume)
        {
            internal IReadOnlyDictionary<int, EntryIdentity>? Captures { get; init; }
            internal IReadOnlyDictionary<FragmentEntry, FragmentEntry>? Fragments { get; init; }
            internal string? DestinationName { get; init; }
            internal NameMask? Filter { get; init; }
            internal string DestinationPath => DestinationName is { } name ? Path.Join(Destination.Path, name) : Destination.Path;

            internal TransferSource DescribeSource() => Kind is FileOperationKind.Copy or FileOperationKind.Move
                ? new TransferSource.Selection(Source.Path, Entries) { Filter = Filter } : new TransferSource.Folder(Source.Path);
        }

        internal sealed record Delete(TransferRoot Source, VolumeId SourceVolume, IReadOnlyList<DeleteRoot> Roots)
            : Saved(FileOperationKind.Delete, Source, SourceVolume)
        {
            internal IReadOnlyDictionary<int, ImmutableArray<SavedDependency>>? Holds { get; init; }
            internal IReadOnlyDictionary<int, ImmutableArray<SavedChild>>? HeldChildren { get; init; }
            internal bool HasHolds => Holds is { Count: > 0 } || HeldChildren is { Count: > 0 };
        }

        /// <summary>A copy out. <see cref="Saved.Source"/> is the archive file.</summary>
        /// <param name="Folder">The archive folder the names were selected in; empty for the archive's root.</param>
        internal sealed record Extract(TransferRoot Source, VolumeId SourceVolume, TransferRoot Destination, VolumeId DestinationVolume,
            string Folder, ImmutableArray<string> Names, ExistingFiles Policy) : Saved(FileOperationKind.Extract, Source, SourceVolume);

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

    internal enum TransferAccess : byte { Read, Write }
    internal readonly record struct SavedDependency(Guid Transfer, TransferAccess Access);
    internal sealed record SavedChild(FolderEntry Row, EntryIdentity Identity, ImmutableArray<SavedDependency> Transfers);
    internal sealed record CompletedTransfer(EntryIdentity SourceParent, EntryIdentity DestinationParent, TransferSource Source,
        TransferReport Report);
    internal readonly record struct Capture(int Index, EntryIdentity Identity);
    internal readonly record struct FragmentEntry(EntryIdentity Parent, string Name, EntryIdentity Identity);

    internal sealed class Lease(OperationRecovery owner, Guid id, Saved saved, CancellationToken token,
        FileStream? claim = null, TaskCompletionSource<CompletedTransfer?>? completion = null) : IDisposable
    {
        private readonly bool _startedHere = claim is null;
        private FileStream? _claim = claim;
        private EntryEditOutcome? _failure;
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
            if (_claim is not { } file || saved.Kind is not (FileOperationKind.Copy or FileOperationKind.Move))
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
                    _claim.Flush(flushToDisk: true);
                    return null;
                }

                var stream = new FileStream(staging, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Delete);
                try
                {
                    using (var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true))
                    {
                        writer.Write(saved switch
                        {
                            Saved.Delete { HeldChildren.Count: > 0 } => HeldChildrenFormat,
                            Saved.Delete { Holds.Count: > 0 } => HeldDeleteFormat,
                            Saved.Transfer { Filter: not null } => FilteredTransferFormat,
                            Saved.Transfer { DestinationName: not null } => NamedTransferFormat,
                            Saved.Rename => RenameFormat,
                            Saved.Extract => ExtractFormat,
                            _ => Format
                        });
                        writer.Write((byte)saved.Kind);
                        WriteRoot(writer, saved.Source);
                        WriteText(writer, saved.SourceVolume.Value);
                        WriteSelection(writer, stop);
                        if (capture is { } first)
                            WriteCapture(writer, first);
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
            if (saved is Saved.Delete delete)
            {
                writer.Write(delete.Roots.Count);
                foreach (var root in delete.Roots)
                {
                    stop.ThrowIfCancellationRequested();
                    WriteEntry(writer, root.Row with { Identity = null });
                    WriteIdentity(writer, root.Identity ?? throw new InvalidDataException("A Delete root has no verified identity."));
                }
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
            }
            else if (saved is Saved.Transfer transfer)
            {
                WriteRoot(writer, transfer.Destination);
                WriteText(writer, transfer.DestinationVolume.Value);
                if (transfer.Filter is { } filter)
                {
                    WriteText(writer, transfer.DestinationName ?? string.Empty, allowEmpty: true);
                    WriteText(writer, filter.Text);
                }
                else if (transfer.DestinationName is { } name)
                    WriteText(writer, name);
                if (transfer.Entries.IsEmpty)
                    return;
                writer.Write((byte)transfer.Policy);
                writer.Write(transfer.Entries.Length);
                foreach (var entry in transfer.Entries)
                {
                    stop.ThrowIfCancellationRequested();
                    WriteEntry(writer, entry);
                }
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
            if (saved is Saved.Transfer transfer)
                completion?.TrySetResult(new(transfer.Source.Identity, transfer.Destination.Identity, transfer.DescribeSource(), report));
            if (!report.CanRetireRecovery || report.Mirror is { Failure: not null } or { Refusals.IsEmpty: false })
                return report;
            return Retire() is { } failure ? report with { RecoveryFailure = failure } : report;
        }

        internal DeleteReport Finish(DeleteReport report)
        {
            if (report.Stopped || report.Failure is not null ||
                report.Issues.Any(static issue => issue.Outcome is not DeleteOutcome.KeptForTransfer))
                return report;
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
            completion?.TrySetResult(null);
            try
            {
                _claim?.Dispose();
            }
            finally
            {
                if (_startedHere && completion is not null)
                    owner._transfers.TryRemove(new KeyValuePair<Guid, TaskCompletionSource<CompletedTransfer?>>(id, completion));
            }
        }
    }
}
