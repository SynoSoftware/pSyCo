using System.ComponentModel;
using System.IO.Enumeration;
using System.Runtime.Versioning;
using Syno.Index;

namespace Syno.Files;

public sealed class Folders(IndexClient? index)
{
    public const int VisibleSizeLimit = IndexClient.FolderSizeNameLimit;
    private static readonly TimeSpan IndexTimeout = TimeSpan.FromMilliseconds(200);
    private static readonly TimeSpan SizesTimeout = TimeSpan.FromSeconds(3);
    internal static EnumerationOptions EntryOptions { get; } = new()
    {
        AttributesToSkip = 0,
        IgnoreInaccessible = false
    };

    public Task<FolderListing> OpenAsync(string folder, CancellationToken cancellationToken = default) =>
        Task.Run(() => OpenFolderAsync(folder, index, cancellationToken), cancellationToken);

    public Task<FolderListing> RefreshAsync(string folder, CancellationToken cancellationToken = default) =>
        Task.Run(() => OpenFolderAsync(folder, index: null, cancellationToken), cancellationToken);

    /// <summary>Reads logical bytes and descendant counts directly from disk without following child links.</summary>
    /// <remarks>Cancellation is observed between filesystem calls.</remarks>
    public Task<FolderMeasurement> MeasureAsync(string folder, CancellationToken cancellationToken = default) =>
        Task.Run(() => FolderMeasurement.Read(folder, cancellationToken), cancellationToken);

    /// <summary>The sizes and counts of the folders in <paramref name="folder"/>, and with <paramref name="writes"/>
    /// the writes of its entries, from the index. Without an index the answer fails as an index that does not answer.</summary>
    public Task<IndexOutcome<IndexedFolderSizes>> ReadSizesAsync(
        string folder, IReadOnlyList<string>? names, bool writes, CancellationToken cancellationToken) =>
        index is null
            ? Task.FromResult<IndexOutcome<IndexedFolderSizes>>(new IndexOutcome<IndexedFolderSizes>.Failed(
                new(IndexFailureKind.Unavailable, "There is no index client.")))
            : index.ReadFolderSizesAsync(folder, SizesTimeout, cancellationToken, names, writes);

    /// <summary>
    /// The names of the folders directly in <paramref name="folder"/>: from the index when it lists the folder, and from
    /// one read of the disk otherwise. It starts no folder watch. A read that fails keeps the names read before the failure.
    /// </summary>
    /// <remarks>Cancellation is observed between filesystem calls; a share that does not answer holds only a pool thread.</remarks>
    public Task<Subfolders> ReadSubfoldersAsync(string folder, bool includeHidden, CancellationToken cancellationToken) =>
        Task.Run(async () =>
        {
            if (index is not null &&
                await index.ReadFolderAsync(folder, IndexTimeout, cancellationToken).ConfigureAwait(false)
                    is IndexOutcome<IReadOnlyList<IndexedEntry>>.Available { Value: { Count: > 0 } indexed })
                return new Subfolders([.. indexed.Where(entry => IsListedFolder(entry.Attributes, includeHidden))
                    .Select(entry => entry.Name).Order(StringComparer.OrdinalIgnoreCase)], Failure: null);

            List<string> names = [];
            Exception? failure = null;
            try
            {
                var source = new FileSystemEnumerable<(string Name, FileAttributes Attributes)>(folder,
                    (ref FileSystemEntry entry) => (entry.FileName.ToString(), entry.Attributes), EntryOptions)
                {
                    ShouldIncludePredicate = (ref FileSystemEntry entry) => entry.IsDirectory,
                };
                foreach (var (name, attributes) in source)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (IsListedFolder(attributes, includeHidden))
                        names.Add(name);
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
            {
                failure = error;
            }
            names.Sort(StringComparer.OrdinalIgnoreCase);
            return new Subfolders(names, failure);
        }, cancellationToken);

    /// <summary>
    /// The folders below <paramref name="root"/> whose names contain <paramref name="text"/>, from the index, at most
    /// <see cref="SearchRange.Limit"/> of them. Null when there is no index or it does not cover the whole root, because
    /// a walk of a drive is too slow to answer typing.
    /// </summary>
    public async Task<FolderMatches?> FindFoldersAsync(string root, string text, bool includeHidden, CancellationToken cancellationToken)
    {
        if (index is null)
            return null;
        var coverage = await index.CheckCoverageAsync(root, descendants: true, IndexTimeout, cancellationToken).ConfigureAwait(false);
        if (coverage is not IndexOutcome<bool>.Available { Value: true })
            return null;

        var query = SearchQuery.Literal(text, new QueryOptions(Scope: root)).And(SearchQuery.Parse("folder:"));
        var request = new SearchRequest.Find(query, new SearchRange(0, SearchRange.Limit)) { Fields = SearchFields.Attributes };
        if (await index.SearchAsync(request, SizesTimeout, cancellationToken).ConfigureAwait(false)
            is not IndexOutcome<SearchPage>.Available { Value: var page })
            return null;
        return new FolderMatches([.. page.Rows
            .Where(row => row is { Path: not null, IsDirectory: true } &&
                IsListedFolder(row.Attributes ?? FileAttributes.Directory, includeHidden))
            .Select(row => row.Path!)], page.Total);
    }

    private static bool IsListedFolder(FileAttributes attributes, bool includeHidden) =>
        (attributes & FileAttributes.Directory) != 0 &&
        (includeHidden || (attributes & (FileAttributes.Hidden | FileAttributes.System)) == 0);

    private static async Task<FolderListing> OpenFolderAsync(
        string folder, IndexClient? index, CancellationToken cancellationToken)
    {
        var watch = new FolderWatch();
        try
        {
            var contents = await ReadContentsAsync(folder, watch, index, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            contents.Entries.Sort(CompareEntries);
            cancellationToken.ThrowIfCancellationRequested();
            watch.BeginTrackingRows();
            var listing = new FolderListing(folder, contents, watch);
            if (contents.Source == ListingSource.Index)
                _ = Task.Run(() => ResolveReference(listing, cancellationToken), cancellationToken);
            return listing;
        }
        catch
        {
            await watch.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static async Task<FolderContents> ReadContentsAsync(
        string folder, FolderWatch watch, IndexClient? index, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var hasWatch = Path.IsPathFullyQualified(folder) && watch.Start(folder);
        cancellationToken.ThrowIfCancellationRequested();
        // An empty index reply can mean its stored permissions hid every child.
        if (index is not null && hasWatch &&
            await index.ReadFolderAsync(folder, IndexTimeout, cancellationToken).ConfigureAwait(false)
                is IndexOutcome<IReadOnlyList<IndexedEntry>>.Available { Value: { Count: > 0 } indexed })
            return new FolderContents(ConvertEntries(indexed, cancellationToken), ListingSource.Index);

        return ReadFilesystem(folder, watch, cancellationToken);
    }

    private static List<FolderEntry> ConvertEntries(IReadOnlyList<IndexedEntry> indexed, CancellationToken cancellationToken)
    {
        var entries = new List<FolderEntry>(indexed.Count);
        foreach (var entry in indexed)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var identity = entry.Identity is { } known ? new FileIdentity(known.Volume, known.FileId) : (FileIdentity?)null;
            entries.Add(new FolderEntry(entry.Name, entry.Attributes, entry.Size, entry.Modified, identity));
        }
        return entries;
    }

    private static FolderContents ReadFilesystem(string folder, FolderWatch watch, CancellationToken cancellationToken)
    {
        List<FolderEntry> entries = [];
        Exception? failure = null;
        try
        {
            if (!Path.IsPathFullyQualified(folder))
                throw new ArgumentException("A folder listing requires an absolute path.", nameof(folder));

            cancellationToken.ThrowIfCancellationRequested();
            if (OperatingSystem.IsWindows() && ReadWindowsListing(folder, entries, cancellationToken) is { } native)
                return native;

            var source = new FileSystemEnumerable<FolderEntry>(folder, ReadEntry, EntryOptions);
            foreach (var entry in source)
            {
                cancellationToken.ThrowIfCancellationRequested();
                entries.Add(entry);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or
            Win32Exception or InvalidDataException)
        {
            failure = error;
            watch.ReportFailure(error);
        }

        return new FolderContents(entries, ListingSource.Filesystem, failure);
    }

    private static void ResolveReference(FolderListing listing, CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsWindows() || cancellationToken.IsCancellationRequested ||
            EntryHandle.OpenParent(listing.Folder) is not EntryOpen.Opened opened)
            return;

        using var parent = opened.Entry;
        if (!cancellationToken.IsCancellationRequested && parent.ReadLocalPath() is { } location)
        {
            var reference = Identify(listing.Folder, parent, location);
            if (!cancellationToken.IsCancellationRequested)
                listing.PublishReference(reference);
        }
    }

    [SupportedOSPlatform("windows")]
    private static FolderContents? ReadWindowsListing(string folder, List<FolderEntry> entries, CancellationToken cancellationToken)
    {
        if (EntryHandle.OpenParent(folder, EntryAccess.List) is not EntryOpen.Opened opened)
            return null;

        using var parent = opened.Entry;
        if (parent.ReadLocalPath() is not { } location)
            return null;

        var reference = Identify(folder, parent, location);
        using var children = new DirectoryScan(parent, location.Volume);
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!children.MoveNext())
                return new FolderContents(entries, ListingSource.Filesystem, Identity: reference.Identity) { ResolvedPath = reference.ResolvedPath };
            var entry = children.Current;
            entries.Add(entry with
            {
                Size = entry.IsDirectory ? null : entry.Size,
                Created = EntryHandle.LastWriteTime(children.CreatedFileTime)
            });
        }
    }

    [SupportedOSPlatform("windows")]
    private static FolderReference Identify(string folder, EntryHandle parent, EntryHandle.LocalPath location)
    {
        FileIdentity? identity = parent.ReadIdentity(out var id) == 0 ? new(location.Volume, id.FileId) : null;
        return new(folder, identity) { ResolvedPath = location.Resolved };
    }

    private static FolderEntry ReadEntry(ref FileSystemEntry entry) => new(
        entry.FileName.ToString(), entry.Attributes, entry.IsDirectory ? null : entry.Length,
        entry.LastWriteTimeUtc, Created: entry.CreationTimeUtc);

    internal static int CompareEntries(FolderEntry left, FolderEntry right)
    {
        if (left.IsDirectory != right.IsDirectory)
            return left.IsDirectory ? -1 : 1;

        var folded = StringComparer.OrdinalIgnoreCase.Compare(left.Name, right.Name);
        return folded != 0 ? folded : StringComparer.Ordinal.Compare(left.Name, right.Name);
    }
}
