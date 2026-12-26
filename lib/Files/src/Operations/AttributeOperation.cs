using System.Collections.Immutable;
using System.ComponentModel;
using Syno.Index;

namespace Syno.Files;

/// <summary>What Attributes changes on each entry. An attribute in neither set keeps each entry's own value.</summary>
/// <param name="Modified">The new modified date and time; null keeps each entry's own.</param>
/// <param name="IncludeContents">Also change every entry inside the marked folders. A link to a folder is changed
/// itself but not entered.</param>
public sealed record AttributeChange(FileAttributes Set, FileAttributes Clear, DateTimeOffset? Modified, bool IncludeContents)
{
    public const FileAttributes Changeable =
        FileAttributes.ReadOnly | FileAttributes.Hidden | FileAttributes.System | FileAttributes.Archive;

    public bool ChangesNothing => Set == 0 && Clear == 0 && Modified is null;
}

/// <param name="EstimatedItems">The marked entries and, from the index, the entries inside the marked folders that the
/// walk enters; null until the index answers, and while it cannot answer.</param>
public readonly record struct AttributeProgress(int Items, ulong? EstimatedItems);

public abstract record AttributeFailure
{
    private AttributeFailure() { }

    /// <summary>The entry at the marked name is not the entry that was marked.</summary>
    public sealed record Changed : AttributeFailure;
    public sealed record VolumeUnavailable : AttributeFailure;
    public sealed record Failed(int WindowsError) : AttributeFailure;
}

public sealed record AttributeIssue(string Path, AttributeFailure Failure);

/// <param name="Items">The entries that now have the requested attributes and date.</param>
public sealed record AttributeReport(int Items, ImmutableArray<AttributeIssue> Issues, bool Stopped);

/// <param name="Folders">The selected entries by the folder that holds them, each folder once.</param>
internal sealed record AttributeSelection(ImmutableArray<SourceFolder> Folders, AttributeChange Change);

/// <summary>Changes the attributes and the modified time of a captured selection as one turn in the Transfers lane.</summary>
internal sealed class AttributeOperation(OperationQueue queue, IndexClient? index = null)
{
    private const int InvalidData = 13;
    private static readonly TimeSpan EstimateTimeout = TimeSpan.FromSeconds(3);
    private static readonly AttributeFailure Changed = new AttributeFailure.Changed();
    private static readonly AttributeFailure VolumeUnavailable = new AttributeFailure.VolumeUnavailable();

    internal Operation<AttributeProgress, AttributeReport> Start(AttributeSelection selection, CancellationToken token,
        CancellationToken laneToken)
    {
        var change = selection.Change;
        if ((change.Set & change.Clear) != 0 || ((change.Set | change.Clear) & ~AttributeChange.Changeable) != 0)
            throw new ArgumentException("Attributes sets or clears only Read-only, Hidden, System and Archive, each in one direction.",
                nameof(selection));
        return new((operation, stop) => RunAsync(selection, operation, stop), token, laneToken);
    }

    private async Task<AttributeReport> RunAsync(AttributeSelection selection,
        Operation<AttributeProgress, AttributeReport> operation, CancellationToken token)
    {
        var (folders, change) = selection;
        if (token.IsCancellationRequested || folders.All(static folder => folder.Entries.IsDefaultOrEmpty))
            return new(0, [], token.IsCancellationRequested);

        // A folder that cannot be opened, or that is no longer the captured one, is reported, and the others still change.
        List<AttributeIssue> refused = [];
        List<OpenedFolder> opened = [];
        try
        {
            foreach (var source in folders)
            {
                if (!source.Entries.IsDefaultOrEmpty && Open(source, refused) is { } folder)
                    opened.Add(folder);
            }
            if (opened.Count == 0)
                return new(0, [.. refused], Stopped: false);

            Estimate(opened, change.IncludeContents, operation, token);
            var files = new UsedFiles();
            foreach (var (source, parent, _) in opened)
                files.Change(UsedFiles.PathOf(parent, source.Folder.Path), source.Entries.Select(static entry => entry.Name));
            var id = queue.Enqueue(OperationLane.Transfers, opened.SelectMany(static folder => folder.Volume.Devices), operation.Id, files);
            return await queue.RunAsync(id, (work, stop) =>
                Task.FromResult(new Walk(work, change, operation, refused).Run(opened, stop)), token).ConfigureAwait(false);
        }
        finally
        {
            foreach (var folder in opened)
                folder.Parent.Dispose();
        }
    }

    /// <returns>The folder opened and checked against its captured identity; null after adding the reason to
    /// <paramref name="refused"/>.</returns>
    private static OpenedFolder? Open(SourceFolder source, List<AttributeIssue> refused)
    {
        var path = source.Folder.Path;
        var opened = EntryHandle.OpenParent(path);
        if (opened is EntryOpen.Failed failure)
        {
            refused.Add(new(path, new AttributeFailure.Failed(failure.WindowsError)));
            return null;
        }
        var parent = ((EntryOpen.Opened)opened).Entry;
        var volume = OperationVolume.Read(parent);
        var problem = volume is null ? VolumeUnavailable : null;
        if (volume is not null && source.Folder.Identity is { } expected)
        {
            var error = parent.ReadIdentity(out var actual);
            problem = error != 0 ? new AttributeFailure.Failed(error)
                : volume.VolumeGuid != expected.Volume || actual.FileId != expected.FileId ? Changed : null;
        }
        if (problem is null)
            return new(source, parent, volume!);
        parent.Dispose();
        refused.Add(new(path, problem));
        return null;
    }

    /// <summary>Publishes the planned item count: the marked entries and, with their contents, what the index holds
    /// inside the marked folders, so the walk itself never counts ahead.</summary>
    /// <remarks>A marked folder that is a reparse point gives no total: the walk enters some of them, such as cloud
    /// placeholders, and not links, which the listing does not tell apart. Without a count for every folder, the change
    /// shows no planned count.</remarks>
    private void Estimate(List<OpenedFolder> folders, bool includeContents,
        Operation<AttributeProgress, AttributeReport> operation, CancellationToken token)
    {
        ulong selected = 0;
        List<(string Folder, List<string> Names)> lookups = [];
        foreach (var folder in folders)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            List<string> inside = [];
            foreach (var entry in folder.Source.Entries)
            {
                if (!names.Add(entry.Name) || !includeContents || !entry.IsDirectory)
                    continue;
                if (index is null || inside.Count == IndexClient.FolderSizeNameLimit || !WindowsPath.IsLeaf(entry.Name) ||
                    (entry.Attributes & FileAttributes.ReparsePoint) != 0)
                    return;
                inside.Add(entry.Name);
            }
            selected += (ulong)names.Count;
            if (inside.Count != 0)
                lookups.Add((folder.Source.Folder.Path, inside));
        }

        if (lookups.Count == 0)
            operation.Update(selected, static (progress, total) => progress with { EstimatedItems = total });
        else
            operation.UpdateInBackground<ulong>(async stop =>
            {
                var total = selected;
                foreach (var (folder, inside) in lookups)
                {
                    var result = await index!.ReadTreeTotalsAsync(folder, inside, EstimateTimeout, stop).ConfigureAwait(false);
                    if (result is not IndexOutcome<IndexedTreeTotals>.Available { Value.Items: var descendants } ||
                        descendants > ulong.MaxValue - total)
                        return null;
                    total += descendants;
                }
                return total;
            }, static (progress, total) => progress with { EstimatedItems = total }, token);
    }

    private sealed record OpenedFolder(SourceFolder Source, EntryHandle Parent, OperationVolume Volume);

    /// <summary>Changes the marked entries, and with <see cref="AttributeChange.IncludeContents"/> the entries below
    /// each marked folder, depth first. Each step holds the turn, so a pause or a yield waits between entries.</summary>
    /// <param name="refused">The folders that could not be opened, reported first.</param>
    private sealed class Walk(OperationWork work, AttributeChange change,
        Operation<AttributeProgress, AttributeReport> operation, IEnumerable<AttributeIssue> refused)
    {
        private readonly ImmutableArray<AttributeIssue>.Builder _issues = ImmutableArray.CreateBuilder<AttributeIssue>();
        private readonly Stack<Folder> _folders = new();
        private int _items;
        // The volume of the folder whose marked entries are changing, which their listed identities name.
        private Guid? _volume;

        internal AttributeReport Run(IReadOnlyList<OpenedFolder> folders, CancellationToken stop)
        {
            _issues.AddRange(refused);
            var stopped = false;
            try
            {
                foreach (var folder in folders)
                {
                    _volume = folder.Volume.VolumeGuid;
                    var names = new HashSet<string>(StringComparer.Ordinal);
                    foreach (var entry in folder.Source.Entries)
                    {
                        if (!names.Add(entry.Name))
                            continue;
                        Enter(stop);
                        try
                        {
                            Change(folder.Parent, Path.Join(folder.Source.Folder.Path, entry.Name), entry.Name, entry.Identity);
                        }
                        finally
                        {
                            work.Queue.LeaveWork(work.Turn);
                        }
                        ChangeContents(stop);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                stopped = true;
            }
            finally
            {
                while (_folders.TryPop(out var folder))
                    folder.Dispose();
            }
            return new(_items, _issues.ToImmutable(), stopped);
        }

        private void ChangeContents(CancellationToken stop)
        {
            while (_folders.TryPeek(out var folder))
            {
                Enter(stop);
                try
                {
                    if (Next(folder) is { } row)
                        Change(folder.View, Path.Join(folder.Path, row.Name), row.Name, listed: null);
                    else
                        _folders.Pop().Dispose();
                }
                finally
                {
                    work.Queue.LeaveWork(work.Turn);
                }
            }
        }

        private void Enter(CancellationToken stop)
        {
            stop.ThrowIfCancellationRequested();
            if (!work.Queue.EnterWorkAsync(work.Turn, stop).AsTask().GetAwaiter().GetResult())
                throw new OperationCanceledException(stop);
        }

        private void Change(EntryHandle container, string path, string name, FileIdentity? listed)
        {
            var opened = container.OpenChild(name, EntryAccess.ChangeAttributes);
            if (opened is EntryOpen.Failed failure)
            {
                Record(path, new AttributeFailure.Failed(failure.WindowsError));
                return;
            }

            using var entry = ((EntryOpen.Opened)opened).Entry;
            if (listed is { } expected && CheckIdentity(entry, expected) is { } refused)
            {
                Record(path, refused);
                return;
            }
            var error = entry.ReadTag(out var tag);
            if (error == 0)
            {
                // Windows reports Normal only for an entry without other attributes, and accepts it only alone.
                var current = tag.Attributes & ~FileAttributes.Normal;
                var attributes = (current & ~change.Clear) | change.Set;
                if (attributes != current || change.Modified is not null)
                    error = entry.WriteBasicInfo(attributes == current ? 0 : attributes == 0 ? FileAttributes.Normal : attributes,
                        change.Modified);
            }
            if (error != 0)
            {
                Record(path, new AttributeFailure.Failed(error));
                return;
            }

            _items++;
            operation.Update(1, static (progress, count) => progress with { Items = progress.Items + count });
            if (!change.IncludeContents || !tag.IsDirectory || tag.IsNameSurrogate)
                return;
            var view = entry.OpenDirectoryView(container, name, tag, new(EntryAccess.List));
            if (view is EntryOpen.Failed unavailable)
                Record(path, new AttributeFailure.Failed(unavailable.WindowsError));
            else
                _folders.Push(new Folder(((EntryOpen.Opened)view).Entry, path));
        }

        private AttributeFailure? CheckIdentity(EntryHandle entry, FileIdentity listed)
        {
            if (_volume is not { } local)
                return VolumeUnavailable;
            if (local != listed.Volume)
                return Changed;
            var error = entry.ReadIdentity(out var actual);
            return error != 0 ? new AttributeFailure.Failed(error) : actual.FileId != listed.FileId ? Changed : null;
        }

        private FolderEntry? Next(Folder folder)
        {
            try
            {
                return folder.Scan.MoveNext() ? folder.Scan.Current : null;
            }
            catch (Win32Exception error)
            {
                Record(folder.Path, new AttributeFailure.Failed(error.NativeErrorCode));
            }
            catch (InvalidDataException)
            {
                Record(folder.Path, new AttributeFailure.Failed(InvalidData));
            }
            return null;
        }

        private void Record(string path, AttributeFailure failure) => _issues.Add(new(path, failure));
    }

    private sealed class Folder(EntryHandle view, string path) : IDisposable
    {
        internal EntryHandle View { get; } = view;
        internal string Path { get; } = path;
        internal DirectoryScan Scan { get; } = new(view);

        public void Dispose()
        {
            Scan.Dispose();
            View.Dispose();
        }
    }
}
