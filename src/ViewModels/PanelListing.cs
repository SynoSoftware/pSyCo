using Syno.Index;
using Syno.SyCo.Models;
using Syno.SyCo.Services.Desktop;

namespace Syno.SyCo.ViewModels;

/// <summary>Where Save listing writes, and in which format.</summary>
internal readonly record struct ListingFile(string Path, SearchExportFormat Format);

/// <summary>
/// The active panel's marked entries, or the entry under the cursor when none is marked, as text with the columns the
/// panel shows, in its order. It is the Search page's export format, with its fixed English headers and the name last,
/// so a saved listing and an exported search open alike in a spreadsheet.
/// </summary>
internal sealed class PanelListing(Commander commander, Func<string, Task> showNotice,
    Func<string, Task<ListingFile?>> pickFile)
{
    /// <summary>
    /// The panel's columns that a listing can write, by their table ids, in the order and with the visibility that
    /// <c>FolderPanel.xaml</c> declares; a saved layout changes both. The name is always written, last.
    /// </summary>
    private static readonly (string Id, SearchExportColumn Column, bool IsShown)[] Declared =
    [
        (nameof(EntryColumn.Extension), SearchExportColumn.Extension, true),
        (nameof(EntryColumn.Size), SearchExportColumn.Size, true),
        (nameof(EntryColumn.Modified), SearchExportColumn.DateModified, true),
        (nameof(EntryColumn.Created), SearchExportColumn.DateCreated, false),
        ("Attributes", SearchExportColumn.Attributes, false),
        (nameof(EntryColumn.Files), SearchExportColumn.Files, false),
        (nameof(EntryColumn.Folders), SearchExportColumn.Folders, false),
        (nameof(EntryColumn.Writes), SearchExportColumn.Writes, false),
        (nameof(EntryColumn.Written), SearchExportColumn.Written, false)
    ];

    private bool _isSaving;

    /// <summary>
    /// The columns a panel with <paramref name="layout"/> shows, in its order. As in the panel's table, the ids the
    /// layout orders come first and the others follow in declared order.
    /// </summary>
    internal static SearchExportColumn[] ColumnsOf(PanelColumns? layout)
    {
        var ordered = new List<(string Id, SearchExportColumn Column, bool IsShown)>(Declared.Length);
        foreach (var id in layout?.Order ?? [])
        {
            var index = Array.FindIndex(Declared, column => column.Id == id);
            if (index >= 0 && !ordered.Contains(Declared[index]))
                ordered.Add(Declared[index]);
        }
        foreach (var column in Declared)
        {
            if (!ordered.Contains(column))
                ordered.Add(column);
        }
        return [.. ordered.Where(column => layout?.Shown.TryGetValue(column.Id, out var shown) == true ? shown : column.IsShown)
            .Select(column => column.Column)];
    }

    /// <summary>Puts the entries on the clipboard as tab-separated text, one entry to a line, by name or by full path.</summary>
    internal async Task CopyAsync(bool fullPaths)
    {
        if (await CaptureAsync() is not { Rows.Length: > 0 } listing)
            return;
        var text = await Task.Run(() => Text(listing.Rows, listing.Columns, fullPaths));
        if (ShellItem.DescribeClipboard(await ShellItem.CopyTextAsync(text)) is { } failure)
            await showNotice(failure);
    }

    /// <summary>The clipboard text of <see cref="CopyAsync"/>: a header line, then one line for each row.</summary>
    internal static string Text(IReadOnlyList<EntryRow> rows, IReadOnlyList<SearchExportColumn> columns, bool fullPaths)
    {
        using var output = new MemoryStream();
        Write(output, SearchExportFormat.Tsv, rows, columns, fullPaths);
        output.Position = 0;
        // The reader drops the writer's byte-order mark, which has no place in clipboard text.
        using var reader = new StreamReader(output);
        return reader.ReadToEnd();
    }

    /// <summary>Asks for a file, then writes the entries with their full paths in the format its extension names.</summary>
    internal async Task SaveAsync()
    {
        if (_isSaving)
            return;
        _isSaving = true;
        try
        {
            if (await CaptureAsync() is not { Rows.Length: > 0 } listing ||
                await pickFile(Path.GetFileName(listing.Folder) is { Length: > 0 } name ? name : Strings.Get("panel", "listing_file")) is not { } file)
                return;

            var error = await Task.Run<Exception?>(() =>
            {
                try
                {
                    using var output = new FileStream(file.Path, FileMode.Create, FileAccess.Write, FileShare.None);
                    Write(output, file.Format, listing.Rows, listing.Columns, fullPaths: true);
                    return null;
                }
                catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
                {
                    return failure;
                }
            });
            var saved = Path.GetFileName(file.Path);
            await showNotice(error is not null ? Strings.Format("panel", "listing_failed", saved, error.Message)
                : Strings.FormatCount("panel", "listing_saved", listing.Rows.Length, saved));
        }
        finally
        {
            _isSaving = false;
        }
    }

    private async Task<CapturedRows?> CaptureAsync()
    {
        var tab = commander.ActiveTab;
        var folder = tab.Path;
        var columns = ColumnsOf(tab.Columns);
        return tab.CaptureSelection() is { } snapshot
            ? await Task.Run(() => new CapturedRows(folder, [.. snapshot.SelectedRows(CancellationToken.None)], columns))
            : null;
    }

    /// <remarks>Each row names its own folder, so results of Find in folder and Branch view get their own paths. A count
    /// measured only in part is written as its known least, as the size is.</remarks>
    private static void Write(Stream output, SearchExportFormat format, IReadOnlyList<EntryRow> rows,
        IReadOnlyList<SearchExportColumn> columns, bool fullPaths)
    {
        using var writer = new SearchExportWriter(output, format, columns);
        foreach (var row in rows)
            writer.Write(new SearchRow(fullPaths ? Path.Join(row.Folder, row.Name) : row.Name, row.Entry.IsDirectory,
                row.Size, row.Modified, row.Entry.Attributes, Identity: null)
            {
                Details = new SearchDetails(row.Created, Count(row.Totals?.Files), Count(row.Totals?.Folders), row.Writes)
            });
    }

    private static uint? Count(ulong? count) => count is { } value ? (uint)Math.Min(value, uint.MaxValue) : null;

    /// <param name="Folder">The panel's folder, which names the saved file.</param>
    private sealed record CapturedRows(string Folder, EntryRow[] Rows, SearchExportColumn[] Columns);
}
