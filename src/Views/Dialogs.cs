using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Syno.Files;
using Syno.SynapseCommander.ViewModels;

namespace Syno.SynapseCommander.Views;

internal sealed class Dialogs(FrameworkElement host)
{
    private readonly SemaphoreSlim _turn = new(1, 1);
    private ContentDialog? _active;
    private bool _closed;

    internal bool IsOpen => _active is not null;

    internal async Task<string?> EditNameAsync(EntryNamePrompt prompt)
    {
        var source = prompt.Source;
        var original = source?.Name ?? string.Empty;
        var renaming = source is not null;
        var name = new TextBox { Header = "Name", Text = original };
        AutomationProperties.SetAutomationId(name, renaming ? "RenameName" : "FolderName");
        var issue = new InfoBar
        {
            Severity = InfoBarSeverity.Error,
            IsClosable = false,
            Message = "Enter a valid name. Windows device names and \\ / : * ? \" < > | aren’t allowed.",
        };
        var fields = new StackPanel { Spacing = 8 };
        fields.Children.Add(new TextBlock { Text = prompt.Parent, TextWrapping = TextWrapping.Wrap });
        fields.Children.Add(name);
        fields.Children.Add(issue);
        var dialog = new ContentDialog
        {
            Title = renaming ? "Rename" : "New folder",
            Content = fields,
            PrimaryButtonText = renaming ? "Rename" : "Create",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            IsPrimaryButtonEnabled = false,
        };
        AutomationProperties.SetAutomationId(dialog, renaming ? "RenameDialog" : "NewFolderDialog");
        dialog.Opened += (_, _) =>
        {
            name.Focus(FocusState.Programmatic);
            var dot = source is { IsDirectory: false } ? original.LastIndexOf('.') : -1;
            name.Select(0, dot > 0 ? dot : original.Length);
        };
        name.TextChanged += (_, _) =>
        {
            var valid = EntryEdits.IsValidName(name.Text);
            dialog.IsPrimaryButtonEnabled = valid && name.Text != original;
            issue.IsOpen = !valid && name.Text.Length > 0;
        };
        return await ShowAsync(dialog) == ContentDialogResult.Primary ? name.Text : null;
    }

    internal async Task<ContentDialogResult> ShowAsync(ContentDialog dialog)
    {
        await _turn.WaitAsync();
        try
        {
            if (_closed || host.XamlRoot is not { } root)
                return ContentDialogResult.None;

            dialog.XamlRoot = root;
            dialog.RequestedTheme = host.ActualTheme;
            _active = dialog;
            return await dialog.ShowAsync();
        }
        finally
        {
            _active = null;
            _turn.Release();
        }
    }

    internal void Close()
    {
        _closed = true;
        _active?.Hide();
    }
}
