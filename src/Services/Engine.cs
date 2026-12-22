using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using Syno.Files;
using Syno.Index;
using Syno.SyCo.Models;

namespace Syno.SyCo.Services;

public sealed class Engine
{
    private readonly Folders _folders;
    private readonly Archives _archives = new();
    private readonly ReadSizes _readSizes;

    /// <summary>Reads the index's sizes and counts of a folder's subfolders, and with <c>writes</c> its entries' writes.</summary>
    internal delegate Task<IndexOutcome<IndexedFolderSizes>> ReadSizes(
        string folder, IReadOnlyList<string>? names, bool writes, CancellationToken cancellationToken);

    /// <param name="search">Opens a panel's branch view; without one the branch view reads the disk.</param>
    public Engine(Folders folders, FileSearch? search = null) : this(folders, folders.ReadSizesAsync, search) { }

    internal Engine(Folders folders, ReadSizes readSizes, FileSearch? search = null)
    {
        _folders = folders;
        _readSizes = readSizes;
        Search = search ?? new FileSearch(index: null);
    }

    /// <summary>The index-first search that answers a panel's branch view.</summary>
    internal FileSearch Search { get; }

    /// <summary>The folder reads of the panels, which the folder tree shares.</summary>
    internal Folders Folders => _folders;

    /// <summary>The folder below which a file of an archive is written for the Viewer or for its program; null leaves
    /// those files unreadable. The application empties it at start.</summary>
    internal string? ViewFolder { get; init; }

    /// <summary>Asks the person for an archive's password; null when the person cancels.</summary>
    internal Func<PasswordPrompt, Task<string?>>? RequestPassword { get; init; }

    /// <returns>Null when the folder is unavailable, or when the archive it lies in now asks for another password.</returns>
    internal async Task<FolderRows?> ReadFolderAsync(
        FolderLocation location, FolderRows? previous, bool changedOnDisk, CancellationToken cancellationToken) =>
        await ReadPlaceAsync(location, previous, changedOnDisk, cancellationToken).ConfigureAwait(false) is FolderRead.Listed listed
            ? listed.Rows : null;

    /// <summary>Reads the folder at <paramref name="location"/>, or the folder inside an archive that its path names,
    /// such as C:\Downloads\a.zip\docs or C:\Downloads\a.zip\b.tar\docs. A path inside the archive that
    /// <paramref name="previous"/> lies in, or in an archive around it, reads that archive's catalog again only when
    /// <paramref name="changedOnDisk"/>.</summary>
    /// <param name="unpacking">Receives how far the copy of an archive inside another has been written while it opens.</param>
    internal Task<FolderRead> ReadPlaceAsync(
        FolderLocation location, FolderRows? previous, bool changedOnDisk, CancellationToken cancellationToken,
        IProgress<ArchiveUnpacking>? unpacking = null) =>
        Task.Run(() => ReadRowsAsync(location, previous, changedOnDisk, unpacking, cancellationToken), cancellationToken);

    private async Task<FolderRead> ReadRowsAsync(FolderLocation location, FolderRows? previous, bool changedOnDisk,
        IProgress<ArchiveUnpacking>? unpacking, CancellationToken cancellationToken)
    {
        string path;
        try
        {
            if (location.BasePath is { } basePath)
                path = Path.GetFullPath(location.Path, basePath);
            else if (Path.IsPathFullyQualified(location.Path))
                path = Path.GetFullPath(location.Path);
            else
                return new FolderRead.Unavailable();
            path = Path.TrimEndingDirectorySeparator(path);
        }
        catch (Exception error) when (error is ArgumentException or IOException)
        {
            return new FolderRead.Unavailable();
        }

        if (previous?.Archive is { } shown && Enclosing(shown, path) is var (open, inner))
        {
            var opening = changedOnDisk ? await open.ReopenAsync(cancellationToken).ConfigureAwait(false) : new ArchiveOpening.Opened(open);
            return await ListArchiveAsync(open.Path, inner, opening, previous, location.Passwords, location.OpensArchive, isFresh: false,
                unpacking, cancellationToken).ConfigureAwait(false);
        }
        if (location.OpensArchive != ArchiveRequest.None)
            return await OpenArchiveAsync(path, string.Empty, location.Passwords, isFresh: false, unpacking, cancellationToken)
                .ConfigureAwait(false);

        var listing = await (changedOnDisk || location.ReadsCreated ? _folders.RefreshAsync(path, cancellationToken)
            : _folders.OpenAsync(path, cancellationToken)).ConfigureAwait(false);
        try
        {
            if (listing.Completeness != ListingCompleteness.Unavailable)
                return new FolderRead.Listed(Project(listing, SameFolder(previous, path), archive: null, cancellationToken));
        }
        catch
        {
            await listing.DisposeAsync().ConfigureAwait(false);
            throw;
        }
        await listing.DisposeAsync().ConfigureAwait(false);

        // A path below an archive file, such as one from the folder history, opens the archive.
        return FindArchive(path) is var (file, below)
            ? await OpenArchiveAsync(file, below, location.Passwords, isFresh: true, unpacking, cancellationToken).ConfigureAwait(false)
            : new FolderRead.Unavailable();
    }

    private static FolderRows? SameFolder(FolderRows? previous, string path) =>
        StringComparer.Ordinal.Equals(previous?.Listing.Folder, path) ? previous : null;

    /// <returns>The deepest of <paramref name="shown"/> and the archives around it that <paramref name="path"/> lies in,
    /// with the part of the path below it; null when the path lies in none of them.</returns>
    private static (OpenedArchive Archive, string Inner)? Enclosing(OpenedArchive shown, string path)
    {
        for (var archive = shown; archive is not null; archive = archive.Outer)
        {
            if (FolderRows.InnerPath(archive.Path, path) is { } inner)
                return (archive, inner);
        }
        return null;
    }

    private async Task<FolderRead> OpenArchiveAsync(string file, string inner, ArchivePasswords? passwords, bool isFresh,
        IProgress<ArchiveUnpacking>? unpacking, CancellationToken token) =>
        await ListArchiveAsync(file, inner, await _archives.OpenAsync(file, passwords?.For(file), token).ConfigureAwait(false), null, passwords,
            ArchiveRequest.None, isFresh, unpacking, token).ConfigureAwait(false);

    /// <summary>
    /// Lists the folder <paramref name="inner"/> of the archive that <paramref name="opening"/> opened. A path through an
    /// archive stored in it opens that archive from a copy in the view folder, one level at a time, each with its own
    /// password.
    /// </summary>
    /// <param name="isFresh">The read did not start inside an archive the panel showed, as when a saved tab or the history
    /// opens. A level or a folder that does not open then shows the nearest folder that did, and the rows say why.</param>
    /// <param name="requested">How the request named its last file: as an archive, or by its extension alone.</param>
    private async Task<FolderRead> ListArchiveAsync(string file, string inner, ArchiveOpening opening, FolderRows? previous,
        ArchivePasswords? passwords, ArchiveRequest requested, bool isFresh, IProgress<ArchiveUnpacking>? unpacking, CancellationToken token)
    {
        // The newest opened level, kept until its listing keeps it; each level keeps the one around it.
        IDisposable? kept = null;
        // The deepest archive that opened, and its folder that holds the level being opened.
        OpenedArchive? reached = null;
        var holder = string.Empty;
        try
        {
            while (true)
            {
                if (opening is not ArchiveOpening.Opened { Archive: var archive })
                {
                    var refused = Refusal(opening, file);
                    return isFresh && reached is not null && ProblemOf(refused) is { } problem
                        ? await FallBackAsync(reached, holder, problem, previous, token).ConfigureAwait(false)
                        : refused;
                }
                reached = archive;
                // A level opened or opened again here comes held; this read holds it until its listing does.
                var taken = archive.TakeOpening();
                kept?.Dispose();
                kept = taken;
                var below = inner.Trim('\\');
                // A file that the request does not name as an archive opens only by its extension, so a path written by hand
                // through a large file of another kind does not copy it out first.
                if (ViewFolder is { } viewFolder && archive.FindFileOnPath(below) is { } stored &&
                    (ArchiveNames.Opens(stored) || requested != ArchiveRequest.None && stored.Length == below.Length))
                {
                    holder = Path.GetDirectoryName(stored) ?? string.Empty;
                    file = Path.Join(archive.Path, stored);
                    inner = below.Length > stored.Length ? below[(stored.Length + 1)..] : string.Empty;
                    opening = await archive.OpenInnerAsync(stored, viewFolder, passwords?.For(file),
                        unpacking is null ? null : new UnpackingProgress(file, unpacking), token).ConfigureAwait(false);
                    continue;
                }

                var listing = await archive.ListAsync(inner, token).ConfigureAwait(false);
                try
                {
                    if (listing.Completeness != ListingCompleteness.Unavailable)
                        return new FolderRead.Listed(Project(listing, SameFolder(previous, listing.Folder), archive, token));
                }
                catch
                {
                    await listing.DisposeAsync().ConfigureAwait(false);
                    throw;
                }
                await listing.DisposeAsync().ConfigureAwait(false);
                if (listing.Failure is not DirectoryNotFoundException)
                    return new FolderRead.Unavailable(new ArchiveProblem.Unreadable(file, listing.Failure?.Message));
                var missing = new ArchiveProblem.MissingFolder(file, inner);
                return isFresh
                    ? await FallBackAsync(archive, archive.NearestFolder(inner), missing, previous, token).ConfigureAwait(false)
                    : new FolderRead.Unavailable(missing);
            }
        }
        finally
        {
            kept?.Dispose();
        }
    }

    /// <summary>Lists <paramref name="folder"/> of <paramref name="archive"/> in place of the place that did not open, with
    /// <paramref name="problem"/> as the reason.</summary>
    private static async Task<FolderRead> FallBackAsync(OpenedArchive archive, string folder, ArchiveProblem problem,
        FolderRows? previous, CancellationToken token)
    {
        var listing = await archive.ListAsync(folder, token).ConfigureAwait(false);
        try
        {
            if (listing.Completeness != ListingCompleteness.Unavailable)
                return new FolderRead.Listed(Project(listing, SameFolder(previous, listing.Folder), archive, token, problem));
        }
        catch
        {
            await listing.DisposeAsync().ConfigureAwait(false);
            throw;
        }
        await listing.DisposeAsync().ConfigureAwait(false);
        return new FolderRead.Unavailable(problem);
    }

    private static FolderRead Refusal(ArchiveOpening opening, string file) => opening switch
    {
        ArchiveOpening.NeedsPassword => new FolderRead.NeedsPassword(file, WasWrong: false),
        ArchiveOpening.WrongPassword => new FolderRead.NeedsPassword(file, WasWrong: true),
        ArchiveOpening.NotArchive => new FolderRead.NotArchive(file),
        ArchiveOpening.Failed failed => new FolderRead.Unavailable(new ArchiveProblem.Unreadable(file, failed.Error.Message)),
        ArchiveOpening.TooDeep deep => new FolderRead.Unavailable(new ArchiveProblem.TooDeep(file, deep.Limit)),
        ArchiveOpening.NoSpace space => new FolderRead.Unavailable(new ArchiveProblem.NoSpace(file, space.Needed, space.Free)),
        _ => new FolderRead.Unavailable()
    };

    /// <returns>Why a level did not open, for a fallback to say; null when the person is to be asked instead.</returns>
    private static ArchiveProblem? ProblemOf(FolderRead refused) => refused switch
    {
        FolderRead.Unavailable { Problem: { } problem } => problem,
        FolderRead.NotArchive notArchive => new ArchiveProblem.NotArchive(notArchive.File),
        _ => null
    };

    private sealed class UnpackingProgress(string archive, IProgress<ArchiveUnpacking> target) : IProgress<long>
    {
        public void Report(long bytes) => target.Report(new(archive, bytes));
    }

    /// <returns>The archive file that <paramref name="path"/> lies in, and the folder below it; null when a folder on
    /// the way exists, so the path names no archive.</returns>
    private static (string File, string Inner)? FindArchive(string path)
    {
        for (var candidate = path; candidate is not null; candidate = Path.GetDirectoryName(candidate))
        {
            if (File.Exists(candidate))
                return (candidate, FolderRows.InnerPath(candidate, path) ?? string.Empty);
            if (Directory.Exists(candidate))
                return null;
        }
        return null;
    }

    /// <summary>
    /// The subfolders of <paramref name="folder"/>: from <paramref name="archive"/> when the folder lies in it, else
    /// through <see cref="Folders.ReadSubfoldersAsync"/>, which watches no folder.
    /// </summary>
    internal Task<SubfolderNames> ReadSubfoldersAsync(string folder, OpenedArchive? archive, bool showHiddenFiles, int limit,
        string? onPath, CancellationToken cancellationToken) => Task.Run<SubfolderNames>(async () =>
    {
        if (archive is null || FolderRows.InnerPath(archive.Path, folder) is not { } inner)
        {
            var read = await _folders.ReadSubfoldersAsync(folder, showHiddenFiles, cancellationToken).ConfigureAwait(false);
            return new([.. read.Names.Where((name, index) => index < limit || IsOnPath(name, onPath))], read.Names.Count, read.Failure is null, read.Failure);
        }
        var listing = await archive.ListAsync(inner, cancellationToken).ConfigureAwait(false);
        await using (listing.ConfigureAwait(false))
            return listing.Completeness == ListingCompleteness.Unavailable ? new([], 0, false, listing.Failure)
                : CollectSubfolders(listing, showHiddenFiles, limit, onPath, cancellationToken);
    }, cancellationToken);

    private static bool IsOnPath(string name, string? onPath) => StringComparer.OrdinalIgnoreCase.Equals(name, onPath);

    private static SubfolderNames CollectSubfolders(FolderListing listing, bool showHiddenFiles, int limit, string? onPath,
        CancellationToken cancellationToken)
    {
        var names = ImmutableArray.CreateBuilder<string>(limit);
        var total = 0;
        var isComplete = listing.Completeness == ListingCompleteness.Complete;
        for (var offset = 0; ; )
        {
            cancellationToken.ThrowIfCancellationRequested();
            var page = listing.ReadPage(offset, FolderListing.PageLimit);
            foreach (var row in page.Rows.Span)
            {
                // A listing holds its folders before its files.
                if (!row.Entry.IsDirectory)
                    return new(names.ToImmutable(), total, isComplete, listing.Failure);
                if (row.IsGone || !EntryRow.IsShown(row.Entry, showHiddenFiles))
                    continue;
                if (total < limit || IsOnPath(row.Entry.Name, onPath))
                    names.Add(row.Entry.Name);
                total++;
            }
            offset += page.Rows.Length;
            if (page.Rows.Length == 0 || offset >= page.Total)
                return new(names.ToImmutable(), total, isComplete, listing.Failure);
        }
    }

    private static FolderRows Project(FolderListing listing, FolderRows? previous, OpenedArchive? archive,
        CancellationToken cancellationToken, ArchiveProblem? fallback = null)
    {
        var page = listing.ReadPage(0, FolderListing.PageLimit);
        var rows = new FolderRows(listing, page.Total) { Archive = archive, Fallback = fallback };
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var row in page.Rows.Span)
            {
                if (row.IsGone)
                    continue;
                var entry = row.Entry;
                var old = previous?.Find(entry.Name);
                // A changed entry keeps the index's values until the index answers again, so its cells do not blank.
                var item = old is not null && old.Entry == entry ? old
                    : new EntryRow(entry, listing.Folder, entry.IsDirectory && old?.Totals is { Source: FolderSizeSource.Index } indexed
                        ? indexed : null, old?.Writes);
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

    internal static Task<PanelMarks> CompareAsync(FolderSnapshot left, FolderSnapshot right, CancellationToken cancellationToken) =>
        Task.Run(() =>
        {
            var differences = FolderComparison.Compare(left.Visible.Select(row => row.Entry),
                right.Visible.Select(row => row.Entry), cancellationToken);
            return new PanelMarks(RowsFor(left.Folder, differences.Left), RowsFor(right.Folder, differences.Right),
                RowsFor(left.Folder, differences.LeftSame), RowsFor(right.Folder, differences.RightSame));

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

        var left = Path.Join(first.Folder, first.Name);
        if (hasMarks && marks.MoveNext())
            return new CompareTargets.Pair(left, Path.Join(marks.Current.Folder, marks.Current.Name));
        if (other is null)
            return new CompareTargets.First(left);

        if (hasMarks && MarkedFiles(other, cancellationToken).FirstOrDefault() is { } marked)
            return new CompareTargets.Pair(left, Path.Join(marked.Folder, marked.Name));

        // The other panel's file of the same name exists only where that panel shows one folder.
        if (other is not FolderSnapshot otherFolder)
            return new CompareTargets.First(left);
        var right = Path.Join(otherFolder.Folder.Listing.Folder, first.Name);
        var identity = (active as FolderSnapshot)?.Folder.Listing.Reference.Identity;
        if (string.Equals(left, right, StringComparison.Ordinal) ||
            identity is not null && identity == otherFolder.Folder.Listing.Reference.Identity)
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

    /// <summary>
    /// One request to the index for the folder of <paramref name="rows"/>: the folder sizes and counts, and the writes
    /// when <paramref name="needs"/> holds them. <paramref name="names"/> limits it to those entries; null asks for the
    /// whole folder, and that answer also counts the shown entries it leaves without a value.
    /// </summary>
    /// <remarks>The index holds no archive, so the rows of an archive folder get no values, and none is missing.</remarks>
    internal Task<SizeAnswer> ReadSizesAsync(FolderRows rows, IReadOnlyList<string>? names, ColumnNeeds needs,
        bool showHiddenFiles, CancellationToken cancellationToken) =>
        Task.Run(async () =>
        {
            if (rows.Archive is not null)
                return SizeAnswer.None;
            var writes = (needs & ColumnNeeds.Writes) != 0;
            var reply = await _readSizes(rows.Listing.Folder, names, writes, cancellationToken).ConfigureAwait(false);
            if (reply is not IndexOutcome<IndexedFolderSizes>.Available { Value: var sizes })
            {
                var failure = ((IndexOutcome<IndexedFolderSizes>.Failed)reply).Failure;
                return new SizeAnswer([], IsAnswered: false,
                    names is null ? FindGap(rows, needs, showHiddenFiles, answered: null, failure, cancellationToken) : null);
            }
            var changes = MatchSizes(rows, sizes.Entries, writes, cancellationToken);
            var gap = names is null ? FindGap(rows, needs, showHiddenFiles, changes, failure: null, cancellationToken) : null;
            return new SizeAnswer(changes, IsAnswered: true,
                gap is not null && sizes.MetadataPending ? gap with { IsPending = true } : gap);
        }, cancellationToken);

    /// <summary>
    /// Counts the shown entries that keep no value in a shown column the index fills. A folder lacks counts when the
    /// answer and every earlier value leave them unknown, and lacks writes when the answer leaves it out. A file the
    /// answer leaves out has no writes, because the request asks for every file written in the last hour.
    /// </summary>
    /// <param name="answered">The entries the index answered for; null when it gave no answer.</param>
    /// <returns>Null when no entry lacks a value, or no shown column needs the index.</returns>
    private static IndexGap? FindGap(FolderRows rows, ColumnNeeds needs, bool showHiddenFiles, List<SizeChange>? answered,
        IndexFailure? failure, CancellationToken cancellationToken)
    {
        var counts = (needs & ColumnNeeds.Counts) != 0;
        var writes = (needs & ColumnNeeds.Writes) != 0;
        if (!counts && !writes)
            return null;

        HashSet<EntryRow>? present = null;
        HashSet<EntryRow>? counted = null;
        if (answered is not null)
        {
            present = new(answered.Count);
            counted = [];
            foreach (var change in answered)
            {
                present.Add(change.Row);
                if (change.Totals?.Files is not null)
                    counted.Add(change.Row);
            }
        }
        var missing = 0;
        foreach (var row in showHiddenFiles ? rows.Entries : rows.OrdinaryEntries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var lacks = row.Entry.IsDirectory
                ? (counts && row.Totals?.Files is null && counted?.Contains(row) != true) ||
                  (writes && present?.Contains(row) != true)
                : writes && present is null;
            if (lacks)
                missing++;
        }
        return missing == 0 ? null : new IndexGap(missing, failure, IsPending: false);
    }

    internal async IAsyncEnumerable<MeasuredFolder> MeasureSizesAsync(FolderView view, IReadOnlyList<object> targets,
        bool showHiddenFiles, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        if (view.Folder.Archive is not null)
            yield break;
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

    /// <param name="writes">The request asked for writes, so each file in the answer was written in the last hour, and a
    /// folder in it that carries no writes had none.</param>
    private static List<SizeChange> MatchSizes(
        FolderRows rows, IReadOnlyList<IndexedFolderSize> entries, bool writes, CancellationToken cancellationToken)
    {
        var matched = new List<SizeChange>(entries.Count);
        Dictionary<EntryRow, SizeChange?>? folded = null;
        foreach (var entry in entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var totals = entry is { Bytes: null, Files: null, Folders: null } ? null
                : new FolderTotals(entry.Bytes, entry.Files, entry.Folders, FolderSizeSource.Index);
            if (totals is null && !writes)
                continue;

            if (rows.Find(entry.Name) is { } row)
            {
                // A file's size is the listing's, so a file takes only its writes.
                if (row.Entry.IsDirectory)
                    matched.Add(new SizeChange(row, totals, entry.Writes));
                else if (writes)
                    matched.Add(new SizeChange(row, Totals: null, entry.Writes));
            }
            else if (rows.FoldedNames.TryGetValue(entry.Name, out row) && row is not null)
            {
                folded ??= [];
                if (!folded.TryAdd(row, new SizeChange(row, totals, entry.Writes)))
                    folded[row] = null;
            }
        }
        if (folded is not null)
        {
            var exact = matched.Select(change => change.Row).ToHashSet();
            foreach (var (row, change) in folded)
            {
                if (change is { } unique && !exact.Contains(row))
                    matched.Add(unique);
            }
        }
        return matched;
    }
}
