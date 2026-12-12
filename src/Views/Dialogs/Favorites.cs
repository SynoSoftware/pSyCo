using System.Collections.Immutable;
using Kit.Controls;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Syno.SyCo.Models;
using Syno.SyCo.ViewModels;

namespace Syno.SyCo.Views;

internal sealed partial class Dialogs
{
    /// <summary>Shows the favorites to edit. A new favorite starts with <paramref name="folder"/>.</summary>
    /// <returns>The favorites with every change; null when the person cancels.</returns>
    internal async Task<ImmutableArray<FavoriteNode>?> EditFavoritesAsync(ImmutableArray<FavoriteNode> favorites, string? folder)
    {
        var draft = new FavoritesDraft(favorites);
        var editor = new FavoritesEditor(draft, folder);
        var dialog = new Dialog
        {
            Title = Strings.Get("favorites", "edit_title"),
            Glyph = Segoe.Star,
            Content = editor,
            PrimaryButtonText = Strings.Get("buttons", "save"),
            PrimaryGlyph = Segoe.Check,
            PrimaryToolTip = Strings.Get("favorites", "save_tip"),
        };
        AutomationProperties.SetAutomationId(dialog, "EditFavoritesDialog");
        dialog.Opened += (_, _) => editor.Start();
        draft.Changed += Check;
        Check();
        return await ShowAsync(dialog) == ContentDialogResult.Primary ? draft.ToTree() : null;

        void Check()
        {
            var incomplete = draft.Incomplete;
            dialog.IsPrimaryButtonEnabled = incomplete is null;
            dialog.Footer = incomplete is not null ? new DialogFooter.Detail(Describe(incomplete))
                : draft.CanAdd ? null : new DialogFooter.Detail(Strings.Format("favorites", "full", FavoriteTree.NodeLimit));
        }
    }

    private static string Describe(FavoriteItem incomplete) => incomplete switch
    {
        { IsGroup: true } => Strings.Get("favorites", "group_needs_title"),
        { Title.Length: 0, Folder.Length: > 0 } => Strings.Format("favorites", "needs_title", incomplete.Folder),
        { Title.Length: 0 } => Strings.Get("favorites", "needs_folder"),
        _ => Strings.Format("favorites", "needs_full_path", incomplete.Title)
    };
}
