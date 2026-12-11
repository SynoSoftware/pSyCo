using Syno.Files;
using Syno.Index;
using Syno.SyCo.Models;

namespace Syno.SyCo.ViewModels;

/// <summary>
/// The results as a list the inspector follows. Each result is a row of its own folder, so the inspector reads the
/// entry at its own path. The inspector's row is made again only when the index gives the entry other facts, so a
/// live read with the same facts starts no new read.
/// </summary>
public sealed partial class Search
{
    private (SearchRow Entry, EntryRow Row)? _inspected;
    private ResultRow[] _markedRows = [];
    private IReadOnlyList<object> _marks = [];

    EntryRow? IInspectorSource.Current
    {
        get
        {
            if (_current?.Entry is not { Path: { } path } entry)
                return null;
            if (_inspected?.Entry != entry)
                _inspected = (entry, RowOf(path, entry));
            return _inspected!.Value.Row;
        }
    }

    IReadOnlyList<object> IInspectorSource.Marks => _marks;

    bool IInspectorSource.IsInArchive => false;

    string IInspectorSource.DescribeMarks(IReadOnlyList<object> marks) =>
        DescribeTotals(SelectionFacts.Measure([.. marks.OfType<ResultRow>()]));

    /// <summary>Gives the inspector a new list when the selected rows or their facts changed since
    /// <paramref name="previous"/>, so it counts them again, and tells it the cursor may have moved.</summary>
    private void PublishMarks(SelectionFacts previous)
    {
        if (_selected.Length < 2)
        {
            _markedRows = [];
            _marks = [];
        }
        else if (!ReferenceEquals(_markedRows, _selected) || _selection != previous)
        {
            _markedRows = _selected;
            _marks = Array.AsReadOnly(_selected);
        }
        Raise(nameof(IInspectorSource.Current));
        Raise(nameof(IInspectorSource.Marks));
    }

    /// <summary>A result as a panel's row: its name in its own folder, and a folder's size from the index.</summary>
    private static EntryRow RowOf(string path, SearchRow entry)
    {
        var attributes = entry.Attributes ?? FileAttributes.Normal;
        if (entry.IsDirectory)
            attributes |= FileAttributes.Directory;
        var totals = entry.IsDirectory && entry.Bytes is not null
            ? new FolderTotals(entry.Bytes, entry.Details?.Files, entry.Details?.Folders, FolderSizeSource.Index)
            : null;
        var size = entry.IsDirectory ? null : (long?)entry.Bytes;
        return new EntryRow(new FolderEntry(ResultRow.NameOf(path), attributes, size, entry.Modified),
            Path.GetDirectoryName(path) ?? string.Empty, totals);
    }

    /// <returns>What several selected rows hold, with the parts not known yet counted apart:
    /// "12 files, 4.2 MiB, 1 size unknown · 2 folders · 3 not read yet".</returns>
    private static string DescribeTotals(SelectionFacts facts)
    {
        List<string> parts = [];
        if (SizeOf(facts.Files, facts.UnknownSizes, facts.Bytes) is { } size)
            parts.Add($"{Counted(facts.Files, "file")}, {size}");
        var folders = facts.Count - facts.Unread - facts.Gone - facts.Files;
        if (folders > 0)
            parts.Add(Counted(folders, "folder"));
        if (facts.Unread > 0)
            parts.Add($"{facts.Unread:N0} not read yet");
        if (facts.Gone > 0)
            parts.Add($"{facts.Gone:N0} gone");
        return string.Join(" · ", parts);
    }

    private static string Counted(int count, string noun) => count == 1 ? $"1 {noun}" : $"{count:N0} {noun}s";
}
