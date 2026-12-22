using Kit.Controls;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace Syno.SyCo.Views;

internal sealed partial class Dialogs
{
    /// <summary>
    /// Asks whether to save the changed files of a Compare window that closes. The person asked to close, not to
    /// save, so Cancel is the default.
    /// </summary>
    /// <param name="names">The changed files' names, such as "a.txt and b.txt".</param>
    internal async Task<SaveChoice> AskSaveChangesAsync(string names)
    {
        var dialog = new Dialog
        {
            Title = Strings.Format("dialogs", "save_changes", names),
            Glyph = Segoe.Save,
            PrimaryButtonText = Strings.Get("buttons", "save"),
            PrimaryGlyph = Segoe.Save,
            PrimaryToolTip = Strings.Get("dialogs", "save_changes_tip"),
            SecondaryButtonText = Strings.Get("buttons", "dont_save"),
            SecondaryGlyph = Segoe.X,
            SecondaryToolTip = Strings.Get("dialogs", "dont_save_tip"),
            Unasked = true,
        };
        AutomationProperties.SetAutomationId(dialog, "CompareSaveDialog");
        return await ShowAsync(dialog) switch
        {
            ContentDialogResult.Primary => SaveChoice.Save,
            ContentDialogResult.Secondary => SaveChoice.DontSave,
            _ => SaveChoice.Cancel
        };
    }

    /// <summary>
    /// Says that another program changed a file after Compare read it, so a save would replace that program's
    /// text, and offers to save the changes to another file. The edits stay either way.
    /// </summary>
    internal async Task<bool> AskSaveChangedFileAsync(string path)
    {
        var dialog = new Dialog
        {
            Title = Strings.Format("dialogs", "changed_on_disk", Path.GetFileName(path)),
            Glyph = Segoe.TriangleAlert,
            Content = Lines(PathFact(path), Sentence(Strings.Get("dialogs", "changed_on_disk_detail"))),
            PrimaryButtonText = Strings.Get("buttons", "save_as"),
            PrimaryGlyph = Segoe.Save,
            PrimaryToolTip = Strings.Get("dialogs", "save_as_tip"),
            Unasked = true,
        };
        AutomationProperties.SetAutomationId(dialog, "CompareChangedOnDiskDialog");
        return await ShowAsync(dialog) == ContentDialogResult.Primary;
    }
}
