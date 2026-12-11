using Syno.Files;
using Syno.SyCo.ViewModels;

namespace Syno.SyCo.Views;

public sealed partial class MainWindow
{
    /// <summary>Shows the folder tree of the active panel's drive or share, and opens the chosen folder in the active panel.</summary>
    private async Task ShowFolderTreeAsync()
    {
        var commander = _model.Commander;
        var tab = commander.ActiveTab;
        if (_isClosing || !tab.HasFolder || Path.GetPathRoot(tab.Path) is not { Length: > 0 } root)
            return;
        var tree = new FolderTree(new Folders(_index), root, commander.ShowHiddenFiles);
        if (await _dialogs.ChooseFolderAsync(tree, tab.Path) is { } folder && !_isClosing)
            await commander.ActiveTab.NavigateAsync(folder);
    }
}
