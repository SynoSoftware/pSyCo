using Syno.SyCo.Services.Desktop;

namespace Syno.SyCo.ViewModels;

/// <summary>
/// The Windows shell's own windows for the active panel: Properties and File Explorer. Without a
/// selection each shows the panel's folder.
/// </summary>
internal sealed class PanelShell(Commander commander, Func<string, Task> showNotice)
{
    internal async Task ShowPropertiesAsync()
    {
        if (await CaptureAsync() is not [var path, ..])
            return;
        if (ShellOpen.Describe(await ShellItem.ShowPropertiesAsync(path), NameOf(path)) is { } failure)
            await showNotice(failure);
    }

    internal async Task ShowInExplorerAsync()
    {
        var paths = await CaptureAsync();
        if (paths.Count == 0)
            return;
        if (await ShellItem.ShowInExplorerAsync(paths) is { } failed &&
            ShellOpen.Describe(failed.Error, NameOf(failed.Path)) is { } failure)
            await showNotice(failure);
    }

    // A drive root has no file name, so its path names it.
    private static string NameOf(string path) => Path.GetFileName(path) is { Length: > 0 } name ? name : path;

    private async Task<IReadOnlyList<string>> CaptureAsync()
    {
        var tab = commander.ActiveTab;
        if (!tab.HasFolder)
            return [];
        var folder = tab.Path;
        var selected = tab.CaptureSelection() is { } snapshot
            ? await Task.Run(() => snapshot.SelectedPaths(CancellationToken.None)) : [];
        return selected.IsEmpty ? [folder] : selected;
    }
}
