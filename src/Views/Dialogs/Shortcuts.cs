using Kit.Controls;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Syno.SyCo.ViewModels;

namespace Syno.SyCo.Views;

internal sealed partial class Dialogs
{
    /// <summary>Asks for the folder of the shortcuts, and whether shortcuts that are already there are replaced.</summary>
    internal async Task<ShortcutOptions?> EditShortcutsAsync(ShortcutPrompt prompt)
    {
        const int ShownNames = 10;
        var destination = new TextBox
        {
            Header = Strings.Get("transfer", "to"), AccessKey = Strings.Get("transfer", "to_key"), Text = prompt.Destination,
            IsSpellCheckEnabled = false,
        };
        AutomationProperties.SetAutomationId(destination, "ShortcutDestination");
        var issue = new FieldIssue();
        var replace = new CheckBox { Content = Strings.Get("links", "replace"), AccessKey = Strings.Get("links", "replace_key") };
        ToolTipService.SetToolTip(replace, Strings.Get("links", "replace_tip"));
        AutomationProperties.SetAutomationId(replace, "ShortcutReplace");

        var names = prompt.Targets.Take(ShownNames).Select(static target => Path.GetFileName(target));
        var content = prompt.Targets.Length == 1
            ? Lines(PathFact(prompt.Targets[0]), destination, issue.Line, replace)
            : Lines(Fact(string.Join(", ", names) + (prompt.Targets.Length > ShownNames ? "…" : string.Empty)), destination,
                issue.Line, replace);
        var dialog = new Dialog
        {
            Title = prompt.Targets is [var only] ? Strings.Format("links", "title_named", Path.GetFileName(only))
                : Strings.Format("links", "title_many", prompt.Targets.Length),
            Glyph = Segoe.Link,
            Content = content,
            PrimaryButtonText = Strings.Get("buttons", "create"),
            PrimaryGlyph = Segoe.Link,
            PrimaryToolTip = Strings.Get("links", "create_tip"),
        };
        AutomationProperties.SetAutomationId(dialog, "ShortcutDialog");
        destination.Loaded += (_, _) => destination.SelectAll();
        destination.TextChanged += (_, _) =>
        {
            issue.Show(null);
            Check();
        };
        dialog.PrimaryButtonClick += (_, args) =>
        {
            if (prompt.Resolve(destination.Text) is not null)
                return;
            args.Cancel = true;
            issue.Show(Strings.Get("dialogs", "invalid_path"));
        };
        Check();
        return await ShowAsync(dialog) == ContentDialogResult.Primary && prompt.Resolve(destination.Text) is { } folder
            ? new ShortcutOptions(folder, replace.IsChecked == true) : null;

        void Check()
        {
            var named = !string.IsNullOrWhiteSpace(destination.Text);
            dialog.IsPrimaryButtonEnabled = named;
            dialog.Footer = named ? null : new DialogFooter.Detail(Strings.Get("links", "enter_folder"));
        }
    }
}
