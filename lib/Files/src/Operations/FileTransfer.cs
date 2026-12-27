using System.Buffers;
using System.Numerics;
using System.Runtime.InteropServices;
using static Syno.Files.EntryEdits;

namespace Syno.Files;

internal readonly record struct TransferFileSource(EditParent Parent, PreparedRename Capture, TransferEntry Entry)
{
    internal string Path => System.IO.Path.Join(Parent.Path, Entry.Name);
    /// <summary>The path to copy from, which holds no link; null when Windows names none.</summary>
    internal string? ResolvedPath => Parent.Handle.FolderPath is { } folder ? System.IO.Path.Join(folder, Entry.Name) : null;

    internal EntryEditOutcome? Verify(EntryHandle handle)
    {
        var error = handle.ReadIdentity(out var identity);
        if (error != 0)
            return new EntryEditOutcome.Refused(Path, error);
        if (identity != Capture.Identity)
            return new EntryEditOutcome.SourceChanged(Path);
        error = handle.ReadTransferEntry(Entry.Name, out var current, out var tag);
        if (error != 0)
            return new EntryEditOutcome.Refused(Path, error);
        return current != Entry || !FileTransfer.IsFileOrLink(tag) ? new EntryEditOutcome.SourceChanged(Path) : null;
    }
}

internal readonly record struct TransferFileDestination(EditParent Parent, string Name)
{
    internal string Path => System.IO.Path.Join(Parent.Path, Name);
    internal DestinationNames.NumberedFile? Numbered { get; init; }
}

/// <summary>Authorizes removing only the destination file or link that the placement policy inspected.</summary>
internal readonly record struct FileReplacement(TransferEntry Observed, bool IgnoreCase, UInt128? ReportFolder = null)
{
    internal FileAttributes ProtectedAttributes => (Observed.Tag?.Attributes ?? 0) & FileOperations.ProtectedAttributes;
    internal FileAttributes ApprovedAttributes { get; init; }

    /// <summary>The existing file is what an earlier copy left, so a failure in the middle of the new copy loses nothing.</summary>
    internal bool IsLeftover { get; init; }

    internal bool CanApprove(EntryIdentity source) => Observed.Identity is { } identity && identity != source &&
        Observed.Tag is { } tag &&
        (Observed.Link is not null || FileTransfer.IsOrdinaryFile(tag) && Observed is { Size: not null, Modified: not null });

    internal bool CanReplace(EntryIdentity source) => CanApprove(source) && (ProtectedAttributes & ~ApprovedAttributes) == 0;

    internal EntryEditOutcome? Remove(TransferFileDestination destination, EntryIdentity source, EntryDelete delete,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (Open(destination, source, out var opened) is { } refusal)
            return refusal;
        using var entry = opened;
        return delete.RemoveCheckedFile(entry!, token) switch
        {
            DeleteOutcome.Accepted => null,
            DeleteOutcome.Failed refused => new EntryEditOutcome.Refused(destination.Path, refused.WindowsError),
            _ => new EntryEditOutcome.DestinationChanged(destination.Path)
        };
    }

    /// <returns>Null when the file is still the one that was inspected, and no program keeps it from being replaced.</returns>
    internal EntryEditOutcome? Check(TransferFileDestination destination, EntryIdentity source)
    {
        var refusal = Open(destination, source, out var entry);
        entry?.Dispose();
        return refusal;
    }

    private EntryEditOutcome? Open(TransferFileDestination destination, EntryIdentity source, out EntryHandle? entry)
    {
        entry = null;
        var path = destination.Path;
        if (!CanReplace(source))
            return new EntryEditOutcome.DestinationChanged(path);
        var opened = destination.Parent.Handle.OpenChild(destination.Name, EntryAccess.Delete,
            new(Share: FileShare.Read, IgnoreCase: IgnoreCase));
        if (opened is EntryOpen.Failed failure)
            return failure.WindowsError is 2 or 3 ? new EntryEditOutcome.DestinationChanged(path)
                : new EntryEditOutcome.Refused(path, failure.WindowsError);
        var existing = ((EntryOpen.Opened)opened).Entry;
        if (Verify(existing, destination) is { } refusal)
        {
            existing.Dispose();
            return refusal;
        }
        entry = existing;
        return null;
    }

    internal EntryEditOutcome? Verify(EntryHandle entry, TransferFileDestination destination)
    {
        var path = destination.Path;
        var error = entry.ReadIdentity(out var identity);
        if (error != 0)
            return new EntryEditOutcome.Refused(path, error);
        if (identity != Observed.Identity)
            return new EntryEditOutcome.DestinationChanged(path);
        error = entry.ReadTransferEntry(destination.Name, out var current, out var tag);
        if (error != 0)
            return new EntryEditOutcome.Refused(path, error);
        return (current with { Identity = identity, Tag = tag, Arrived = Observed.Arrived }) != Observed ? new EntryEditOutcome.DestinationChanged(path) : null;
    }
}

internal sealed class FileTransfer(TransferAction action, EntryDelete delete, CopyActivity activity, bool continues)
{
    private const int RecoveryBlockSize = 128 * 1024;
    private const int AccessDenied = unchecked((int)0x80070005);
    private const int InvalidName = unchecked((int)0x8007007B);
    private const int NameTooLong = unchecked((int)0x800700CE);
    private const int HandleDiskFull = unchecked((int)0x80070027);
    private const int DiskFull = unchecked((int)0x80070070);

    private const int ReadBackBlockSize = 1 << 20;
    // The memory page size, which a sector of most disks fits in. A disk with larger sectors gives its own size.
    private const int LeastAlignment = 4096;

    internal Action<TransferReport.ReplacedName, TransferReport.Replacement>? RecordReplacement { private get; init; }

    /// <summary>Reads each new copy back from the disk and compares it with the source before the copy counts as done.</summary>
    internal bool Verifies { private get; init; }

    /// <summary>How Windows copies the file. Whether it is flushed is decided here.</summary>
    internal CopyPlan Plan { private get; init; }

    /// <summary>For the checks: runs with the copy's path after the copy is written and before it is read back.</summary>
    internal static Action<string>? ReadBackStarting { private get; set; }

    /// <summary>For the checks: runs with the destination's path before a Sync reads both files to compare their bytes.</summary>
    internal static Action<string>? ContentCompareStarting { private get; set; }

    internal static TransferItem CheckCurrent(TransferFileSource source, TransferFileDestination target, bool ignoreCase,
        FileMatch match, CopyActivity activity)
    {
        var token = activity.Token;
        const EntryAccess access = EntryAccess.ReadData | EntryAccess.Synchronize;
        var from = source.Path;
        var to = target.Path;
        var input = source.Parent.Handle.OpenChild(source.Entry.Name, access, new(Share: FileShare.Read));
        if (input is EntryOpen.Failed unreadable)
            return new TransferItem.Edit(from, new EntryEditOutcome.Refused(from, unreadable.WindowsError));
        using var original = ((EntryOpen.Opened)input).Entry;
        if (source.Verify(original) is { } changed)
            return new TransferItem.Edit(from, changed);

        token.ThrowIfCancellationRequested();
        var output = target.Parent.Handle.OpenChild(target.Name, access, new(Share: FileShare.Read, IgnoreCase: ignoreCase));
        if (output is EntryOpen.Failed unavailable)
            return new TransferItem.Edit(from, new EntryEditOutcome.Refused(to, unavailable.WindowsError));
        using var copy = ((EntryOpen.Opened)output).Entry;
        var error = copy.ReadTransferEntry(target.Name, out var existing, out var tag);
        if (error != 0)
            return new TransferItem.Edit(from, new EntryEditOutcome.Refused(to, error));
        if (!IsOrdinaryFile(tag) || source.Entry.Size is not long size ||
            existing.Size != size || !match.IsSameTime(source.Entry.Modified, existing.Modified))
            return new TransferItem.Edit(from, new EntryEditOutcome.DestinationChanged(to));

        token.ThrowIfCancellationRequested();
        // Equal data proves the copy only where neither file holds more than its data.
        if (original.HasPlainFileData() is false || copy.HasPlainFileData() is false)
            return new TransferItem.Conflict(from, to, TransferConflict.UnverifiedContent);

        try
        {
            return ReadMatchingPrefix(original, copy, size, size, activity) == size ? new TransferItem.Kept(from, AlreadyCurrent: true)
                : new TransferItem.Conflict(from, to, TransferConflict.ContentMismatch);
        }
        catch (IOException failure)
        {
            return new TransferItem.Edit(from, new EntryEditOutcome.CopyFailed(to, failure.HResult));
        }
    }

    /// <summary>Whether the destination file holds the source's bytes, for a Sync that compares by content. A file that
    /// cannot be read, or a source that changed since it was captured, counts as different, so Sync replaces it.</summary>
    internal static bool HasSameContent(TransferFileSource source, TransferFileDestination target, bool ignoreCase,
        CopyActivity activity)
    {
        const EntryAccess access = EntryAccess.ReadData | EntryAccess.Synchronize;
        ContentCompareStarting?.Invoke(target.Path);
        if (source.Entry.Size is not long size ||
            source.Parent.Handle.OpenChild(source.Entry.Name, access, new(Share: FileShare.Read)) is not EntryOpen.Opened input)
            return false;
        using var original = input.Entry;
        if (source.Verify(original) is not null ||
            target.Parent.Handle.OpenChild(target.Name, access, new(Share: FileShare.Read, IgnoreCase: ignoreCase))
                is not EntryOpen.Opened output)
            return false;
        using var copy = output.Entry;
        try
        {
            return copy.ReadTransferEntry(target.Name, out var existing, out _) == 0 && existing.Size == size &&
                ReadMatchingPrefix(original, copy, size, size, activity) == size;
        }
        catch (IOException)
        {
            return false;
        }
    }

    /// <param name="size">How much to compare; <paramref name="total"/> is the size of the source.</param>
    private static long ReadMatchingPrefix(EntryHandle source, EntryHandle destination, long size, long total, CopyActivity activity)
    {
        var token = activity.Token;
        if (size == 0)
            return 0;
        var rented = ArrayPool<byte>.Shared.Rent(2 * RecoveryBlockSize);
        try
        {
            for (long offset = 0; offset < size;)
            {
                activity.Rest?.Invoke();
                token.ThrowIfCancellationRequested();
                var count = (int)Math.Min(RecoveryBlockSize, size - offset);
                var expected = rented.AsSpan(0, count);
                var actual = rented.AsSpan(RecoveryBlockSize, count);
                if (!ReadBlock(source, expected, offset, token, activity.Progressed) ||
                    !ReadBlock(destination, actual, offset, token, activity.Progressed) ||
                    !expected.SequenceEqual(actual))
                    return offset;
                offset += count;
                activity.Transferred?.Invoke(new(0, (ulong)total, (ulong)offset));
            }
            return size;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    private static bool ReadBlock(EntryHandle file, Span<byte> block, long offset, CancellationToken token, Action? progressed)
    {
        while (!block.IsEmpty)
        {
            token.ThrowIfCancellationRequested();
            var read = file.ReadAt(block, offset);
            if (read == 0)
                return false;
            progressed?.Invoke();
            block = block[read..];
            offset += read;
        }
        return true;
    }

    internal TransferItem Apply(TransferFileSource source, TransferFileDestination destination, FileReplacement? replacement = null)
    {
        var from = source.Path;
        var to = destination.Path;
        if ((action == TransferAction.Move && source.Entry is not { Size: not null, Modified: not null }) ||
            source.ResolvedPath is not { } path)
            return new TransferItem.Edit(from, new EntryEditOutcome.UnresolvedPath(from));

        FileCopyOutcome copy;
        if (replacement is { } existing)
        {
            // The copy checks this too, but only after the existing file is gone.
            if (source.Entry.Size is > 0 and var size && !destination.Parent.Handle.CanHoldFile((ulong)size))
                return new TransferItem.Edit(from, new EntryEditOutcome.CopyFailed(to, FileCopy.FileTooLarge));
            var isBeside = source.Entry.Size >= UnfinishedFile.BesideFrom && !existing.IsLeftover;
            // Without the mark, a large file that begins like the source can be the person's own older version.
            if (continues && !isBeside && !path.StartsWith(WindowsPath.ExtendedUnc, StringComparison.OrdinalIgnoreCase) &&
                TryResume(source, destination, existing) is { } resumed)
                return resumed;
            if (isBeside && UnfinishedFile.PartName(destination.Name) is { } partName &&
                ReplaceBeside(source, destination, existing, destination with { Name = partName }, path) is { } replaced)
                return replaced;
            var read = source.Parent.Handle.OpenChild(source.Entry.Name, EntryAccess.ReadData, new(Share: FileShare.Read));
            if (read is EntryOpen.Failed failed)
                return new TransferItem.Edit(from, new EntryEditOutcome.Refused(from, failed.WindowsError));
            using var pinned = ((EntryOpen.Opened)read).Entry;
            if ((source.Verify(pinned) ?? existing.Remove(destination, source.Capture.Identity, delete, activity.Token)) is { } refusal)
                return new TransferItem.Edit(from, refusal);
            try
            {
                copy = Copy(source, destination, path);
            }
            catch (OperationCanceledException) when (activity.Token.IsCancellationRequested)
            {
                return new TransferItem.Edit(from, new EntryEditOutcome.ReplacementIncomplete(to, new EntryEditOutcome.Interrupted(to)));
            }
        }
        else
            copy = Copy(source, destination, path);
        if (copy is FileCopyOutcome.Interrupted interrupted)
            return new TransferItem.InterruptedOutput(from, interrupted.Output,
                interrupted.Failure is { } reason ? Outcome(reason) : null);
        if (copy is FileCopyOutcome.Verified verified)
        {
            destination.Numbered?.Record(verified.Identity);
            if (replacement is { ReportFolder: { } folderId, Observed.Identity: { } before } && before != verified.Identity)
                RecordReplacement?.Invoke(new(folderId, destination.Name), new(before, verified.Identity));
            // A copy that differs stays for the person to check, and a Move keeps its source.
            if (Verifies && ReadBack(source, destination, verified.Identity) is { } unverified)
                return Unverified(source, destination, verified.Identity, unverified);
            if (action == TransferAction.Move)
                return Commit(source, destination, verified.Identity, delete);
            return new TransferItem.Edit(from, new EntryEditOutcome.Applied(to));
        }

        return new TransferItem.Edit(from, Outcome(copy));

        EntryEditOutcome Outcome(FileCopyOutcome failed)
        {
            var failure = Describe(failed, from, to);
            return replacement.HasValue ? new EntryEditOutcome.ReplacementIncomplete(to, failure) : failure;
        }
    }

    private static EntryEditOutcome Describe(FileCopyOutcome failed, string from, string to) => failed switch
    {
        FileCopyOutcome.SourceChanged => new EntryEditOutcome.SourceChanged(from),
        FileCopyOutcome.NameInUse => new EntryEditOutcome.NameInUse(to),
        FileCopyOutcome.Failed error => new EntryEditOutcome.CopyFailed(to, error.HResult),
        _ => new EntryEditOutcome.UnresolvedPath(to)
    };

    /// <summary>Replaces a large file by a copy that is written beside it and takes its name once it is whole, so a copy
    /// that ends early leaves the old file as it was.</summary>
    /// <returns>Null when the old file must go first: the disk has no room for both, or the drive refuses the longer name.</returns>
    private TransferItem? ReplaceBeside(TransferFileSource source, TransferFileDestination destination, FileReplacement existing,
        TransferFileDestination part, string path)
    {
        var from = source.Path;
        var size = (ulong)source.Entry.Size.GetValueOrDefault();
        // A file that another program keeps would refuse the whole copy only after it is written.
        if (existing.Check(destination, source.Capture.Identity) is { } kept)
            return new TransferItem.Edit(from, kept);

        EntryEditOutcome? failure;
        if (continues && ResumePart(source, part, path, out var output) is { } resumed)
        {
            failure = resumed switch
            {
                TransferItem.Edit { Outcome: EntryEditOutcome.Applied } => null,
                TransferItem.Edit edit => edit.Outcome,
                TransferItem.InterruptedOutput { Failure: EntryEditOutcome.ReplacementIncomplete incomplete } => incomplete.Failure,
                _ => new EntryEditOutcome.UnresolvedPath(part.Path)
            };
            return failure is null ? Finish(output) : Discard(failure, output);
        }

        if (ReadFree() < size)
        {
            // What an earlier run left can be what fills the disk.
            RemovePart(part, output: null, activity.Token);
            if (ReadFree() is { } room && room < size && FitsInstead(room))
                return null;
        }

        FileCopyOutcome copy;
        var read = source.Parent.Handle.OpenChild(source.Entry.Name, EntryAccess.ReadData, new(Share: FileShare.Read));
        if (read is EntryOpen.Failed failed)
            return new TransferItem.Edit(from, new EntryEditOutcome.Refused(from, failed.WindowsError));
        // While the source is held, no program can write to it, so the old file never gives way to half a new one.
        using (var pinned = ((EntryOpen.Opened)read).Entry)
        {
            if (source.Verify(pinned) is { } changed)
                return new TransferItem.Edit(from, changed);
            // The old file goes with the rename, so the new data must be on the disk by then.
            copy = Copy(source, part, path, flush: true);
            // Windows denies access to a hidden or read-only file at the name instead of saying that the name is in use.
            if (copy is FileCopyOutcome.NameInUse or FileCopyOutcome.Failed { HResult: AccessDenied })
            {
                switch (RemovePart(part, output: null, activity.Token))
                {
                    case null:
                        copy = Copy(source, part, path, flush: true);
                        break;
                    case EntryEditOutcome.Refused { WindowsError: not (2 or 3) } refused:
                        return new TransferItem.Edit(from, refused);
                }
            }
        }
        if (copy is FileCopyOutcome.Verified verified)
            return Finish(verified.Identity);
        var interrupted = copy as FileCopyOutcome.Interrupted;
        if (interrupted is { Failure: null })
            return Discard(new EntryEditOutcome.Interrupted(destination.Path), interrupted.Output);
        var reason = interrupted?.Failure ?? copy;
        // Without an output of its own, Windows already deleted what the copy wrote.
        var result = Discard(Describe(reason, from, destination.Path), interrupted?.Output);
        return reason is FileCopyOutcome.Failed { HResult: InvalidName or NameTooLong } ||
            reason is FileCopyOutcome.Failed { HResult: DiskFull or HandleDiskFull } && ReadFree() is { } free && FitsInstead(free) ? null : result;

        ulong? ReadFree() => OperationVolume.ReadFreeBytes(destination.Parent.Path);

        // The space of the old file comes back only when no other name and no other program keeps it.
        bool FitsInstead(ulong free)
        {
            var opened = destination.Parent.Handle.OpenChild(destination.Name, EntryAccess.ReadData,
                new(Share: FileShare.None, IgnoreCase: existing.IgnoreCase));
            if (opened is not EntryOpen.Opened old)
                return false;
            using var entry = old.Entry;
            return free + entry.ReadFreedBytes() >= size;
        }

        TransferItem Finish(EntryIdentity identity)
        {
            // A copy that differs stays for the person to check, beside the old file.
            if (Verifies && ReadBack(source, part, identity) is { } unverified)
                return unverified is EntryEditOutcome.CopyDiffers ? new TransferItem.Edit(from, unverified) : Discard(unverified, identity);
            try
            {
                if (TakeName(source, destination, existing, part, ref identity) is { } refusal)
                    return refusal is EntryEditOutcome.ReplacementIncomplete ? new TransferItem.Edit(from, refusal) : Discard(refusal, identity);
            }
            catch (OperationCanceledException)
            {
                return Discard(new EntryEditOutcome.Interrupted(destination.Path), identity);
            }
            if (existing is { ReportFolder: { } folderId, Observed.Identity: { } before })
                RecordReplacement?.Invoke(new(folderId, destination.Name), new(before, identity));
            return action == TransferAction.Move ? Commit(source, destination, identity, delete)
                : new TransferItem.Edit(from, new EntryEditOutcome.Applied(destination.Path));
        }

        // At Exit the part stays, because Continue goes on with it.
        TransferItem Discard(EntryEditOutcome reason, EntryIdentity? output)
        {
            if (output is not null && !activity.Closing.IsCancellationRequested)
                RemovePart(part, output, CancellationToken.None);
            return new TransferItem.Edit(from, reason);
        }
    }

    /// <summary>Gives the whole copy the name of the file that it replaces.</summary>
    /// <param name="output">The copy's identity, which a drive without file IDs changes with the name.</param>
    /// <returns>Null when the copy has the name; ReplacementIncomplete when the old file is gone and the copy must stay.</returns>
    private EntryEditOutcome? TakeName(TransferFileSource source, TransferFileDestination destination, FileReplacement existing,
        TransferFileDestination part, ref EntryIdentity output)
    {
        var retry = new EntryDelete.Retry(activity.Token);
        while (true)
        {
            var refusal = TryTakeName(source, destination, existing, part, ref output);
            if (refusal is not EntryEditOutcome.Refused refused || !retry.Wait(refused.WindowsError))
                return refusal;
        }
    }

    private EntryEditOutcome? TryTakeName(TransferFileSource source, TransferFileDestination destination, FileReplacement existing,
        TransferFileDestination part, ref EntryIdentity output)
    {
        var parent = destination.Parent.Handle;
        // The old file is gone with the new name, and a Move deletes the source next, so the name must be on the disk by then.
        var opened = parent.OpenChild(part.Name, EntryAccess.Delete, new(WriteThrough: true));
        if (opened is EntryOpen.Failed failure)
            return new EntryEditOutcome.Refused(part.Path, failure.WindowsError);
        using var whole = ((EntryOpen.Opened)opened).Entry;
        var error = whole.ReadIdentity(out var identity);
        if (error != 0)
            return new EntryEditOutcome.Refused(part.Path, error);
        if (identity != output)
            return new EntryEditOutcome.DestinationChanged(part.Path);

        activity.Token.ThrowIfCancellationRequested();
        if (existing.Check(destination, source.Capture.Identity) is { } refusal)
            return refusal;
        // The person agreed to replace a read-only file, or the transfer would not be here.
        var isReadOnly = (existing.ProtectedAttributes & FileAttributes.ReadOnly) != 0;
        error = whole.Rename(parent, destination.Name, replace: true, replaceOpenFile: true, replaceReadOnly: isReadOnly);
        const int accessDenied = 5;
        if (error == accessDenied && isReadOnly)
        {
            // A drive such as FAT has no rename that replaces a read-only file, so the old file goes first.
            if (existing.Remove(destination, source.Capture.Identity, delete, activity.Token) is { } kept)
                return kept;
            error = whole.Rename(parent, destination.Name);
            if (error != 0)
                return new EntryEditOutcome.ReplacementIncomplete(destination.Path, new EntryEditOutcome.Refused(part.Path, error));
        }
        if (error != 0)
            return new EntryEditOutcome.Refused(destination.Path, error);
        if (whole.ReadIdentity(out identity) == 0)
            output = identity;
        return null;
    }

    /// <param name="output">The part of this copy; null for one that an earlier run left.</param>
    /// <returns>Null when the part is gone; otherwise why it stays.</returns>
    private EntryEditOutcome? RemovePart(TransferFileDestination part, EntryIdentity? output, CancellationToken token)
    {
        if (output is null)
        {
            // A part that something still reads or writes belongs to a copy that runs now, here or in another pSyCo.
            var free = part.Parent.Handle.OpenChild(part.Name, EntryAccess.ReadData, new(Share: FileShare.None));
            if (free is EntryOpen.Failed held)
                return new EntryEditOutcome.Refused(part.Path, held.WindowsError);
            ((EntryOpen.Opened)free).Entry.Dispose();
        }
        var opened = part.Parent.Handle.OpenChild(part.Name, EntryAccess.Inspect);
        if (opened is EntryOpen.Failed failure)
            return new EntryEditOutcome.Refused(part.Path, failure.WindowsError);
        using var entry = ((EntryOpen.Opened)opened).Entry;
        var error = entry.ReadTag(out var tag);
        if (error != 0)
            return new EntryEditOutcome.Refused(part.Path, error);
        if (output is { } own && (entry.ReadIdentity(out var identity) != 0 || identity != own))
            return new EntryEditOutcome.DestinationChanged(part.Path);
        if (!IsOrdinaryFile(tag))
            return new EntryEditOutcome.NameInUse(part.Path);
        return delete.RemoveOpened(entry, tag.Attributes, token) switch
        {
            DeleteOutcome.Accepted => null,
            DeleteOutcome.Failed refused => new EntryEditOutcome.Refused(part.Path, refused.WindowsError),
            _ => new EntryEditOutcome.DestinationChanged(part.Path)
        };
    }

    /// <summary>Finishes the part that an interrupted run left.</summary>
    /// <returns>Applied when the part is whole; an interrupted output when the operation stops; null when there is no part, or
    /// its bytes cannot be used.</returns>
    private TransferItem? ResumePart(TransferFileSource source, TransferFileDestination part, string path, out EntryIdentity output)
    {
        output = default;
        if (path.StartsWith(WindowsPath.ExtendedUnc, StringComparison.OrdinalIgnoreCase) ||
            Observe(part, ignoreCase: false, out var observed) is not null)
            return null;
        output = observed.Observed.Identity!.Value;
        try
        {
            return TryResume(source, part, observed, ownsOutput: true, isPart: true);
        }
        catch (OperationCanceledException) when (activity.Token.IsCancellationRequested)
        {
            return new TransferItem.InterruptedOutput(source.Path, output,
                new EntryEditOutcome.ReplacementIncomplete(part.Path, new EntryEditOutcome.Interrupted(part.Path)));
        }
    }

    /// <summary>Reads an output that an earlier run left.</summary>
    /// <returns>Null when it was read; otherwise why not.</returns>
    private static EntryEditOutcome? Observe(TransferFileDestination target, bool ignoreCase, out FileReplacement observed)
    {
        observed = default;
        var opened = target.Parent.Handle.OpenChild(target.Name, EntryAccess.Inspect, new(IgnoreCase: ignoreCase));
        if (opened is EntryOpen.Failed failure)
            return new EntryEditOutcome.Refused(target.Path, failure.WindowsError);
        using var existing = ((EntryOpen.Opened)opened).Entry;
        var error = existing.ReadIdentity(out var identity);
        if (error != 0)
            return new EntryEditOutcome.Refused(target.Path, error);
        error = existing.ReadTransferEntry(target.Name, out var entry, out var tag);
        if (error != 0)
            return new EntryEditOutcome.Refused(target.Path, error);
        observed = new(entry with { Identity = identity, Tag = tag }, ignoreCase) { IsLeftover = true };
        return null;
    }

    /// <summary>Makes a link that leads where the source link leads, without following either link, and for a Move
    /// removes the source link.</summary>
    internal TransferItem ApplyLink(TransferFileSource source, TransferFileDestination destination, FileReplacement? replacement = null)
    {
        var from = source.Path;
        var to = destination.Path;
        EntryIdentity created;
        var outcome = replacement is { } existing
            ? LinkCopy.Replace(source, destination, existing, delete, activity.Token, out created)
            : LinkCopy.Create(source, destination, delete, out created);
        if (outcome is not EntryEditOutcome.Applied)
            return new TransferItem.Edit(from, outcome);

        destination.Numbered?.Record(created);
        if (replacement is { ReportFolder: { } folderId, Observed.Identity: { } before })
            RecordReplacement?.Invoke(new(folderId, destination.Name), new(before, created));
        return action == TransferAction.Move ? KeepOutput(RemoveCopied(source, to, delete), created, source.Entry)
            : new TransferItem.Edit(from, outcome);
    }

    /// <param name="decidesElsewhere">A Sync plan decides an output that cannot be resumed, so this returns null for it
    /// instead of a conflict.</param>
    /// <returns>Null when the output is gone, or cannot be resumed and <paramref name="decidesElsewhere"/>.</returns>
    internal TransferItem? ResumeFragment(TransferFileSource source, TransferFileDestination target, EntryIdentity identity,
        bool ignoreCase, bool decidesElsewhere)
    {
        activity.Token.ThrowIfCancellationRequested();
        if (Observe(target, ignoreCase, out var observed) is { } unread)
            return unread is EntryEditOutcome.Refused { WindowsError: 2 or 3 } ? null : new TransferItem.Edit(source.Path, unread);
        if (observed.Observed.Identity != identity)
            return new TransferItem.Edit(source.Path, new EntryEditOutcome.DestinationChanged(target.Path));

        if (source.Capture.Captured.ReadResolvedPath() is { } path &&
            !path.StartsWith(WindowsPath.ExtendedUnc, StringComparison.OrdinalIgnoreCase) &&
            TryResume(source, target, observed, ownsOutput: true) is { } resumed)
            return resumed;
        // A file with the mark is cut for certain, so the rule for unfinished files replaces it.
        return decidesElsewhere || UnfinishedFile.IsUnfinished(source.Entry, observed.Observed) ? null : new TransferItem.Conflict(source.Path, target.Path, TransferConflict.UnverifiedContent);
    }

    /// <param name="isPart">The output still has to take the name of the file that it replaces, so it is only made whole.</param>
    private TransferItem? TryResume(TransferFileSource source, TransferFileDestination target, FileReplacement replacement,
        bool ownsOutput = false, bool isPart = false)
    {
        if (replacement.ProtectedAttributes != 0 || !replacement.CanReplace(source.Capture.Identity) || source.Entry.Size is not long size ||
            replacement.Observed.Size is not long existingSize || (!ownsOutput && (size == 0 || existingSize == 0)) ||
            target.Parent.Handle.ReadVolumeGuid() is null)
            return null;
        var moving = action == TransferAction.Move;
        var token = activity.Token;
        token.ThrowIfCancellationRequested();
        var readAccess = EntryAccess.ReadData | EntryAccess.Synchronize;
        var input = source.Parent.Handle.OpenChild(source.Entry.Name, moving ? readAccess | EntryAccess.Delete : readAccess,
            new(Share: FileShare.Read));
        if (input is not EntryOpen.Opened readable)
            return null;
        using var original = readable.Entry;
        if (source.Verify(original) is { } changed)
            return new TransferItem.Edit(source.Path, changed);
        if (!CanResume(original))
            return null;

        token.ThrowIfCancellationRequested();
        var opened = target.Parent.Handle.OpenChild(target.Name, readAccess | EntryAccess.GenericWrite,
            new(Share: FileShare.None, IgnoreCase: replacement.IgnoreCase));
        if (opened is not EntryOpen.Opened writable)
            return null;
        TransferItem? written;
        using (var output = writable.Entry)
        {
            written = WriteResumed(source, target, replacement, original, output, size, existingSize, ownsOutput, isPart);
            if (isPart || written is not TransferItem.Edit { Outcome: EntryEditOutcome.Applied })
                return written;
            // Without a read-back, a Move removes its source while the output is still held against writers.
            if (!Verifies)
                return moving ? Remove() : written;
        }

        // The output's handle shares nothing, so the read-back starts once it is closed.
        if (ReadBack(source, target, replacement.Observed.Identity!.Value) is { } unverified)
            return Unverified(source, target, replacement.Observed.Identity!.Value, unverified);
        return moving ? Remove() : written;

        TransferItem Remove() => KeepOutput(RemoveSource(source.Path, target.Path, original, delete),
            replacement.Observed.Identity!.Value, source.Entry);
    }

    /// <summary>Writes the source's bytes after the output's matching prefix and gives the output the source's date.</summary>
    /// <returns>Applied when the output is complete and, for a Move, a part or a verified copy, flushed; null when it cannot be
    /// resumed; otherwise the outcome to report.</returns>
    private TransferItem? WriteResumed(TransferFileSource source, TransferFileDestination target, FileReplacement replacement,
        EntryHandle original, EntryHandle output, long size, long existingSize, bool ownsOutput, bool isPart)
    {
        var moving = action == TransferAction.Move;
        var token = activity.Token;
        if (replacement.Verify(output, target) is { } replaced)
            return new TransferItem.Edit(source.Path, replaced);
        if (!CanResume(output) || !output.HasSingleLink())
            return null;

        long offset;
        try
        {
            offset = ReadMatchingPrefix(original, output, Math.Min(size, existingSize), size, activity);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return null;
        }
        if ((offset == 0 && !ownsOutput) || !output.HasSingleLink())
            return null;
        activity.Transferred?.Invoke(new(0, (ulong)size, (ulong)offset));
        if (moving && !replacement.IsLeftover && offset == size && existingSize == size)
            return new TransferItem.Kept(source.Path, AlreadyCurrent: true);

        token.ThrowIfCancellationRequested();
        try
        {
            if (!WriteTail(original, output, offset, size))
                return Incomplete(new EntryEditOutcome.SourceChanged(source.Path));
            token.ThrowIfCancellationRequested();
            if (existingSize > size)
                output.SetLength(size);
            var error = output.CopyBasicInfoFrom(original);
            if (error != 0)
                return Incomplete(new EntryEditOutcome.Refused(target.Path, error));
            // A copy that is read back is flushed first, so the read-back finds the written bytes on the disk.
            if (moving || Verifies || isPart)
            {
                token.ThrowIfCancellationRequested();
                error = output.FlushToDisk();
                if (error != 0)
                    return Incomplete(new EntryEditOutcome.Refused(target.Path, error));
            }
            if (moving)
            {
                if (original.HasPlainFileData() is not true)
                    return Incomplete(new EntryEditOutcome.SourceChanged(source.Path));
                if (output.HasPlainFileData() is not true)
                    return Incomplete(new EntryEditOutcome.DestinationChanged(target.Path));
            }
            return new TransferItem.Edit(source.Path, new EntryEditOutcome.Applied(target.Path));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return Incomplete(new EntryEditOutcome.Interrupted(target.Path));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return Incomplete(new EntryEditOutcome.CopyFailed(target.Path, error.HResult));
        }

        // The output may hold part of the source's bytes at the full size, so the recovery record names it.
        TransferItem Incomplete(EntryEditOutcome failure) =>
            new TransferItem.InterruptedOutput(source.Path, replacement.Observed.Identity!.Value,
                new EntryEditOutcome.ReplacementIncomplete(target.Path, failure));
    }

    /// <summary>Whether bytes may be written into the file to finish it. That needs the filesystem's own answer that
    /// the file holds only its data. Where the filesystem has none, the file is copied again.</summary>
    private static bool CanResume(EntryHandle file)
    {
        const FileAttributes ordinary = FileAttributes.Normal | FileAttributes.Archive | FileAttributes.ReadOnly |
            FileAttributes.Hidden | FileAttributes.System | FileAttributes.NotContentIndexed;
        return file.ReadAttributes(out var attributes) == 0 && (attributes & ~ordinary) == 0 && file.HasPlainFileData() is true;
    }

    private bool WriteTail(EntryHandle original, EntryHandle output, long offset, long size)
    {
        if (offset == size)
            return true;
        // A write through this handle no longer changes a date that was set through it.
        if (original.ReadLastWriteTime() is not null)
            output.WriteLastWriteTime(UnfinishedFile.Mark);
        var start = offset;
        var rented = ArrayPool<byte>.Shared.Rent(RecoveryBlockSize);
        try
        {
            while (offset < size)
            {
                activity.Rest?.Invoke();
                var bytes = rented.AsSpan(0, (int)Math.Min(RecoveryBlockSize, size - offset));
                if (!ReadBlock(original, bytes, offset, activity.Token, activity.Progressed))
                    return false;
                activity.Token.ThrowIfCancellationRequested();
                output.WriteAt(bytes, offset);
                offset += bytes.Length;
                activity.Transferred?.Invoke(new((ulong)(offset - start), (ulong)size, (ulong)start));
            }
            return true;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    // A copy that is read back is flushed first, so the read-back finds the written bytes on the disk.
    private FileCopyOutcome Copy(TransferFileSource source, TransferFileDestination destination, string path, bool flush = false)
    {
        var plan = Plan with { FlushWrites = flush || action == TransferAction.Move || Verifies };
        var (from, to) = (source.Parent.Handle, destination.Parent.Handle);
        var folder = to.FolderPath;
        var copy = Create(path);
        if (!FileCopy.MissedPath(copy))
            return copy;
        // Someone can have renamed a folder since its path was read.
        from.ReadFolderPath();
        to.ReadFolderPath();
        return source.ResolvedPath is { } now && (now != path || to.FolderPath != folder) ? Create(now) : copy;

        FileCopyOutcome Create(string path) =>
            FileCopy.CreateVerified(new(path, source.Capture.Identity), new(destination.Name, to), plan, activity);
    }

    private TransferItem Unverified(TransferFileSource source, TransferFileDestination destination, EntryIdentity output,
        EntryEditOutcome reason)
    {
        TransferItem item = action == TransferAction.Move ? new TransferItem.Copied(source.Path, destination.Path, reason)
            : new TransferItem.Edit(source.Path, reason);
        return item with { Leftover = output };
    }

    /// <summary>Reads the copy back past the Windows file cache and compares it with the source, block by block.</summary>
    /// <remarks>CopyFile2 does not show the bytes it copies, so the source is read a second time; a file that fits in
    /// memory usually comes from the cache then. A read through the cache would show what was written to memory, not
    /// what the disk holds, so the copy is opened unbuffered.</remarks>
    /// <returns>Null when the copy holds the source's bytes; otherwise why it cannot count as done.</returns>
    private unsafe EntryEditOutcome? ReadBack(TransferFileSource source, TransferFileDestination destination, EntryIdentity output)
    {
        const EntryAccess access = EntryAccess.ReadData | EntryAccess.Synchronize;
        var from = source.Path;
        var to = destination.Path;
        var token = activity.Token;
        try
        {
            ReadBackStarting?.Invoke(to);
            activity.Verified?.Invoke(0);
            var input = source.Parent.Handle.OpenChild(source.Entry.Name, access);
            if (input is EntryOpen.Failed unreadable)
                return new EntryEditOutcome.Refused(from, unreadable.WindowsError);
            using var original = ((EntryOpen.Opened)input).Entry;
            var copied = destination.Parent.Handle.OpenChild(destination.Name, access, new(Unbuffered: true));
            if (copied is EntryOpen.Failed unavailable)
                return new EntryEditOutcome.Refused(to, unavailable.WindowsError);
            using var copy = ((EntryOpen.Opened)copied).Entry;

            var error = original.ReadIdentity(out var identity);
            if (error != 0)
                return new EntryEditOutcome.Refused(from, error);
            if (identity != source.Capture.Identity)
                return new EntryEditOutcome.SourceChanged(from);
            error = copy.ReadIdentity(out identity);
            if (error != 0)
                return new EntryEditOutcome.Refused(to, error);
            if (identity != output)
                return new EntryEditOutcome.DestinationChanged(to);
            error = original.ReadTransferEntry(source.Entry.Name, out var expected, out _);
            if (error != 0)
                return new EntryEditOutcome.Refused(from, error);
            error = copy.ReadTransferEntry(destination.Name, out var actual, out _);
            if (error != 0)
                return new EntryEditOutcome.Refused(to, error);
            if (expected.Size is not long size || actual.Size != size)
                return new EntryEditOutcome.CopyDiffers(to);

            var alignment = copy.ReadSectorSize(out var sector) == 0 && sector > LeastAlignment && sector <= ReadBackBlockSize &&
                BitOperations.IsPow2(sector) ? (int)sector : LeastAlignment;
            var memory = (byte*)NativeMemory.AlignedAlloc(2 * ReadBackBlockSize, (nuint)alignment);
            try
            {
                for (long offset = 0; offset < size;)
                {
                    activity.Rest?.Invoke();
                    token.ThrowIfCancellationRequested();
                    var count = (int)Math.Min(ReadBackBlockSize, size - offset);
                    var wanted = new Span<byte>(memory, count);
                    var found = new Span<byte>(memory + ReadBackBlockSize, ReadBackBlockSize);
                    if (!ReadBlock(original, wanted, offset, token, activity.Progressed) ||
                        ReadAligned(copy, found[..AlignUp(count, alignment)], offset, alignment) < count ||
                        !wanted.SequenceEqual(found[..count]))
                        return new EntryEditOutcome.CopyDiffers(to);
                    offset += count;
                    activity.Progressed?.Invoke();
                    activity.Verified?.Invoke((ulong)offset);
                }
            }
            finally
            {
                NativeMemory.AlignedFree(memory);
            }
            return null;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return new EntryEditOutcome.Interrupted(to);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return new EntryEditOutcome.CopyFailed(to, error.HResult);
        }

        static int AlignUp(int count, int alignment) => (count + alignment - 1) & ~(alignment - 1);
    }

    /// <summary>Reads into an aligned block at an aligned offset; an unbuffered read refuses anything else.</summary>
    /// <returns>The bytes read; fewer than the block only at the end of the file.</returns>
    private static int ReadAligned(EntryHandle file, Span<byte> block, long offset, int alignment)
    {
        var total = 0;
        while (total < block.Length)
        {
            var read = file.ReadAt(block[total..], offset + total);
            total += read;
            if (read == 0 || total % alignment != 0)
                break;
        }
        return total;
    }

    // Stop may interrupt the copy. After its successful flush, the final check and removal finish together.
    internal static TransferItem Commit(TransferFileSource source, TransferFileDestination destination, EntryIdentity output,
        EntryDelete delete)
    {
        var from = source.Path;
        var to = destination.Path;
        var target = destination.Parent.Handle.OpenChild(destination.Name, EntryAccess.ReadData, new(Share: FileShare.Read));
        if (target is EntryOpen.Failed unavailable)
            return new TransferItem.Copied(from, to, new EntryEditOutcome.Refused(to, unavailable.WindowsError))
            {
                Output = new(output, source.Entry)
            };
        using var targetHandle = ((EntryOpen.Opened)target).Entry;
        var error = targetHandle.ReadIdentity(out var targetId);
        if (error != 0)
            return new TransferItem.Edit(from, new EntryEditOutcome.Refused(to, error));
        if (targetId != output)
            return new TransferItem.Edit(from, new EntryEditOutcome.UnresolvedPath(to));
        error = targetHandle.ReadTransferEntry(destination.Name, out var targetEntry, out var targetTag);
        if (error != 0)
            return new TransferItem.Edit(from, new EntryEditOutcome.Refused(to, error));
        var isWhole = source.Entry.Link is null ? targetEntry.Size == source.Entry.Size && IsOrdinaryFile(targetTag)
            : DestinationNames.MetadataMatches(source.Entry, targetEntry);
        if (!isWhole)
            return new TransferItem.Edit(from, new EntryEditOutcome.UnresolvedPath(to));

        return KeepOutput(RemoveCopied(source, to, delete), output, source.Entry);
    }

    /// <summary>Notes the copy that a source which stays already has, so a later run removes the source and copies nothing.</summary>
    private static TransferItem KeepOutput(TransferItem item, EntryIdentity output, TransferEntry source) =>
        item is TransferItem.Copied copied ? copied with { Output = new(output, source) } : item;

    /// <summary>Removes a Move's source once its copy is confirmed; a source that changed or cannot be opened stays.</summary>
    private static TransferItem RemoveCopied(TransferFileSource source, string to, EntryDelete delete)
    {
        var from = source.Path;
        var opened = source.Parent.Handle.OpenChild(source.Entry.Name, EntryAccess.Delete, new(Share: FileShare.Read));
        if (opened is EntryOpen.Failed failure)
            return new TransferItem.Copied(from, to, new EntryEditOutcome.Refused(from, failure.WindowsError));

        using var sourceHandle = ((EntryOpen.Opened)opened).Entry;
        return source.Verify(sourceHandle) is { } changed ? new TransferItem.Copied(from, to, changed)
            : RemoveSource(from, to, sourceHandle, delete);
    }

    private static TransferItem RemoveSource(string source, string destination, EntryHandle verified, EntryDelete delete) =>
        delete.RemoveCheckedFile(verified) switch
        {
            DeleteOutcome.Accepted => new TransferItem.Edit(source, new EntryEditOutcome.Applied(destination)),
            DeleteOutcome.Failed failed => new TransferItem.Copied(source, destination, new EntryEditOutcome.Refused(source, failed.WindowsError)),
            _ => new TransferItem.Copied(source, destination, new EntryEditOutcome.SourceChanged(source))
        };

    /// <summary>Whether a transfer copies the entry itself: an ordinary file, or a link, which is never followed. A
    /// folder is entered, and other reparse points, such as cloud files, are not copied.</summary>
    internal static bool IsFileOrLink(EntryTag tag) => IsOrdinaryFile(tag) || tag.IsNameSurrogate;

    internal static bool IsOrdinaryFile(EntryTag tag) =>
        (tag.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == 0;
}
