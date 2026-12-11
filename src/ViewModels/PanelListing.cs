using Syno.Index;
using Syno.SyCo.Models;
using Syno.SyCo.Services.Desktop;

namespace Syno.SyCo.ViewModels;

/// <summary>Where Save listing writes, and in which format.</summary>
internal readonly record struct ListingFile(string Path, SearchExportFormat Format);

/// <summary>
/// The active panel's listing as text with the panel's columns: the marked entries, or every listed
/// entry when none is marked. It is the Search page's export format, so a saved listing and an
/// exported search open alike in a spreadsheet.
/// </summary>
internal sealed class PanelListing(Commander commander, Func<string, Task> showNotice,
    Func<string, Task<ListingFile?>> pickFile)
{
    private static readonly SearchExportColumn[] Columns =
        [SearchExportColumn.Extension, SearchExportColumn.Size, SearchExportColumn.DateModified];

    private bool _isSaving;

    /// <summary>Puts the listing on the clipboard as tab-separated text, one entry to a line.</summary>
    internal async Task CopyAsync()
    {
        if (await CaptureAsync() is not { Rows.Length: > 0 } listing)
            return;
        var text = await Task.Run(() =>
        {
            using var output = new MemoryStream();
            Write(output, SearchExportFormat.Tsv, listing);
            output.Position = 0;
            // The reader drops the writer's byte-order mark, which has no place in clipboard text.
            using var reader = new StreamReader(output);
            return reader.ReadToEnd();
        });
        if (ShellItem.DescribeClipboard(await ShellItem.CopyTextAsync(text)) is { } failure)
            await showNotice(failure);
    }

    /// <summary>Asks for a file, then writes the listing to it in the format its extension names.</summary>
    internal async Task SaveAsync()
    {
        if (_isSaving)
            return;
        _isSaving = true;
        try
        {
            if (await CaptureAsync() is not { Rows.Length: > 0 } listing ||
                await pickFile(Path.GetFileName(listing.Folder) is { Length: > 0 } name ? name : "Listing") is not { } file)
                return;

            var error = await Task.Run<Exception?>(() =>
            {
                try
                {
                    using var output = new FileStream(file.Path, FileMode.Create, FileAccess.Write, FileShare.None);
                    Write(output, file.Format, listing);
                    return null;
                }
                catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
                {
                    return failure;
                }
            });
            var saved = Path.GetFileName(file.Path);
            await showNotice(error is not null ? $"Couldn’t write {saved}: {error.Message}"
                : listing.Rows.Length == 1 ? $"Saved 1 entry to {saved}." : $"Saved {listing.Rows.Length:N0} entries to {saved}.");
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
        return tab.CaptureSelection() is { } snapshot ? await Task.Run(() => new CapturedRows(folder, Rows(snapshot))) : null;
    }

    private static EntryRow[] Rows(PanelSnapshot snapshot)
    {
        var marked = snapshot.Marks.OfType<EntryRow>().Where(snapshot.Contains).ToArray();
        return marked.Length != 0 ? marked : [.. snapshot.Visible];
    }

    private static void Write(Stream output, SearchExportFormat format, CapturedRows listing)
    {
        using var writer = new SearchExportWriter(output, format, Columns);
        foreach (var row in listing.Rows)
            writer.Write(new SearchRow(Path.Join(row.Folder, row.Name), row.Entry.IsDirectory, row.Size, row.Modified,
                row.Entry.Attributes, Identity: null));
    }

    /// <param name="Folder">The panel's folder, which names the saved file.</param>
    private sealed record CapturedRows(string Folder, EntryRow[] Rows);
}
