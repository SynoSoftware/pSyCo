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
            Title = $"Save changes to {names}?",
            Glyph = Segoe.Save,
            PrimaryButtonText = "Save",
            PrimaryGlyph = Segoe.Save,
            PrimaryToolTip = "Save the changes to the files, then close",
            SecondaryButtonText = "Don’t save",
            SecondaryGlyph = Segoe.X,
            SecondaryToolTip = "Close and lose the changes",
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
            Title = $"{Path.GetFileName(path)} changed on disk",
            Glyph = Segoe.TriangleAlert,
            Content = Lines(Fact(path),
                Sentence("Another program changed the file after Compare read it, so it wasn’t saved. Your changes are kept.")),
            PrimaryButtonText = "Save as",
            PrimaryGlyph = Segoe.Save,
            PrimaryToolTip = "Save the changes to another file",
            Unasked = true,
        };
        AutomationProperties.SetAutomationId(dialog, "CompareChangedOnDiskDialog");
        return await ShowAsync(dialog) == ContentDialogResult.Primary;
    }
}
