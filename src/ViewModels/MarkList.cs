using Syno.SyCo.Services.Desktop;
using Syno.SyCo.Services.Storage;

namespace Syno.SyCo.ViewModels;

/// <summary>
/// Save selection to file, Load selection from file and Load selection from clipboard, as Total Commander's Mark menu
/// offers them for a list of names that comes from elsewhere. A list that cannot be read changes no mark, and a panel
/// that shows another folder or other results by the time the list is read is left as it is.
/// </summary>
/// <param name="pickFile">Asks where to save (true) or which file to load; null when the person cancels.</param>
internal sealed class MarkList(Commander commander, Func<string, Task> showNotice, Func<bool, Task<string?>> pickFile,
    Func<Task<ClipboardTextRead>> readClipboard)
{
    private bool _isBusy;

    internal async Task SaveAsync()
    {
        if (_isBusy)
            return;
        _isBusy = true;
        try
        {
            var lines = commander.ActiveTab.ListMarks();
            if (lines.Length == 0 || await pickFile(true) is not { } path)
                return;
            var error = await Task.Run<Exception?>(() =>
            {
                try
                {
                    MarkListFile.Write(path, lines);
                    return null;
                }
                catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
                {
                    return failure;
                }
            });
            var name = Path.GetFileName(path);
            await showNotice(error is not null ? Strings.Format("mark_list", "save_failed", name, error.Message)
                : Strings.FormatCount("mark_list", "saved", lines.Length, name));
        }
        finally
        {
            _isBusy = false;
        }
    }

    internal async Task LoadFileAsync()
    {
        if (_isBusy)
            return;
        _isBusy = true;
        try
        {
            if (await pickFile(false) is not { } path)
                return;
            var name = Path.GetFileName(path);
            await LoadAsync(() => MarkListFile.Read(path), read => read switch
            {
                MarkListRead.Unreadable unreadable => Strings.Format("mark_list", "file_unreadable", name, unreadable.Reason),
                MarkListRead.TooLarge => Strings.Format("mark_list", "file_too_large", name, MarkListFile.MaxLines),
                MarkListRead.NotText => Strings.Format("mark_list", "file_not_text", name),
                _ => Strings.Format("mark_list", "file_no_names", name),
            });
        }
        finally
        {
            _isBusy = false;
        }
    }

    internal async Task LoadClipboardAsync()
    {
        if (_isBusy)
            return;
        _isBusy = true;
        try
        {
            var clipboard = await readClipboard();
            if (clipboard is not ClipboardTextRead.Found found)
            {
                await showNotice(clipboard is ClipboardTextRead.Busy ? Strings.Get("shell", "clipboard_busy")
                    : Strings.Get("mark_list", "clipboard_no_text"));
                return;
            }
            await LoadAsync(() => MarkListFile.Parse(found.Text), read => read switch
            {
                MarkListRead.TooLarge => Strings.Format("mark_list", "clipboard_too_large", MarkListFile.MaxLines),
                _ => Strings.Get("mark_list", "clipboard_no_names"),
            });
        }
        finally
        {
            _isBusy = false;
        }
    }

    /// <param name="describe">Why a list that gave no lines changed no mark.</param>
    private async Task LoadAsync(Func<MarkListRead> read, Func<MarkListRead, string> describe)
    {
        var tab = commander.ActiveTab;
        var folder = tab.Path;
        var search = tab.Search;
        var (outcome, keys) = await Task.Run(() =>
        {
            var result = read();
            return (result, result is MarkListRead.Loaded loaded ? Tab.ListKeys(loaded.Lines, folder, search is not null) : null);
        });
        if (keys is not null)
            tab.MarkListed(keys, folder, search);
        else
            await showNotice(describe(outcome));
    }
}
