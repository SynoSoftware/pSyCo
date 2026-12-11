using System.Collections.Immutable;
using Kit.Controls;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Syno.Files;
using Syno.SyCo.Models;
using Syno.SyCo.ViewModels;

namespace Syno.SyCo.Views;

/// <summary>
/// The window's one entry point for dialogs. It shows one at a time, and every dialog is the shared
/// <see cref="Dialog"/>, which owns focus, Enter, Escape and the button row.
/// </summary>
internal sealed partial class Dialogs(FrameworkElement host)
{
    private readonly SemaphoreSlim _turn = new(1, 1);
    private ContentDialog? _active;
    private bool _closed;
    private string _mask = "*";
    private string _findText = string.Empty;

    static Dialogs()
    {
        Dialog.CancelText = "Cancel";
        Dialog.CancelToolTip = "Close and change nothing";
    }

    internal bool IsOpen => _active is not null;

    internal async Task<string?> EditNameAsync(EntryNamePrompt prompt)
    {
        var source = prompt.Source;
        var original = source?.Name ?? string.Empty;
        var (title, glyph, action, tip, automation) = prompt.Action switch
        {
            EntryNameAction.Rename => ("Rename", CommandIcons.Rename, "Rename", "Give the item this name", "Rename"),
            EntryNameAction.CreateFile => ("New file", Segoe.FilePlus, "Create",
                "Create an empty file here and open it in the editor. A file that has this name opens as it is.", "NewFile"),
            _ => ("New folder", CommandIcons.NewFolder, "Create", "Create the folder here", "NewFolder"),
        };
        var name = new TextBox { Header = "Name", Text = original, AccessKey = "N", IsSpellCheckEnabled = false };
        AutomationProperties.SetAutomationId(name, prompt.Action switch
        {
            EntryNameAction.Rename => "RenameName",
            EntryNameAction.CreateFile => "FileName",
            _ => "FolderName"
        });
        var issue = new FieldIssue();
        var dialog = new Dialog
        {
            Title = title,
            Glyph = glyph,
            Content = Lines(Fact(prompt.Parent), name, issue.Line),
            PrimaryButtonText = action,
            PrimaryGlyph = glyph,
            PrimaryToolTip = tip,
        };
        AutomationProperties.SetAutomationId(dialog, automation + "Dialog");
        name.Loaded += (_, _) =>
        {
            var dot = source is { IsDirectory: false } ? original.LastIndexOf('.') : -1;
            name.Select(0, dot > 0 ? dot : original.Length);
        };
        name.TextChanged += (_, _) => Check();
        Check();
        return await ShowAsync(dialog) == ContentDialogResult.Primary ? name.Text : null;

        void Check()
        {
            var valid = EntryEdits.IsValidName(name.Text);
            issue.Show(valid || name.Text.Length == 0 ? null
                : "A name can’t contain \\ / : * ? \" < > | or be a Windows device name.");
            dialog.IsPrimaryButtonEnabled = valid && name.Text != original;
            dialog.Footer = name.Text.Length == 0 ? new DialogFooter.Detail("Enter a name.")
                : valid && name.Text == original ? new DialogFooter.Detail("Enter a different name.") : null;
        }
    }

    /// <summary>Asks for the mask of Select or Unselect. The last mask stays for the next question.</summary>
    internal async Task<NameMask?> EditMaskAsync(bool select)
    {
        var names = new TextBox
        {
            Header = "Names", Text = _mask, PlaceholderText = "*.jpg;*.png", AccessKey = "N", IsSpellCheckEnabled = false,
        };
        ToolTipService.SetToolTip(names, "Separate names with a semicolon. Names after | are left out: *.jpg;*.png|thumb*");
        AutomationProperties.SetAutomationId(names, "SelectionMask");
        var dialog = new Dialog
        {
            Title = select ? "Select" : "Unselect",
            Glyph = Segoe.SquareCheck,
            Content = Lines(names),
            PrimaryButtonText = select ? "Select" : "Unselect",
            PrimaryGlyph = Segoe.SquareCheck,
            PrimaryToolTip = select ? "Add the matching items to the selection" : "Take the matching items out of the selection",
        };
        AutomationProperties.SetAutomationId(dialog, "SelectionMaskDialog");
        names.Loaded += (_, _) => names.SelectAll();
        names.TextChanged += (_, _) => Check();
        Check();
        if (await ShowAsync(dialog) != ContentDialogResult.Primary)
            return null;
        _mask = names.Text;
        return NameMask.Parse(_mask);

        void Check()
        {
            var valid = NameMask.Parse(names.Text) is not null;
            dialog.IsPrimaryButtonEnabled = valid;
            dialog.Footer = valid ? null : new DialogFooter.Detail("Enter a name or a wildcard.");
        }
    }

    /// <summary>Asks for the names to find in <paramref name="folder"/> and its subfolders. The last text stays for the next question.</summary>
    internal async Task<string?> EditFindTextAsync(string folder)
    {
        var names = new TextBox
        {
            Header = "Names", Text = _findText, PlaceholderText = "report *.pdf", AccessKey = "N", IsSpellCheckEnabled = false,
        };
        ToolTipService.SetToolTip(names, "Finds names with words that start with the text. Wildcards and Search's syntax work too.");
        AutomationProperties.SetAutomationId(names, "FindText");
        var dialog = new Dialog
        {
            Title = "Find in folder",
            Glyph = Segoe.Search,
            Content = Lines(Fact(folder), names),
            PrimaryButtonText = "Find",
            PrimaryGlyph = Segoe.Search,
            PrimaryToolTip = "Show the matching items of this folder and its subfolders in the panel",
        };
        AutomationProperties.SetAutomationId(dialog, "FindInFolderDialog");
        names.Loaded += (_, _) => names.SelectAll();
        names.TextChanged += (_, _) => Check();
        Check();
        if (await ShowAsync(dialog) != ContentDialogResult.Primary)
            return null;
        _findText = names.Text.Trim();
        return _findText;

        void Check()
        {
            var valid = !string.IsNullOrWhiteSpace(names.Text);
            dialog.IsPrimaryButtonEnabled = valid;
            dialog.Footer = valid ? null : new DialogFooter.Detail("Enter a name or a wildcard.");
        }
    }

    internal async Task<DeleteChoice> ConfirmDeleteAsync(DeletePrompt prompt)
    {
        var lines = Lines(Fact(prompt.Results is { Folders: > 1 } many ? $"In {many.Folders:N0} folders" : prompt.Folder.Path));
        if (prompt.Results?.Size is { } size)
            lines.Children.Add(Fact(size));
        if (prompt.HasFolders)
            lines.Children.Add(Sentence("Folders are deleted with everything in them."));
        if (ProtectedKinds(prompt.ProtectedAttributes) is { } kinds)
            lines.Children.Add(Sentence($"The selection includes {kinds} items."));
        if (prompt.Results?.Unlisted is { } unlisted)
            lines.Children.Add(Sentence(unlisted));
        TextBox? word = null;
        if (prompt.Results is { HasUnseen: true })
        {
            // Search reaches files on every drive, so a selection the person did not see waits for a typed word.
            lines.Children.Add(Sentence("Some of them aren’t on screen. They won’t go to the Recycle Bin."));
            word = new TextBox { Header = $"Type “{ResultsDelete.Word}” to confirm", AccessKey = "T", IsSpellCheckEnabled = false };
            AutomationProperties.SetAutomationId(word, "DeleteWord");
            lines.Children.Add(word);
        }

        var queued = prompt.Overlaps is { CanQueue: true, Transfers.IsEmpty: false } ? prompt.Overlaps : null;
        if (queued is not null)
            lines.Children.Add(Sentence(Describe(queued)));

        var dialog = new Dialog
        {
            Title = prompt.Entries is [var entry]
                ? $"Permanently delete “{entry.Name}”?" : $"Permanently delete {prompt.Entries.Length:N0} items?",
            Glyph = Segoe.Trash2,
            Content = lines,
        };
        AutomationProperties.SetAutomationId(dialog, "DeleteDialog");
        if (queued is null)
        {
            dialog.PrimaryButtonText = "Delete";
            dialog.PrimaryGlyph = Segoe.Trash2;
            dialog.PrimaryToolTip = "Delete now. Nothing goes to the Recycle Bin.";
            dialog.Destructive = true;
            if (word is not null)
            {
                dialog.IsPrimaryButtonEnabled = false;
                word.TextChanged += (_, _) => dialog.IsPrimaryButtonEnabled = ResultsDelete.Confirms(word.Text);
            }
            return await ShowAsync(dialog) == ContentDialogResult.Primary ? DeleteChoice.Delete : DeleteChoice.Cancel;
        }

        dialog.PrimaryButtonText = "Queue";
        dialog.PrimaryGlyph = Segoe.Hourglass;
        dialog.PrimaryToolTip = "Delete the other items now, and these when their transfer ends";
        dialog.SecondaryButtonText = "Delete";
        dialog.SecondaryGlyph = Segoe.Trash2;
        dialog.SecondaryToolTip = "Delete everything now. The transfer reports these items as not found.";
        return await ShowAsync(dialog) switch
        {
            ContentDialogResult.Primary => DeleteChoice.Queue,
            ContentDialogResult.Secondary => DeleteChoice.Delete,
            _ => DeleteChoice.Cancel
        };
    }

    internal async Task<bool> ConfirmContinueDeleteAsync(InterruptedOperation operation)
    {
        var dialog = new Dialog
        {
            Title = "Continue deleting?",
            Glyph = Segoe.Trash2,
            Content = Lines(Fact(operation.Source)),
            PrimaryButtonText = "Delete",
            PrimaryGlyph = Segoe.Trash2,
            PrimaryToolTip = "Delete what is left. Nothing goes to the Recycle Bin.",
            Destructive = true,
        };
        return await ShowAsync(dialog) == ContentDialogResult.Primary;
    }

    internal async Task<bool> ConfirmExitAsync(ImmutableArray<ExitOperation> operations)
    {
        var lines = Lines();
        AddGroup("Can continue after restart", operations.Where(static operation => operation.HasRecoveryRecord));
        AddGroup("Will be canceled", operations.Where(static operation => !operation.HasRecoveryRecord));
        var dialog = new Dialog
        {
            Title = "Stop work and exit?",
            Glyph = Segoe.Power,
            Content = lines,
            PrimaryButtonText = "Exit",
            PrimaryGlyph = Segoe.Power,
            PrimaryToolTip = "Stop these operations and close pSyCo",
        };
        AutomationProperties.SetAutomationId(dialog, "ExitDialog");
        return await ShowAsync(dialog) == ContentDialogResult.Primary;

        void AddGroup(string heading, IEnumerable<ExitOperation> group)
        {
            const int Shown = 5;
            var items = group.ToArray();
            if (items.Length == 0)
                return;

            var title = new TextBlock { Text = heading, Style = TextStyle("GroupTitleTextStyle") };
            AutomationProperties.SetHeadingLevel(title, AutomationHeadingLevel.Level2);
            lines.Children.Add(title);
            foreach (var item in items.Take(Shown))
                lines.Children.Add(Fact(item.Destination is { } destination
                    ? $"{OperationText.Name(item.Kind)} {item.Source} to {destination}" : $"{OperationText.Name(item.Kind)} {item.Source}"));
            if (items.Length > Shown)
                lines.Children.Add(Fact($"and {items.Length - Shown:N0} more"));
        }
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

    /// <summary>Closes the open dialog as Cancel does, so the window can ask its own question.</summary>
    internal void Dismiss() => _active?.Hide();

    internal void Close()
    {
        _closed = true;
        _active?.Hide();
    }

    private static string Describe(DeleteOverlaps overlaps)
    {
        if (overlaps.Transfers is not [var transfer])
            return $"{overlaps.SelectedEntries:N0} of these items are used by {overlaps.Transfers.Length:N0} transfers.";

        var work = transfer.Kind switch
        {
            FileOperationKind.Copy => "copied",
            FileOperationKind.Move => "moved",
            FileOperationKind.Mirror => "mirrored",
            _ => "synchronized"
        };
        return $"{transfer.SelectedEntries:N0} of these items are queued to be {work} to {transfer.Destination}.";
    }

    /// <returns>The protected kinds among <paramref name="attributes"/> as words, such as "read-only and hidden".</returns>
    internal static string? ProtectedKinds(FileAttributes attributes)
    {
        List<string> kinds = [];
        if ((attributes & FileAttributes.ReadOnly) != 0)
            kinds.Add("read-only");
        if ((attributes & FileAttributes.Hidden) != 0)
            kinds.Add("hidden");
        if ((attributes & FileAttributes.System) != 0)
            kinds.Add("system");
        return kinds.Count switch
        {
            0 => null,
            1 => kinds[0],
            _ => $"{string.Join(", ", kinds.Take(kinds.Count - 1))} and {kinds[^1]}"
        };
    }

    private static StackPanel Lines(params UIElement[] children)
    {
        var lines = new StackPanel { Spacing = 12 };
        foreach (var child in children)
            lines.Children.Add(child);
        return lines;
    }

    /// <summary>One line that names a path or another fact of this case; it trims and shows the rest in a tooltip.</summary>
    private static TextBlock Fact(string text)
    {
        var fact = new TextBlock { Text = text, Style = TextStyle("SecondaryTextStyle") };
        Trimming.SetShowsToolTip(fact, true);
        return fact;
    }

    private static TextBlock Sentence(string text) => new() { Text = text, Style = TextStyle("DescriptionTextStyle") };

    private static Style TextStyle(string key) => (Style)Application.Current.Resources[key];

    /// <summary>A field's error under the field. The line keeps its height while empty, so the buttons do not move.</summary>
    private sealed class FieldIssue
    {
        private readonly StatusIcon _icon = new() { Tone = Tone.Critical };
        private readonly TextBlock _text = new() { Style = TextStyle("BodyTextStyle") };

        internal FieldIssue()
        {
            AutomationProperties.SetLiveSetting(_text, AutomationLiveSetting.Assertive);
            Line = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, MinHeight = 20, Children = { _icon, _text } };
        }

        internal StackPanel Line { get; }

        internal void Show(string? message)
        {
            _icon.Glyph = message is null ? string.Empty : Segoe.CircleX;
            _text.Text = message ?? string.Empty;
        }
    }
}
