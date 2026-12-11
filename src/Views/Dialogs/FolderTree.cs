using Kit.Controls;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Syno.SyCo.Services;
using Syno.SyCo.ViewModels;

namespace Syno.SyCo.Views;

internal sealed partial class Dialogs
{
    /// <summary>
    /// Shows the folder tree of a drive, opened to <paramref name="folder"/>, as Total Commander's Alt+F10 does.
    /// Closing the dialog cancels every read the tree started.
    /// </summary>
    /// <returns>The folder the person chose; null when the person cancels.</returns>
    internal async Task<string?> ChooseFolderAsync(FolderTree tree, string folder)
    {
        var view = new FolderTreeView(tree);
        var dialog = new Dialog
        {
            Title = Strings.Caption(CommandId.FolderTree),
            Glyph = Segoe.FolderOpen,
            Content = view,
            PrimaryButtonText = Strings.Get("buttons", "open"),
            PrimaryGlyph = Segoe.FolderOpen,
            PrimaryToolTip = Strings.Get("folder_tree", "open_tip"),
            IsPrimaryButtonEnabled = false,
        };
        AutomationProperties.SetAutomationId(dialog, "FolderTreeDialog");
        string? chosen = null;
        view.SelectionChanged += () => dialog.IsPrimaryButtonEnabled = view.SelectedPath is not null;
        view.Chosen += path =>
        {
            chosen = path;
            dialog.Hide();
        };
        dialog.Opened += (_, _) => _ = Work.ObserveAsync(view.ShowAsync(folder));
        try
        {
            var result = await ShowAsync(dialog);
            return chosen ?? (result == ContentDialogResult.Primary ? view.SelectedPath : null);
        }
        finally
        {
            tree.Close();
        }
    }
}
