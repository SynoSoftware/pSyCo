using System.Collections;
using System.Collections.Immutable;
using System.ComponentModel;
using Syno.Files;

namespace Syno.SyCo.Models;

internal readonly record struct FolderLocation(string Path, string? BasePath = null);
internal sealed record PanelSnapshot(FolderView View, bool ShowHidden, IReadOnlyList<object> Marks, EntryRow? Focus,
    RowFilter? Filter = null)
{
    internal FolderRows Folder => View.Folder;

    /// <summary>The folder's rows that the hidden-files setting shows, including those a filter hides.</summary>
    internal IReadOnlyList<EntryRow> Visible => View.Rows(ShowHidden);

    /// <summary>Whether the panel shows the row, so an operation never acts on an entry a filter hides.</summary>
    internal bool Contains(EntryRow row) => View.Contains(row, ShowHidden) && Filter?.Shows(row) != false;

    internal IEnumerable<FolderEntry> SelectedEntries(CancellationToken token)
    {
        IReadOnlyList<object> targets = Marks.Count != 0 ? Marks : Focus is { } focus ? [focus] : [];
        foreach (var target in targets)
        {
            token.ThrowIfCancellationRequested();
            if (target is EntryRow row && Contains(row))
                yield return row.Entry;
        }
    }

    /// <summary>The full paths of <see cref="SelectedEntries"/>, for the acts that name entries by path.</summary>
    internal ImmutableArray<string> SelectedPaths(CancellationToken token)
    {
        var folder = Folder.Listing.Folder;
        var paths = ImmutableArray.CreateBuilder<string>();
        foreach (var entry in SelectedEntries(token))
            paths.Add(Path.Join(folder, entry.Name));
        return paths.DrainToImmutable();
    }
}
internal sealed record PanelMarks(IReadOnlyList<EntryRow> Left, IReadOnlyList<EntryRow> Right);

/// <summary>What hides entries of a panel's folder. A panel has one at most: a new filter replaces the one before.</summary>
internal abstract record RowFilter
{
    private RowFilter() { }

    internal abstract bool Shows(EntryRow row);

    /// <summary>Shows only the entries with these names: the marked ones, or the differences of a comparison.</summary>
    internal sealed record Names(IReadOnlySet<string> Shown) : RowFilter
    {
        internal override bool Shows(EntryRow row) => Shown.Contains(row.Name);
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

    public ValueTask DisposeAsync() => Listing.DisposeAsync();
}

internal sealed record FolderTotals(ulong? Bytes, ulong? Files, ulong? Folders, FolderSizeSource Source);

internal readonly record struct SizeChange(EntryRow Row, FolderTotals Totals);
internal readonly record struct MeasuredFolder(EntryRow Row, FolderMeasurement Measurement);

public class EntryRow : INotifyPropertyChanged
{
    private FolderTotals? _totals;

    internal EntryRow(FolderEntry entry, string folder, FolderTotals? totals = null)
    {
        Entry = entry;
        Folder = folder;
        _totals = totals;
    }

    internal FolderEntry Entry { get; }

    /// <summary>
    /// The folder that lists the entry. With the name it identifies the row, so a panel's table
    /// sees another folder as a different list even where both hold an entry of the same name.
    /// </summary>
    internal string Folder { get; }
    internal FolderTotals? Totals => Volatile.Read(ref _totals);
    internal bool HasIndexedSize => Totals is { Bytes: not null, Source: FolderSizeSource.Index };
    internal bool IsHiddenOrSystem => (Entry.Attributes & (FileAttributes.Hidden | FileAttributes.System)) != 0;
    internal bool IsVisible(bool showHiddenFiles) => showHiddenFiles || !IsHiddenOrSystem;
    public string Name => Entry.Name;
    public string Extension => Entry.IsDirectory ? string.Empty : Path.GetExtension(Name).TrimStart('.');
    public ulong? Size => Entry.Size is long bytes ? (ulong)bytes : Totals?.Bytes;
    public DateTimeOffset? Modified => Entry.Modified;
    public string SizeText => Entry.Size is long bytes ? bytes.ToString("N0") : Totals switch
    {
        { Bytes: ulong size, Source: FolderSizeSource.PartialDisk } => $"≥{size:N0}",
        { Bytes: ulong size } => size.ToString("N0"),
        _ => Entry.IsDirectory ? "Folder" : string.Empty
    };
    public string ModifiedText => Modified?.ToLocalTime().ToString("g") ?? string.Empty;
    public string AttributesText => AttributeLetters.Of(Entry.Attributes);

    /// <summary>The folder below the searched folder that holds a search result; empty for a folder's own entry.</summary>
    public virtual string Location => string.Empty;

    // A list row's accessible name is its item's text, so a screen reader reads the name.
    public override string ToString() => Name;

    public event PropertyChangedEventHandler? PropertyChanged;

    internal bool ApplySize(FolderTotals totals)
    {
        var previous = Totals;
        var updated = previous is null ? totals : new FolderTotals(
            totals.Bytes ?? previous.Bytes, totals.Files ?? previous.Files, totals.Folders ?? previous.Folders,
            totals.Bytes is null ? previous.Source : totals.Source);
        if (updated == previous)
            return false;

        Volatile.Write(ref _totals, updated);
        var sizeChanged = updated.Bytes != previous?.Bytes;
        if (sizeChanged || (updated.Source == FolderSizeSource.PartialDisk) != (previous?.Source == FolderSizeSource.PartialDisk))
            PropertyChanged?.Invoke(this, new(nameof(SizeText)));
        return sizeChanged;
    }
}
