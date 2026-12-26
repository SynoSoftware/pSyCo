using System.ComponentModel;
using static Syno.Files.EntryEdits;

namespace Syno.Files;

/// <param name="Identity">The file that a Mirror copied from; null for an extra entry, which its kind, size and date tell.</param>
internal readonly record struct MirrorEntry(string RelativePath, EntryIdentity? Identity, EntryTag Tag, long? Size,
    DateTimeOffset? Modified);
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

/// <summary>Finds the destination-only entries by the listings of both trees, with children before their directory.</summary>
internal sealed class MirrorReview : IDisposable
{
    private const EntryAccess DirectoryAccess = EntryAccess.List | EntryAccess.Traverse;
    private readonly Stack<Frame> _folders = new();
    private readonly string _source;
    private readonly string _destination;
    private PathComponent _entry;
    private bool _readsSource;

    internal MirrorReview(EditParent source, EditParent destination)
    {
        _source = source.Path;
        _destination = destination.Path;
        _folders.Push(new Frame(source.Handle, destination.Handle, relativePath: string.Empty));
    }

    /// <summary>The path that the last step read, which a failure of that step is about.</summary>
    internal string Reading => Path.Join(_readsSource ? _source : _destination, _entry.Relative);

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
                left = source.Reopen(DirectoryAccess);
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
            if (SynchronizationRoots.Open(source, destination, out var opened) is { } refusal)
                return new MirrorReviewOutcome.Unavailable(refusal);
            using var roots = opened!;
            token.ThrowIfCancellationRequested();
            var turn = queue.Enqueue(OperationLane.Transfers, roots.Devices, files: roots.Files);
            var outcome = await queue.RunAsync(turn, (work, stop) => RetainAsync(new(roots.Source, roots.SourceId),
                    new(roots.Destination, roots.DestinationId), work, stop), token)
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
            return new MirrorReviewOutcome.Unavailable(new EntryEditOutcome.Refused(review?.Reading ?? destination.Parent.Path,
                error.NativeErrorCode));
        }
        catch (Exception error) when (error is InvalidDataException or OverflowException)
        {
            return new MirrorReviewOutcome.Unavailable(new EntryEditOutcome.UnresolvedPath(review?.Reading ?? destination.Parent.Path));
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
        _entry = new(folder.RelativePath, Name: string.Empty);
        switch (folder.Phase)
        {
            // The destination is listed first, so a file that the copy writes meanwhile is no extra.
            case Phase.Destination:
                if (folder.Listing.MoveNext())
                {
                    var row = folder.Listing.Current;
                    CheckReadable(_entry = new(folder.RelativePath, row.Name), folder.Listing.Tag);
                    folder.Add(row, folder.Listing.Tag);
                }
                else
                    folder.Phase = Phase.Source;
                return true;
            case Phase.Source:
                _readsSource = true;
                if (folder.Source?.MoveNext() == true)
                    Match(folder, folder.Source);
                else
                    folder.List();
                _readsSource = false;
                return true;
            default:
                if (folder.Extras.MoveNext())
                {
                    AddExtra(folder, folder.Extras.Current);
                    return true;
                }
                _folders.Pop();
                Publish(folder.Extra);
                folder.Dispose();
                return true;
        }
    }

    private void Match(Frame folder, DirectoryScan listing)
    {
        var (name, tag) = (listing.Current.Name, listing.Tag);
        CheckReadable(_entry = new(folder.RelativePath, name), tag);
        // The Mirror writes a large file beside the one that it replaces while this review runs, and renames it at any moment.
        if (folder.Parts?.Remove(name, out var part) == true)
            folder.Listed.Remove(part);
        if (!folder.Listed.Remove(name, out var existing))
            return;
        if (existing.Tag.IsDirectory != tag.IsDirectory || existing.Tag.IsNameSurrogate != tag.IsNameSurrogate)
        {
            _readsSource = false;
            _entry = new(folder.RelativePath, existing.Entry.Name);
            throw new InvalidDataException($"The source and destination have different kinds at {_entry.Relative}.");
        }
        // A link is one entry: what it leads to is outside both trees.
        if (!tag.IsDirectory || tag.IsNameSurrogate)
            return;
        var from = OpenFolder(listing.Directory, _entry, tag);
        try
        {
            _readsSource = false;
            var path = _entry = new(folder.RelativePath, existing.Entry.Name);
            _folders.Push(new Frame(from, OpenFolder(folder.Listing.Directory, path, existing.Tag), path.Relative));
        }
        catch
        {
            from.Dispose();
            throw;
        }
    }

    private void AddExtra(Frame folder, (FolderEntry Entry, EntryTag Tag) listed)
    {
        var (row, tag) = listed;
        var path = _entry = new(folder.RelativePath, row.Name);
        if (tag.IsDirectory)
        {
            var extra = new MirrorEntry(path.Relative, Identity: null, tag, Size: null, Modified: null);
            if (tag.IsNameSurrogate)
                Publish(extra);
            else
                _folders.Push(new Frame(source: null, OpenFolder(folder.Listing.Directory, path, tag), path.Relative, extra));
            return;
        }
        if (row is not { Size: not null, Modified: not null })
            throw new InvalidDataException($"The destination metadata is incomplete for {path.Relative}.");
        Publish(new MirrorEntry(path.Relative, Identity: null, tag, row.Size, row.Modified));
    }

    private static EntryHandle OpenFolder(EntryHandle parent, PathComponent path, EntryTag listed)
    {
        using var entry = Open(parent.OpenChild(path.Name, EntryAccess.Inspect), path);
        var error = entry.ReadTag(out var tag);
        if (error != 0)
            throw Failure(path.Relative, error);
        if (tag != listed)
            throw new InvalidDataException($"The folder changed during review at {path.Relative}.");
        return Open(entry.OpenDirectoryView(parent, path.Name, tag, new(DirectoryAccess)), path);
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

    private static void CheckReadable(PathComponent path, EntryTag tag)
    {
        if ((tag.Attributes & FileAttributes.ReparsePoint) != 0 && tag.Tag == 0)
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

    private readonly record struct ReviewedRoot(EditParent Parent, EntryIdentity Identity)
    {
        internal TransferRoot Binding => new(Parent.Path, Identity);
    }

    private enum Phase { Destination, Source, Extras }

    private sealed class Frame : IDisposable
    {
        internal Frame(EntryHandle? source, EntryHandle destination, string relativePath, MirrorEntry? extra = null)
        {
            Source = source is null ? null : new DirectoryScan(source);
            RelativePath = relativePath;
            Extra = extra;
            Listing = new DirectoryScan(destination);
            Listed = new(source is not null && !destination.IsCaseSensitiveDirectory() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        }

        internal Phase Phase { get; set; }
        /// <summary>Null when the source has no such folder.</summary>
        internal DirectoryScan? Source { get; }
        internal string RelativePath { get; }
        internal MirrorEntry? Extra { get; }
        internal DirectoryScan Listing { get; }
        /// <summary>The destination's entries that no source entry has matched yet.</summary>
        internal Dictionary<string, (FolderEntry Entry, EntryTag Tag)> Listed { get; }
        /// <summary>The names of files that the copy writes beside their old ones, by the name that each gets.</summary>
        internal Dictionary<string, string>? Parts { get; private set; }
        internal IEnumerator<(FolderEntry Entry, EntryTag Tag)> Extras { get; private set; } = null!;

        internal void Add(FolderEntry row, EntryTag tag)
        {
            // A drive that does not list by name can give a file twice while the copy replaces files in the folder.
            Listed[row.Name] = (row, tag);
            if (!tag.IsDirectory && UnfinishedFile.WholeName(row.Name) is { } whole)
                (Parts ??= new(Listed.Comparer))[whole] = row.Name;
        }

        internal void List()
        {
            Extras = Listed.Values.GetEnumerator();
            Phase = Phase.Extras;
        }

        public void Dispose()
        {
            Listing.Dispose();
            Source?.Dispose();
            if (RelativePath.Length != 0)
            {
                Source?.Directory.Dispose();
                Listing.Directory.Dispose();
            }
        }
    }
}
