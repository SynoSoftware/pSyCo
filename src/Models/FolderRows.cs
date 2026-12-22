using System.Collections;
using System.Collections.Immutable;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using Syno.Files;
using Syno.Index;

namespace Syno.SyCo.Models;

internal readonly record struct FolderLocation(string Path, string? BasePath = null)
{
    /// <summary>Whether the path names an archive file to open as a folder, as Enter or Ctrl+PgDn on it asks.</summary>
    internal ArchiveRequest OpensArchive { get; init; }

    /// <summary>The passwords the person gave for the archives the path goes through. They are never saved.</summary>
    internal ArchivePasswords? Passwords { get; init; }

    /// <summary>
    /// The panel shows Date created, so the folder is read from the disk: the index holds the dates only when its owner
    /// turned them on, and a listing from it would leave the column empty.
    /// </summary>
    internal bool ReadsCreated { get; init; }
}

/// <summary>The passwords given on the way to one place. An archive inside another can have a password of its own.</summary>
/// <param name="Latest">Tried on an archive that none was given for, because the levels often share one.</param>
internal sealed record ArchivePasswords(ImmutableDictionary<string, string> Given, string Latest)
{
    internal static ArchivePasswords Add(ArchivePasswords? passwords, string archive, string password) =>
        new((passwords?.Given ?? ImmutableDictionary.Create<string, string>(StringComparer.OrdinalIgnoreCase))
            .SetItem(archive, password), password);

    internal string For(string archive) => Given.GetValueOrDefault(archive, Latest);
}

/// <summary>The result of reading a place a panel shows: a folder, or a folder inside an archive.</summary>
internal abstract record FolderRead
{
    private FolderRead() { }

    internal sealed record Listed(FolderRows Rows) : FolderRead;

    /// <param name="Problem">Why an archive gave no listing; null for a folder, or when Windows gave no reason.</param>
    internal sealed record Unavailable(ArchiveProblem? Problem = null) : FolderRead;

    /// <summary>The file is not an archive that pSyCo reads, whatever its extension says.</summary>
    internal sealed record NotArchive(string File) : FolderRead;

    /// <summary>The archive holds encrypted entries; <paramref name="WasWrong"/> when the given password did not open it.</summary>
    internal sealed record NeedsPassword(string Archive, bool WasWrong) : FolderRead;
}

/// <summary>Why the archive file <paramref name="Archive"/> gave no listing.</summary>
internal abstract record ArchiveProblem(string Archive)
{
    /// <param name="Detail">The library's message, which the window shows after its own sentence.</param>
    internal sealed record Unreadable(string Archive, string? Detail) : ArchiveProblem(Archive);

    /// <param name="Folder">The folder inside the archive that the request named.</param>
    internal sealed record MissingFolder(string Archive, string Folder) : ArchiveProblem(Archive);

    /// <summary>A file inside an archive that a path went through is not an archive that pSyCo reads.</summary>
    internal sealed record NotArchive(string Archive) : ArchiveProblem(Archive);

    /// <summary>The archive lies inside <paramref name="Limit"/> archives already, the most that one opens inside another.</summary>
    internal sealed record TooDeep(string Archive, int Limit) : ArchiveProblem(Archive);

    /// <summary>The copy of an archive inside another needs <paramref name="Needed"/> bytes; its drive has <paramref name="Free"/>.</summary>
    internal sealed record NoSpace(string Archive, long Needed, long Free) : ArchiveProblem(Archive);
}

/// <summary>How far the copy of an archive inside another has been written while it opens.</summary>
/// <param name="Archive">The inner archive's path as the person sees it, such as C:\a.zip\b.tar.</param>
internal readonly record struct ArchiveUnpacking(string Archive, long Bytes);

/// <summary>The question for the password of <paramref name="Archive"/>; <paramref name="WasWrong"/> after a wrong one.</summary>
internal sealed record PasswordPrompt(string Archive, bool WasWrong);

/// <summary>
/// The rows a panel shows and the ones a command acts on, captured when the command starts. Each row names the
/// folder that holds it, so a command builds an entry's path from the row, never from the panel's folder.
/// </summary>
internal abstract record PanelSnapshot(bool ShowHidden, IReadOnlyList<object> Marks, EntryRow? Focus, PanelFilter Filter)
{
    /// <summary>The rows that the hidden-files setting shows, including those a filter hides.</summary>
    internal abstract IReadOnlyList<EntryRow> Visible { get; }

    /// <summary>Whether the panel shows the row, so an operation never acts on an entry a filter hides.</summary>
    internal bool Contains(EntryRow row) => Lists(row) && Filter.Shows(row);

    private protected abstract bool Lists(EntryRow row);

    /// <summary>The marked rows, or the cursor's row when nothing is marked.</summary>
    internal IEnumerable<EntryRow> SelectedRows(CancellationToken token)
    {
        IReadOnlyList<object> targets = Marks.Count != 0 ? Marks : Focus is { } focus ? [focus] : [];
        foreach (var target in targets)
        {
            token.ThrowIfCancellationRequested();
            if (target is EntryRow row && Contains(row))
                yield return row;
        }
    }

    /// <summary>The full paths of <see cref="SelectedRows"/>, for the acts that name entries by path.</summary>
    internal ImmutableArray<string> SelectedPaths(CancellationToken token)
    {
        var paths = ImmutableArray.CreateBuilder<string>();
        foreach (var row in SelectedRows(token))
            paths.Add(Path.Join(row.Folder, row.Name));
        return paths.DrainToImmutable();
    }
}

/// <summary>A panel that shows its folder: every row lies in <see cref="Folder"/>.</summary>
internal sealed record FolderSnapshot(FolderView View, bool ShowHidden, IReadOnlyList<object> Marks, EntryRow? Focus,
    PanelFilter Filter = default) : PanelSnapshot(ShowHidden, Marks, Focus, Filter)
{
    internal FolderRows Folder => View.Folder;
    internal override IReadOnlyList<EntryRow> Visible => View.Rows(ShowHidden);
    private protected override bool Lists(EntryRow row) => View.Contains(row, ShowHidden);
}

/// <summary>
/// A panel that shows entries from below its folder, such as Find in folder's results or the branch view. The rows
/// lie in many folders, so no operation takes them as entries of one folder.
/// </summary>
/// <param name="Shown">The rows the panel listed when the command started, as the hidden-files setting shows them.</param>
internal sealed record ResultSnapshot(IReadOnlyList<EntryRow> Shown, bool ShowHidden, IReadOnlyList<object> Marks,
    EntryRow? Focus, PanelFilter Filter = default) : PanelSnapshot(ShowHidden, Marks, Focus, Filter)
{
    // Built on first use, off the window's thread where the command reads the selection there.
    private readonly Lazy<HashSet<EntryRow>> _members = new(() => new HashSet<EntryRow>(Shown));

    internal override IReadOnlyList<EntryRow> Visible => Shown;
    private protected override bool Lists(EntryRow row) => _members.Value.Contains(row);
}
/// <summary>A comparison's result: the rows to mark on each side, and the rows equal to their counterpart.</summary>
internal sealed record PanelMarks(IReadOnlyList<EntryRow> Left, IReadOnlyList<EntryRow> Right,
    IReadOnlyList<EntryRow> LeftSame, IReadOnlyList<EntryRow> RightSame);

/// <summary>
/// What hides entries of a panel: the filter by mask, which stays when the folder changes, and one temporary filter
/// shown on top of it. The mask applies only while the panel shows its folder, not search results.
/// </summary>
internal readonly record struct PanelFilter(NameMask? Mask, RowFilter? Temporary)
{
    internal bool Shows(EntryRow row) =>
        (Mask is null || Mask.Includes(row.Name, row.Entry.IsDirectory)) && Temporary?.Shows(row) != false;
}

/// <summary>
/// A temporary filter, which ends when the folder changes. A panel has one at most: a new filter replaces the one before.
/// </summary>
internal abstract record RowFilter
{
    private RowFilter() { }

    internal abstract bool Shows(EntryRow row);

    /// <summary>
    /// Show only selected: shows only the entries that were marked when it started. An entry unmarked since then
    /// stays, as in Total Commander, so a mark taken off by mistake can be put back.
    /// </summary>
    internal sealed record Marked(IReadOnlySet<string> Shown) : RowFilter
    {
        internal override bool Shows(EntryRow row) => Shown.Contains(row.Name);
    }

    /// <summary>Hide equal entries: hides the files a comparison found equal to their counterpart in the other panel.</summary>
    internal sealed record Equal(IReadOnlySet<string> Hidden) : RowFilter
    {
        internal override bool Shows(EntryRow row) => !Hidden.Contains(row.Name);
    }

    /// <summary>The quick filter: shows only the entries whose names contain the text, without regard to case.</summary>
    internal sealed record Text(string Value) : RowFilter
    {
        internal override bool Shows(EntryRow row) => row.Name.Contains(Value, StringComparison.OrdinalIgnoreCase);

        /// <summary>Whether every name this filter shows is also shown by <paramref name="wider"/>.</summary>
        internal bool Narrows(Text wider) => Value.Contains(wider.Value, StringComparison.OrdinalIgnoreCase);
    }
}

internal abstract record CompareTargets
{
    private CompareTargets() { }

    internal sealed record Pair(string Left, string Right) : CompareTargets;
    internal sealed record First(string Path) : CompareTargets;
    internal sealed record None : CompareTargets;
}

internal sealed class FolderView(FolderRows folder, HashSet<EntryRow>? taken = null,
    IReadOnlyList<EntryRow>? entries = null, IReadOnlyList<EntryRow>? ordinary = null)
{
    internal FolderRows Folder { get; } = folder;
    internal IReadOnlyList<EntryRow> Rows(bool showHidden) => showHidden
        ? entries ?? Folder.Entries : ordinary ?? Folder.OrdinaryEntries;

    internal bool Contains(EntryRow row, bool showHidden) => row.IsVisible(showHidden) &&
        ReferenceEquals(Folder.Find(row.Name), row) && taken?.Contains(row) != true;

    internal static FolderView Exclude(FolderRows folder, IEnumerable<FolderEntry> entries, CancellationToken token)
    {
        HashSet<EntryRow> excluded = [];
        List<int> all = [];
        List<int> ordinary = [];
        var sameRows = ReferenceEquals(folder.Entries, folder.OrdinaryEntries);
        foreach (var entry in entries)
        {
            token.ThrowIfCancellationRequested();
            if (folder.ByName.TryGetValue(entry.Name, out var position) &&
                (entry.Identity is null || position.Row.Entry.Identity is null || position.Row.Entry.Identity == entry.Identity) &&
                excluded.Add(position.Row))
            {
                all.Add(position.All);
                if (!sameRows && position.Ordinary >= 0)
                    ordinary.Add(position.Ordinary);
            }
        }
        if (excluded.Count == 0)
            return new(folder);

        all.Sort();
        var rows = new RemainingRows(folder.Entries, all);
        if (sameRows)
            return new(folder, excluded, rows, rows);
        if (ordinary.Count == 0)
            return new(folder, excluded, rows);

        ordinary.Sort();
        return new(folder, excluded, rows, new RemainingRows(folder.OrdinaryEntries, ordinary));
    }

    private sealed class RemainingRows(IReadOnlyList<EntryRow> rows, List<int> excluded) : IReadOnlyList<EntryRow>
    {
        public int Count => rows.Count - excluded.Count;

        public EntryRow this[int index]
        {
            get
            {
                ArgumentOutOfRangeException.ThrowIfNegative(index);
                ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(index, Count);
                var low = 0;
                var high = excluded.Count;
                // Each excluded position shifts the following rows left by one.
                while (low < high)
                {
                    var middle = low + (high - low) / 2;
                    if (excluded[middle] - middle <= index)
                        low = middle + 1;
                    else
                        high = middle;
                }
                return rows[index + low];
            }
        }

        public IEnumerator<EntryRow> GetEnumerator()
        {
            var next = 0;
            for (var index = 0; index < rows.Count; index++)
            {
                if (next < excluded.Count && excluded[next] == index)
                    next++;
                else
                    yield return rows[index];
            }
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }
}

internal sealed class FolderRows : IAsyncDisposable
{
    private readonly List<EntryRow> _entries;
    private List<EntryRow>? _ordinary;

    internal FolderRows(FolderListing listing, int count)
    {
        Listing = listing;
        _entries = new List<EntryRow>(count);
        Entries = _entries.AsReadOnly();
        OrdinaryEntries = Entries;
    }

    internal FolderListing Listing { get; }

    /// <summary>The archive the rows lie in; null for a folder on disk. Inside an archive the rows are read only.</summary>
    internal OpenedArchive? Archive { get; init; }

    /// <summary>The rows' folder inside <see cref="Archive"/>, such as "" for its root or "docs\2024".</summary>
    internal string ArchiveFolder => Archive is { } archive ? InnerPath(archive.Path, Listing.Folder) ?? string.Empty : string.Empty;

    /// <summary>Why the rows show the nearest folder that opened instead of the deeper place inside an archive that the
    /// read asked for; null when they show that place.</summary>
    internal ArchiveProblem? Fallback { get; init; }
    internal IReadOnlyList<EntryRow> Entries { get; }
    internal IReadOnlyList<EntryRow> OrdinaryEntries { get; private set; }
    internal Dictionary<string, Position> ByName { get; } = new(StringComparer.Ordinal);
    internal Dictionary<string, EntryRow?> FoldedNames { get; } = new(StringComparer.OrdinalIgnoreCase);
    internal List<string> ChangedDirectories { get; } = [];

    internal EntryRow? Find(string name) => ByName.TryGetValue(name, out var position) ? position.Row : null;

    internal void Add(EntryRow row)
    {
        var hidden = row.IsHiddenOrSystem;
        var ordinaryIndex = hidden ? -1 : _ordinary?.Count ?? _entries.Count;
        ByName.TryAdd(row.Name, new(row, _entries.Count, ordinaryIndex));
        if (!hidden)
            _ordinary?.Add(row);
        else if (_ordinary is null)
        {
            _ordinary = new List<EntryRow>(_entries);
            OrdinaryEntries = _ordinary.AsReadOnly();
        }
        _entries.Add(row);
    }

    internal readonly record struct Position(EntryRow Row, int All, int Ordinary);

    /// <returns>The part of <paramref name="path"/> below the archive file <paramref name="archive"/>, such as "" for the
    /// archive itself or "docs\2024"; null when the path does not lie in the archive.</returns>
    internal static string? InnerPath(string archive, string path)
    {
        if (!path.StartsWith(archive, StringComparison.OrdinalIgnoreCase))
            return null;
        if (path.Length == archive.Length)
            return string.Empty;
        return path[archive.Length] == '\\' ? path[(archive.Length + 1)..].TrimEnd('\\') : null;
    }

    public ValueTask DisposeAsync() => Listing.DisposeAsync();
}

internal sealed record FolderTotals(ulong? Bytes, ulong? Files, ulong? Folders, FolderSizeSource Source);

/// <summary>An entry the index answered for.</summary>
/// <param name="Totals">A folder's size and counts; null for a file, or a folder the index has none for.</param>
/// <param name="Writes">The entry's writes of the last hour; null for none, or when the request did not ask.</param>
internal readonly record struct SizeChange(EntryRow Row, FolderTotals? Totals, SearchWrites? Writes);

/// <summary>The index's answer for a panel's folder.</summary>
/// <param name="IsAnswered">Whether the index answered; without an answer every value stays as it was.</param>
/// <param name="Gap">For a request of the whole folder, the shown entries the answer left without a value; null
/// when none, or when the request named entries.</param>
internal sealed record SizeAnswer(List<SizeChange> Changes, bool IsAnswered, IndexGap? Gap)
{
    internal static readonly SizeAnswer None = new([], IsAnswered: false, Gap: null);
}

/// <summary>How many shown entries have no value in the shown columns that the index fills, and why.</summary>
/// <param name="Failure">Why the index gave no answer; null when it answered and left the entries out.</param>
/// <param name="IsPending">The index answered, but has not read every size and count of the drive yet.</param>
internal sealed record IndexGap(int Entries, IndexFailure? Failure, bool IsPending);

internal readonly record struct MeasuredFolder(EntryRow Row, FolderMeasurement Measurement);

public class EntryRow : INotifyPropertyChanged
{
    private FolderTotals? _totals;
    // Boxed, so the table's sort reads it whole off the window's thread, as it reads the totals.
    private StrongBox<SearchWrites>? _writes;

    internal EntryRow(FolderEntry entry, string folder, FolderTotals? totals = null, SearchWrites? writes = null)
    {
        Entry = entry;
        Folder = folder;
        _totals = totals;
        _writes = writes is { } known ? new StrongBox<SearchWrites>(known) : null;
    }

    internal FolderEntry Entry { get; }

    /// <summary>
    /// The folder that lists the entry. With the name it identifies the row, so a panel's table
    /// sees another folder as a different list even where both hold an entry of the same name.
    /// </summary>
    internal string Folder { get; }
    internal FolderTotals? Totals => Volatile.Read(ref _totals);
    internal bool HasIndexedSize => Totals is { Bytes: not null, Source: FolderSizeSource.Index };
    internal bool IsHiddenOrSystem => !IsShown(Entry, showHiddenFiles: false);
    internal bool IsVisible(bool showHiddenFiles) => IsShown(Entry, showHiddenFiles);

    /// <summary>Whether a panel shows the entry: hidden and system entries only when it shows hidden files.</summary>
    internal static bool IsShown(FolderEntry entry, bool showHiddenFiles) =>
        showHiddenFiles || (entry.Attributes & (FileAttributes.Hidden | FileAttributes.System)) == 0;
    public string Name => Entry.Name;
    public string Extension => Entry.IsDirectory ? string.Empty : Path.GetExtension(Name).TrimStart('.');

    /// <summary>Read by the Name cell when it shows the row, so a listing computes no type for rows off screen.</summary>
    public FileType FileType => FileType.Of(Name, Entry.IsDirectory, Entry.IsLink);
    public ulong? Size => Entry.Size is long bytes ? (ulong)bytes : Totals?.Bytes;
    public DateTimeOffset? Modified => Entry.Modified;
    public string SizeText => Entry.Size is long bytes ? ListFormats.Size((ulong)bytes) : Totals switch
    {
        { Bytes: ulong size, Source: FolderSizeSource.PartialDisk } => $"≥{ListFormats.Size(size)}",
        { Bytes: ulong size } => ListFormats.Size(size),
        _ => Entry.IsDirectory ? Strings.Get("columns", "folder_size") : string.Empty
    };
    public string ModifiedText => Modified is { } modified ? ListFormats.Date(modified) : string.Empty;
    public DateTimeOffset? Created => Entry.Created;
    public string CreatedText => Created is { } created ? ListFormats.Date(created) : string.Empty;
    public string AttributesText => AttributeLetters.Of(Entry.Attributes);

    /// <summary>The writes of the last hour, from the index; null for none, or while the index has not said.</summary>
    internal SearchWrites? Writes => Volatile.Read(ref _writes)?.Value;

    /// <summary>A folder's count, from the index or a measurement; empty for a file, and while it is unknown.</summary>
    public string FilesText => CountText(Totals?.Files);
    public string FoldersText => CountText(Totals?.Folders);
    public string WritesText => Writes is { } writes ? writes.Count.ToString("N0") : string.Empty;

    public string WrittenText => Writes is { } writes ? ListFormats.Written(writes) : string.Empty;

    private string CountText(ulong? count) => count is not { } value ? string.Empty
        : Totals?.Source == FolderSizeSource.PartialDisk ? $"≥{value:N0}" : value.ToString("N0");

    /// <summary>The folder below the searched folder that holds a search result; empty for a folder's own entry.</summary>
    public virtual string Location => string.Empty;

    /// <summary>The number of the group of copies that holds a result of Find duplicates, from 1; 0 for every other row.</summary>
    public virtual int GroupOrder => 0;

    // A list row's accessible name is its item's text, so a screen reader reads the name.
    public override string ToString() => Name;

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>Tells the row's cells that <see cref="ListFormats"/> changed; an empty name updates every cell.</summary>
    internal void PublishFormats() => PropertyChanged?.Invoke(this, new(string.Empty));

    /// <summary>Tells the Size cell that the language changed; the panel calls it on its rows.</summary>
    internal void RefreshText() => PropertyChanged?.Invoke(this, new(nameof(SizeText)));

    /// <returns>Whether the size changed.</returns>
    /// <param name="countsChanged">Whether the count of files or folders changed.</param>
    internal bool ApplySize(FolderTotals totals, out bool countsChanged)
    {
        var previous = Totals;
        var updated = previous is null ? totals : new FolderTotals(
            totals.Bytes ?? previous.Bytes, totals.Files ?? previous.Files, totals.Folders ?? previous.Folders,
            totals.Bytes is null ? previous.Source : totals.Source);
        countsChanged = false;
        if (updated == previous)
            return false;

        Volatile.Write(ref _totals, updated);
        var sizeChanged = updated.Bytes != previous?.Bytes;
        var partialChanged = (updated.Source == FolderSizeSource.PartialDisk) != (previous?.Source == FolderSizeSource.PartialDisk);
        if (sizeChanged || partialChanged)
            PropertyChanged?.Invoke(this, new(nameof(SizeText)));
        if (updated.Files != previous?.Files || partialChanged)
            PropertyChanged?.Invoke(this, new(nameof(FilesText)));
        if (updated.Folders != previous?.Folders || partialChanged)
            PropertyChanged?.Invoke(this, new(nameof(FoldersText)));
        countsChanged = updated.Files != previous?.Files || updated.Folders != previous?.Folders;
        return sizeChanged;
    }

    /// <summary>Takes the writes of the last hour the index gave; null or a count of 0 is none.</summary>
    /// <returns>Whether the writes changed.</returns>
    internal bool ApplyWrites(SearchWrites? writes)
    {
        if (writes is { Count: 0 })
            writes = null;
        if (Nullable.Equals(writes, Writes))
            return false;

        Volatile.Write(ref _writes, writes is { } known ? new StrongBox<SearchWrites>(known) : null);
        PropertyChanged?.Invoke(this, new(nameof(WritesText)));
        PropertyChanged?.Invoke(this, new(nameof(WrittenText)));
        return true;
    }
}
