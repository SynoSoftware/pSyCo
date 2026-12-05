using System.ComponentModel;
using System.Runtime.Versioning;
using static Syno.Files.EntryEdits;

namespace Syno.Files;

internal readonly record struct MirrorEntry(string RelativePath, EntryIdentity Identity, EntryTag Tag, long? Size,
    DateTimeOffset? Modified);
[SupportedOSPlatform("windows")]
internal readonly record struct TransferRoot(string Path, EntryIdentity Identity)
{
    internal EditParentOpen Reopen(EntryAccess access = EntryAccess.Traverse)
    {
        var opened = OpenParent(Path, access);
        if (opened is not EditParentOpen.Opened ready)
            return opened;
        var error = ready.Parent.Handle.ReadIdentity(out var identity);
        if (error == 0 && identity == Identity)
            return ready;
        ready.Parent.Handle.Dispose();
        return new EditParentOpen.Failed(error == 0 ? new EntryEditOutcome.UnresolvedPath(Path)
            : new EntryEditOutcome.Refused(Path, error));
    }
}
public readonly record struct MirrorTally(long Files, long Folders, ulong Bytes)
{
    public FileAttributes ProtectedAttributes { get; init; }
}

[SupportedOSPlatform("windows")]
public abstract class MirrorReviewOutcome
{
    private MirrorReviewOutcome() { }

    /// <summary>Retains the entries counted by this review until disposed.</summary>
    public sealed class Available : MirrorReviewOutcome, IDisposable
    {
        private readonly MirrorEntries? _candidates;

        internal Available(MirrorTally tally, TransferRoot source, TransferRoot destination, MirrorEntries? candidates)
        {
            Tally = tally;
            Source = source;
            Destination = destination;
            _candidates = candidates;
        }

        public MirrorTally Tally { get; }
        internal TransferRoot Source { get; }
        internal TransferRoot Destination { get; }

        /// <remarks>The operation reads one pass at a time.</remarks>
        internal IEnumerable<MirrorEntry> ReadCandidates() => _candidates?.Read() ?? [];

        public void Dispose() => _candidates?.Dispose();
    }

    public sealed class Unavailable(EntryEditOutcome reason) : MirrorReviewOutcome
    {
        public EntryEditOutcome Reason { get; } = reason;
    }

    public sealed class Stopped : MirrorReviewOutcome { }
}

/// <summary>Reads destination-only entries from held roots, with children before their directory.</summary>
[SupportedOSPlatform("windows")]
internal sealed class MirrorReview : IDisposable
{
    private const EntryAccess DirectoryAccess = EntryAccess.List | EntryAccess.Traverse;
    private const int FileNotFound = 2;
    private readonly Stack<Frame> _folders = new();

    internal MirrorReview(EditParent source, EditParent destination) =>
        _folders.Push(new Frame(source.Handle, destination.Handle, relativePath: string.Empty));

    internal MirrorEntry? Candidate { get; private set; }
    internal MirrorTally Tally { get; private set; }

    internal static Task<MirrorReviewOutcome> ReadAsync(string source, string destination, OperationQueue queue,
        CancellationToken token) => Task.Run(() => ReadRootsAsync(source, destination, queue, token));

    internal static async Task<MirrorReviewOutcome> ReadAlongsideCopyAsync(TransferRoot source, TransferRoot destination,
        OperationWork work, CancellationToken token)
    {
        var abandoned = new TaskCompletionSource<MirrorReviewOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var stop = token.Register(() => abandoned.TrySetResult(new MirrorReviewOutcome.Stopped()));
        var reading = Task.Run(() => ReadCompanionAsync(source, destination, work, abandoned, token));
        await Task.WhenAny(reading, abandoned.Task).ConfigureAwait(false);
        if (!abandoned.Task.IsCompleted)
            return await reading.ConfigureAwait(false);

        _ = ReleaseAbandonedAsync(reading);
        return await abandoned.Task.ConfigureAwait(false);
    }

    private static async Task<MirrorReviewOutcome> ReadCompanionAsync(TransferRoot source, TransferRoot destination, OperationWork work,
        TaskCompletionSource<MirrorReviewOutcome> abandoned, CancellationToken token)
    {
        try
        {
            using var stall = new TransferStallWatch(work, TimeProvider.System, onStalled: locations =>
                abandoned.TrySetResult(new MirrorReviewOutcome.Unavailable(new EntryEditOutcome.Interrupted(locations.Destination))));
            if (abandoned.Task.IsCompleted || !await work.Queue.WaitForReadAsync(work.Turn, token).ConfigureAwait(false))
                return new MirrorReviewOutcome.Stopped();
            EditParentOpen left;
            using (stall.Begin(new(source.Path, destination.Path)))
                left = source.Reopen();
            if (left is EditParentOpen.Failed unavailable)
                return new MirrorReviewOutcome.Unavailable(unavailable.Outcome);
            var from = ((EditParentOpen.Opened)left).Parent;
            using var sourceHandle = from.Handle;
            if (abandoned.Task.IsCompleted || !await work.Queue.WaitForReadAsync(work.Turn, token).ConfigureAwait(false))
                return new MirrorReviewOutcome.Stopped();
            EditParentOpen right;
            using (stall.Begin(new(source.Path, destination.Path)))
                right = destination.Reopen(DirectoryAccess);
            if (right is EditParentOpen.Failed refused)
                return new MirrorReviewOutcome.Unavailable(refused.Outcome);
            var to = ((EditParentOpen.Opened)right).Parent;
            using var destinationHandle = to.Handle;
            return await RetainAsync(new(from, source.Identity), new(to, destination.Identity), work, token, stall, abandoned.Task)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return new MirrorReviewOutcome.Stopped();
        }
    }

    private static async Task ReleaseAbandonedAsync(Task<MirrorReviewOutcome> reading)
    {
        try
        {
            using var review = await reading.ConfigureAwait(false) as MirrorReviewOutcome.Available;
        }
        catch (Exception error)
        {
            System.Diagnostics.Trace.TraceError(error.ToString());
        }
    }

    private static async Task<MirrorReviewOutcome> ReadRootsAsync(string source, string destination, OperationQueue queue,
        CancellationToken token)
    {
        try
        {
            token.ThrowIfCancellationRequested();
            var left = OpenParent(source, EntryAccess.Traverse);
            if (left is EditParentOpen.Failed missingSource)
                return new MirrorReviewOutcome.Unavailable(missingSource.Outcome);
            var from = ((EditParentOpen.Opened)left).Parent;
            using var sourceHandle = from.Handle;
            token.ThrowIfCancellationRequested();
            var right = OpenParent(destination, DirectoryAccess);
            if (right is EditParentOpen.Failed missingDestination)
                return new MirrorReviewOutcome.Unavailable(missingDestination.Outcome);
            var to = ((EditParentOpen.Opened)right).Parent;
            using var destinationHandle = to.Handle;
            var error = sourceHandle.ReadIdentity(out var fromId);
            if (error != 0)
                return new MirrorReviewOutcome.Unavailable(new EntryEditOutcome.Refused(from.Path, error));
            error = destinationHandle.ReadIdentity(out var toId);
            if (error != 0)
                return new MirrorReviewOutcome.Unavailable(new EntryEditOutcome.Refused(to.Path, error));
            if (fromId == toId)
                return new MirrorReviewOutcome.Unavailable(new EntryEditOutcome.DestinationInsideSource(to.Path));
            if ((CheckFolderDestination(from, to) ?? CheckFolderDestination(to, from)) is { } overlap)
                return new MirrorReviewOutcome.Unavailable(overlap);

            var fromVolume = OperationVolume.Read(sourceHandle);
            if (fromVolume is null)
                return new MirrorReviewOutcome.Unavailable(new EntryEditOutcome.UnresolvedPath(from.Path));
            var toVolume = fromId.Volume == toId.Volume ? fromVolume : OperationVolume.Read(destinationHandle);
            if (toVolume is null)
                return new MirrorReviewOutcome.Unavailable(new EntryEditOutcome.UnresolvedPath(to.Path));
            token.ThrowIfCancellationRequested();
            var turn = queue.Enqueue(OperationLane.Transfers, fromVolume.Devices.Concat(toVolume.Devices));
            var outcome = await queue.RunAsync(turn, (work, stop) => RetainAsync(new(from, fromId), new(to, toId), work, stop), token)
                .ConfigureAwait(false);
            if (token.IsCancellationRequested && outcome is MirrorReviewOutcome.Available available)
            {
                available.Dispose();
                return new MirrorReviewOutcome.Stopped();
            }
            return outcome;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return new MirrorReviewOutcome.Stopped();
        }
    }

    private static async Task<MirrorReviewOutcome> RetainAsync(ReviewedRoot source, ReviewedRoot destination,
        OperationWork work, CancellationToken token, TransferStallWatch? companionStall = null, Task? abandoned = null)
    {
        using var ownStall = companionStall is null ? new TransferStallWatch(work, TimeProvider.System) : null;
        var stall = companionStall ?? ownStall!;
        MirrorReview? review = null;
        MirrorEntries? candidates = null;
        try
        {
            while (abandoned?.IsCompleted != true && await (abandoned is null
                ? work.Queue.EnterWorkAsync(work.Turn, token)
                : work.Queue.WaitForReadAsync(work.Turn, token)).ConfigureAwait(false))
            {
                try
                {
                    using var watching = stall.Begin(new(source.Parent.Path, destination.Parent.Path));
                    if (review is null)
                    {
                        if (CheckRoot(source) is { } failure)
                            return new MirrorReviewOutcome.Unavailable(failure);
                        if (CheckRoot(destination) is { } changed)
                            return new MirrorReviewOutcome.Unavailable(changed);
                        review = new MirrorReview(source.Parent, destination.Parent);
                    }
                    if (review.MoveNext(token))
                    {
                        if (review.Candidate is { } candidate)
                        {
                            candidates ??= MirrorEntries.Create();
                            candidates.Append(candidate);
                        }
                        continue;
                    }
                    if ((CheckRoot(source) ?? CheckRoot(destination)) is { } moved)
                        return new MirrorReviewOutcome.Unavailable(moved);
                    candidates?.Complete();
                    token.ThrowIfCancellationRequested();
                    var completed = new MirrorReviewOutcome.Available(review.Tally, source.Binding, destination.Binding, candidates);
                    candidates = null;
                    return completed;
                }
                finally
                {
                    if (abandoned is null)
                        work.Queue.LeaveWork(work.Turn);
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Win32Exception error)
        {
            return new MirrorReviewOutcome.Unavailable(new EntryEditOutcome.Refused(destination.Parent.Path, error.NativeErrorCode));
        }
        catch (Exception error) when (error is InvalidDataException or OverflowException)
        {
            return new MirrorReviewOutcome.Unavailable(new EntryEditOutcome.UnresolvedPath(destination.Parent.Path));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return new MirrorReviewOutcome.Unavailable(new EntryEditOutcome.UnresolvedPath(Path.GetTempPath()));
        }
        finally
        {
            review?.Dispose();
            try
            {
                candidates?.Dispose();
            }
            catch (IOException)
            {
                // Closing can retry a buffered write. The incomplete review is already being discarded.
            }
        }
        return new MirrorReviewOutcome.Stopped();
    }

    private static EntryEditOutcome? CheckRoot(ReviewedRoot root)
    {
        var reopened = root.Binding.Reopen();
        if (reopened is EditParentOpen.Failed unavailable)
            return unavailable.Outcome;
        using var handle = ((EditParentOpen.Opened)reopened).Parent.Handle;
        return null;
    }

    /// <remarks>Each step reads at most one entry. The caller only retains candidates it can review later.</remarks>
    internal bool MoveNext(CancellationToken token)
    {
        Candidate = null;
        if (!_folders.TryPeek(out var folder))
            return false;
        token.ThrowIfCancellationRequested();
        if (!folder.Listing.MoveNext())
        {
            _folders.Pop();
            Publish(folder.Extra);
            folder.Dispose();
            return true;
        }

        var name = folder.Listing.Current.Name;
        var path = new PathComponent(folder.RelativePath, name);
        var listed = folder.Listing.Tag;
        CheckLink(path, listed);
        using var source = FindSource(folder, name);
        var sourceTag = source is null ? (EntryTag?)null : ReadTag(source, path);
        if (sourceTag is { } existing)
        {
            CheckLink(path, existing);
            if (listed.IsDirectory != existing.IsDirectory)
                throw new InvalidDataException($"The source and destination have different kinds at {path.Relative}.");
            if (!listed.IsDirectory)
                return true;
        }

        using var destination = Open(folder.Listing.Directory.OpenChild(name, EntryAccess.Inspect), path);
        var tag = ReadTag(destination, path);
        if (tag != listed)
            throw new InvalidDataException($"The destination changed during review at {path.Relative}.");
        MirrorEntry? extra = null;
        if (source is null)
            extra = Capture(destination, path, tag);
        if (tag.IsDirectory)
            Descend(folder, path, new(destination, tag, extra),
                source is not null && sourceTag is { } matched ? new OpenEntry(source, matched) : null);
        else
            Publish(extra);
        return true;
    }

    private void Publish(MirrorEntry? candidate)
    {
        Candidate = candidate;
        if (candidate is not { } extra)
            return;

        var tally = Tally with
        {
            ProtectedAttributes = Tally.ProtectedAttributes | (extra.Tag.Attributes & FileOperations.ProtectedAttributes)
        };
        Tally = extra.Tag.IsDirectory ? tally with { Folders = tally.Folders + 1 } :
            tally with { Files = tally.Files + 1, Bytes = checked(tally.Bytes + (ulong)extra.Size.GetValueOrDefault()) };
    }

    private static EntryHandle? FindSource(Frame folder, string name)
    {
        if (folder.Source is not { } parent)
            return null;
        var opened = parent.OpenChild(name, EntryAccess.Inspect, new(IgnoreCase: folder.IgnoreCase));
        return opened is EntryOpen.Failed { WindowsError: FileNotFound } ? null : Open(opened, new(folder.RelativePath, name));
    }

    private static MirrorEntry Capture(EntryHandle destination, PathComponent path, EntryTag observed)
    {
        var error = destination.ReadTransferEntry(path.Name, out var entry, out var tag);
        if (error != 0)
            throw Failure(path.Relative, error);
        if (tag != observed)
            throw new InvalidDataException($"The destination changed during review at {path.Relative}.");
        if (!tag.IsDirectory && entry is not { Size: not null, Modified: not null })
            throw new InvalidDataException($"The destination metadata is incomplete for {path.Relative}.");
        error = destination.ReadIdentity(out var identity);
        if (error != 0)
            throw Failure(path.Relative, error);
        return new MirrorEntry(path.Relative, identity, tag, entry.Size, entry.Modified);
    }

    private void Descend(Frame parent, PathComponent path, OpenEntry destination, OpenEntry? source)
    {
        var targetView = Open(destination.Handle.OpenDirectoryView(parent.Listing.Directory, path.Name, destination.Tag,
            new(DirectoryAccess)), path);
        EntryHandle? sourceView = null;
        try
        {
            if (source is { } matched && parent.Source is { } from)
                sourceView = Open(matched.Handle.OpenDirectoryView(from, path.Name, matched.Tag,
                    new(DirectoryAccess, parent.IgnoreCase)), path);
            _folders.Push(new Frame(sourceView, targetView, path.Relative, destination.Extra));
        }
        catch
        {
            sourceView?.Dispose();
            targetView.Dispose();
            throw;
        }
    }

    private static EntryTag ReadTag(EntryHandle entry, PathComponent path)
    {
        var error = entry.ReadTag(out var tag);
        return error == 0 ? tag : throw Failure(path.Relative, error);
    }

    private static void CheckLink(PathComponent path, EntryTag tag)
    {
        if (tag.IsNameSurrogate || ((tag.Attributes & FileAttributes.ReparsePoint) != 0 && tag.Tag == 0))
            throw new InvalidDataException($"Cannot review a reparse point at {path.Relative}.");
    }

    private static EntryHandle Open(EntryOpen open, PathComponent path) => open is EntryOpen.Opened opened ? opened.Entry
        : throw Failure(path.Relative, ((EntryOpen.Failed)open).WindowsError);

    private static Win32Exception Failure(string path, int error) =>
        new(error, $"Could not review {path}: {new Win32Exception(error).Message}");

    public void Dispose()
    {
        while (_folders.TryPop(out var folder))
            folder.Dispose();
    }

    private readonly record struct PathComponent(string Parent, string Name)
    {
        internal string Relative => Path.Join(Parent, Name);
    }

    private readonly record struct OpenEntry(EntryHandle Handle, EntryTag Tag, MirrorEntry? Extra = null);
    private readonly record struct ReviewedRoot(EditParent Parent, EntryIdentity Identity)
    {
        internal TransferRoot Binding => new(Parent.Path, Identity);
    }

    private sealed class Frame : IDisposable
    {
        internal Frame(EntryHandle? source, EntryHandle destination, string relativePath, MirrorEntry? extra = null)
        {
            Source = source;
            RelativePath = relativePath;
            Extra = extra;
            IgnoreCase = source is not null && !destination.IsCaseSensitiveDirectory();
            Listing = new DirectoryScan(destination);
        }

        internal EntryHandle? Source { get; }
        internal string RelativePath { get; }
        internal MirrorEntry? Extra { get; }
        internal bool IgnoreCase { get; }
        internal DirectoryScan Listing { get; }

        public void Dispose()
        {
            Listing.Dispose();
            if (RelativePath.Length != 0)
            {
                Source?.Dispose();
                Listing.Directory.Dispose();
            }
        }
    }
}
