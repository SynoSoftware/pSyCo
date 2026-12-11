using System.Runtime.CompilerServices;
using Syno.Files;
using Syno.Index;
using Syno.SyCo.Models;

namespace Syno.SyCo.Services;

public sealed class Engine
{
    private readonly Folders _folders;
    private readonly Func<string, IReadOnlyList<string>?, CancellationToken, Task<IndexedFolderSizes?>> _readSizes;

    public Engine(Folders folders) : this(folders, folders.ReadSizesAsync) { }

    internal Engine(Folders folders, Func<string, IReadOnlyList<string>?, CancellationToken, Task<IndexedFolderSizes?>> readSizes)
    {
        _folders = folders;
        _readSizes = readSizes;
    }

    internal Task<FolderRows?> ReadFolderAsync(
        FolderLocation location, FolderRows? previous, bool changedOnDisk, CancellationToken cancellationToken) =>
        Task.Run(() => ReadRowsAsync(location, previous, changedOnDisk, cancellationToken), cancellationToken);

    private async Task<FolderRows?> ReadRowsAsync(
        FolderLocation location, FolderRows? previous, bool changedOnDisk, CancellationToken cancellationToken)
    {
        string path;
        try
        {
            if (location.BasePath is { } basePath)
                path = Path.GetFullPath(location.Path, basePath);
            else if (Path.IsPathFullyQualified(location.Path))
                path = Path.GetFullPath(location.Path);
            else
                return null;
            path = Path.TrimEndingDirectorySeparator(path);
        }
        catch (Exception error) when (error is ArgumentException or IOException)
        {
            return null;
        }

        var listing = await (changedOnDisk ? _folders.RefreshAsync(path, cancellationToken)
            : _folders.OpenAsync(path, cancellationToken)).ConfigureAwait(false);
        try
        {
            if (listing.Completeness != ListingCompleteness.Unavailable)
            {
                if (!StringComparer.Ordinal.Equals(previous?.Listing.Folder, path))
                    previous = null;
                return Project(listing, previous, cancellationToken);
            }
        }
        catch
        {
            await listing.DisposeAsync().ConfigureAwait(false);
            throw;
        }
        await listing.DisposeAsync().ConfigureAwait(false);
        return null;
    }

    private static FolderRows Project(FolderListing listing, FolderRows? previous, CancellationToken cancellationToken)
    {
        var page = listing.ReadPage(0, FolderListing.PageLimit);
        var rows = new FolderRows(listing, page.Total);
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var row in page.Rows.Span)
            {
                if (row.IsGone)
                    continue;
                var entry = row.Entry;
                var old = previous?.Find(entry.Name);
                var item = old is not null && old.Entry == entry ? old
                    : new EntryRow(entry, listing.Folder, entry.IsDirectory && old?.Totals is { Source: FolderSizeSource.Index } indexed
                        ? indexed : null);
                rows.Add(item);
                if (entry.IsDirectory)
                {
                    if (!rows.FoldedNames.TryAdd(entry.Name, item))
                        rows.FoldedNames[entry.Name] = null;
                    if (previous is not null && !ReferenceEquals(item, old) &&
                        rows.ChangedDirectories.Count <= Folders.VisibleSizeLimit)
                        rows.ChangedDirectories.Add(entry.Name);
                }
            }
            var next = page.Offset + page.Rows.Length;
            if (next >= page.Total)
                return rows;
            page = listing.ReadPage(next, FolderListing.PageLimit);
        }
    }

    internal static Task<PanelMarks> CompareAsync(PanelSnapshot left, PanelSnapshot right, CancellationToken cancellationToken) =>
        Task.Run(() =>
        {
            var differences = FolderComparison.Compare(left.Visible.Select(row => row.Entry),
                right.Visible.Select(row => row.Entry), cancellationToken);
            return new PanelMarks(RowsFor(left.Folder, differences.Left), RowsFor(right.Folder, differences.Right));

            IReadOnlyList<EntryRow> RowsFor(FolderRows folder, IReadOnlyList<string> names)
            {
                var rows = new List<EntryRow>(names.Count);
                foreach (var name in names)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    rows.Add(folder.ByName[name].Row);
                }
                return rows.AsReadOnly();
            }
        }, cancellationToken);

    internal static Task<CompareTargets> ResolveCompareTargetsAsync(PanelSnapshot active, PanelSnapshot? other,
        CancellationToken cancellationToken) => Task.Run<CompareTargets>(() =>
    {
        using var marks = MarkedFiles(active, cancellationToken).GetEnumerator();
        var hasMarks = active.Marks.Count != 0;
        var first = active.Focus;
        if (hasMarks)
            first = marks.MoveNext() ? marks.Current : null;
        if (first is null || first.Entry.IsDirectory)
            return new CompareTargets.None();

        var left = Path.Join(active.Folder.Listing.Folder, first.Name);
        if (hasMarks && marks.MoveNext())
            return new CompareTargets.Pair(left, Path.Join(active.Folder.Listing.Folder, marks.Current.Name));
        if (other is null)
            return new CompareTargets.First(left);

        var folder = other.Folder.Listing.Folder;
        if (hasMarks && MarkedFiles(other, cancellationToken).FirstOrDefault() is { } marked)
            return new CompareTargets.Pair(left, Path.Join(folder, marked.Name));

        var right = Path.Join(folder, first.Name);
        var identity = active.Folder.Listing.Reference.Identity;
        if (string.Equals(left, right, StringComparison.Ordinal) ||
            identity is not null && identity == other.Folder.Listing.Reference.Identity)
            return new CompareTargets.First(left);

        cancellationToken.ThrowIfCancellationRequested();
        var exists = File.Exists(right);
        cancellationToken.ThrowIfCancellationRequested();
        return exists ? new CompareTargets.Pair(left, right) : new CompareTargets.First(left);
    }, cancellationToken);

    private static IEnumerable<EntryRow> MarkedFiles(PanelSnapshot snapshot, CancellationToken token)
    {
        foreach (var mark in snapshot.Marks)
        {
            token.ThrowIfCancellationRequested();
            if (mark is EntryRow { Entry.IsDirectory: false } row && snapshot.Contains(row))
                yield return row;
        }
    }

    internal Task<List<SizeChange>> ReadSizesAsync(
        FolderRows rows, IReadOnlyList<string>? names, CancellationToken cancellationToken) =>
        Task.Run<List<SizeChange>>(async () =>
        {
            var reply = await _readSizes(rows.Listing.Folder, names, cancellationToken).ConfigureAwait(false);
            return reply is null ? [] : MatchSizes(rows, reply.Entries, cancellationToken);
        }, cancellationToken);

    internal async IAsyncEnumerable<MeasuredFolder> MeasureSizesAsync(FolderView view, IReadOnlyList<object> targets,
        bool showHiddenFiles, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var candidates = await Task.Run(() => CaptureUnindexedFolders(view, targets, showHiddenFiles, cancellationToken),
            cancellationToken).ConfigureAwait(false);
        foreach (var row in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (row.HasIndexedSize)
                continue;

            var path = Path.Join(view.Folder.Listing.Folder, row.Name);
            var measurement = await _folders.MeasureAsync(path, cancellationToken).ConfigureAwait(false);
            yield return new MeasuredFolder(row, measurement);
        }
    }

    private static List<EntryRow> CaptureUnindexedFolders(FolderView view, IReadOnlyList<object> targets,
        bool showHiddenFiles, CancellationToken cancellationToken)
    {
        List<EntryRow> candidates = [];
        foreach (var target in targets)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (target is EntryRow { Entry.IsDirectory: true, HasIndexedSize: false } row &&
                view.Contains(row, showHiddenFiles))
                candidates.Add(row);
        }
        return candidates;
    }

    private static List<SizeChange> MatchSizes(
        FolderRows rows, IReadOnlyList<IndexedFolderSize> entries, CancellationToken cancellationToken)
    {
        var matched = new List<SizeChange>(entries.Count);
        Dictionary<EntryRow, FolderTotals?>? folded = null;
        foreach (var entry in entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (entry is { Bytes: null, Files: null, Folders: null })
                continue;

            var totals = new FolderTotals(entry.Bytes, entry.Files, entry.Folders, FolderSizeSource.Index);
            if (rows.Find(entry.Name) is { } row)
            {
                if (row.Entry.IsDirectory)
                    matched.Add(new SizeChange(row, totals));
            }
            else if (rows.FoldedNames.TryGetValue(entry.Name, out row) && row is not null)
            {
                folded ??= [];
                if (!folded.TryAdd(row, totals))
                    folded[row] = null;
            }
        }
        if (folded is not null)
        {
            var exact = matched.Select(change => change.Row).ToHashSet();
            foreach (var (row, totals) in folded)
            {
                if (totals is not null && !exact.Contains(row))
                    matched.Add(new SizeChange(row, totals));
            }
        }
        return matched;
    }
}
