using Kit.Controls;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Syno.SyCo.Models;

namespace Syno.SyCo.Views;

internal sealed partial class Dialogs
{
    /// <summary>Asks for the name a folder tab shows; an empty name shows the folder's name. Null when the person cancels.</summary>
    internal async Task<string?> EditTabNameAsync(string folder, string? name)
    {
        var folderName = Path.GetFileName(Path.TrimEndingDirectorySeparator(folder)) is { Length: > 0 } last ? last : folder;
        var box = new TextBox
        {
            Header = Strings.Get("tabs", "name"), Text = name ?? string.Empty, PlaceholderText = folderName,
            MaxLength = ViewState.TabNameLimit, AccessKey = Strings.Get("tabs", "name_key"), IsSpellCheckEnabled = false,
        };
        AutomationProperties.SetAutomationId(box, "TabName");
        var dialog = new Dialog
        {
            Title = Strings.Caption(CommandId.RenameTab),
            Glyph = CommandIcons.Rename,
            Content = Lines(PathFact(folder), box),
            PrimaryButtonText = Strings.Caption(CommandId.Rename),
            PrimaryGlyph = CommandIcons.Rename,
            PrimaryToolTip = Strings.Get("tabs", "rename_tip"),
        };
        AutomationProperties.SetAutomationId(dialog, "RenameTabDialog");
        box.Loaded += (_, _) => box.SelectAll();
        return await ShowAsync(dialog) == ContentDialogResult.Primary ? box.Text : null;
    }
}
