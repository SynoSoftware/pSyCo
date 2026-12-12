using Syno.SyCo.Models;
using Syno.SyCo.Services.Storage;

namespace Syno.SyCo.ViewModels;

/// <summary>
/// Save tabs to file and Load tabs from file, for both sides at once, as Total Commander's tab menu offers them for
/// project work. Loading replaces the tabs or adds to them, and only after the whole file has been read; a file that
/// cannot be read changes no tab.
/// </summary>
/// <param name="pickFile">Asks where to save (true) or which file to load; null when the person cancels.</param>
internal sealed class TabFile(Commander commander, Func<string, Task> showNotice, Func<bool, Task<string?>> pickFile)
{
    private bool _isBusy;

    internal async Task SaveAsync()
    {
        if (_isBusy)
            return;
        _isBusy = true;
        try
        {
            if (await pickFile(true) is not { } path)
                return;
            var tabs = commander.CaptureTabs();
            var error = await Task.Run<Exception?>(() =>
            {
                try
                {
                    TabSetFile.Write(path, tabs);
                    return null;
                }
                catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
                {
                    return failure;
                }
            });
            if (error is not null)
                await showNotice(Strings.Format("tabs", "save_failed", Path.GetFileName(path), error.Message));
        }
        finally
        {
            _isBusy = false;
        }
    }

    /// <param name="keepCurrent">
    /// Adds the file's tabs after each side's tabs, as Total Commander's "Load tabs from file, keep current"; false
    /// replaces them.
    /// </param>
    internal async Task LoadAsync(bool keepCurrent)
    {
        if (_isBusy)
            return;
        _isBusy = true;
        try
        {
            if (await pickFile(false) is not { } path)
                return;
            var read = await Task.Run(() => TabSetFile.Read(path));
            var name = Path.GetFileName(path);
            switch (read)
            {
                case TabSetRead.Loaded loaded:
                    var full = 0;
                    if (keepCurrent)
                        full = commander.AddTabs(loaded.Tabs);
                    else
                        commander.ReplaceTabs(loaded.Tabs);
                    if (loaded.LeftOut > 0)
                        await showNotice(Strings.FormatCount("tabs", "load_left_out", loaded.LeftOut, name));
                    if (full > 0)
                        await showNotice(Strings.FormatCount("tabs", "add_left_out", full, name, ViewState.InactiveTabLimit));
                    break;
                case TabSetRead.Unreadable unreadable:
                    await showNotice(Strings.Format("tabs", "load_failed", name, unreadable.Reason));
                    break;
                case TabSetRead.TooLarge:
                    await showNotice(Strings.Format("tabs", "load_too_large", name));
                    break;
                default:
                    await showNotice(Strings.Format("tabs", "load_no_tabs", name));
                    break;
            }
        }
        finally
        {
            _isBusy = false;
        }
    }
}
