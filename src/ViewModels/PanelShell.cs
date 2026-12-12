using Syno.SyCo.Services.Desktop;

namespace Syno.SyCo.ViewModels;

/// <summary>
/// The Windows shell's own windows and programs for the active panel: Properties, File Explorer
/// the editor and Open with. Without a selection Properties and Show in File Explorer show the panel's folder.
/// </summary>
/// <param name="editor">Reads the full path of the program Edit opens files in; empty for the Edit command of the file's type.</param>
/// <param name="viewer">Reads the full path of the external viewer; empty when the person chose none.</param>
internal sealed class PanelShell(Commander commander, Func<string, Task> showNotice, Func<string> editor, Func<string> viewer)
{
    /// <summary>Shows one Properties sheet for the selected entries, or the folder's without a selection.</summary>
    internal async Task ShowPropertiesAsync() => await ShowPropertiesAsync(await CaptureAsync());

    internal async Task ShowFolderPropertiesAsync()
    {
        var tab = commander.ActiveTab;
        if (tab.HasFolder)
            await ShowPropertiesAsync([tab.Path]);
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

    /// <summary>Opens the panel's folder itself in File Explorer.</summary>
    internal async Task OpenFolderInExplorerAsync()
    {
        var tab = commander.ActiveTab;
        if (!tab.HasFolder)
            return;
        var folder = tab.Path;
        if (ShellOpen.Describe(await ShellOpen.ExploreAsync(folder), NameOf(folder)) is { } failure)
            await showNotice(failure);
    }

    /// <summary>Opens the file under the cursor in an editor.</summary>
    internal async Task EditAsync()
    {
        if (commander.ActiveTab.Current is { Entry.IsDirectory: false } row)
            await EditAsync(Path.Join(row.Folder, row.Name));
    }

    /// <summary>Shows Windows' Open with dialog for the file under the cursor.</summary>
    internal async Task OpenWithAsync()
    {
        if (commander.ActiveTab.Current is not { Entry.IsDirectory: false } row)
            return;
        var file = Path.Join(row.Folder, row.Name);
        if (ShellOpen.Describe(await ShellOpen.OpenWithAsync(file, row.Folder), row.Name) is { } failure)
            await showNotice(failure);
    }

    /// <summary>Opens the file under the cursor in the external viewer, as Total Commander's Alt+F3 does.</summary>
    internal async Task ViewExternallyAsync()
    {
        if (commander.ActiveTab.Current is not { Entry.IsDirectory: false } row)
            return;
        if (viewer() is not { Length: > 0 } program)
        {
            await showNotice(Strings.Get("panel", "no_viewer"));
            return;
        }
        if (ShellOpen.DescribeProgram(await ShellOpen.StartAsync(program, Path.Join(row.Folder, row.Name), row.Folder), program)
            is { } failure)
            await showNotice(failure);
    }

    /// <summary>Opens <paramref name="file"/>, a full path, in an editor.</summary>
    internal async Task EditAsync(string file)
    {
        var folder = Path.GetDirectoryName(file)!;
        var failure = editor() is { Length: > 0 } program
            ? ShellOpen.DescribeProgram(await ShellOpen.StartAsync(program, file, folder), program)
            : ShellOpen.Describe(await ShellOpen.EditAsync(file, folder), Path.GetFileName(file));
        if (failure is not null)
            await showNotice(failure);
    }

    /// <summary>Shows one Properties sheet for the entries at <paramref name="paths"/>.</summary>
    internal async Task ShowPropertiesAsync(IReadOnlyList<string> paths)
    {
        if (paths.Count == 0)
            return;
        if (await ShellItem.ShowPropertiesAsync(paths) is { } failed &&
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
