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
        ApplyCancelText();
        Strings.Changed += ApplyCancelText;
    }

    // Every dialog's Cancel is the kit's, which holds no text of its own.
    private static void ApplyCancelText()
    {
        Dialog.CancelText = Strings.Get("buttons", "cancel");
        Dialog.CancelToolTip = Strings.Get("buttons", "cancel_tip");
    }

    internal bool IsOpen => _active is not null;

    internal async Task<string?> EditNameAsync(EntryNamePrompt prompt)
    {
        var source = prompt.Source;
        var original = source?.Name ?? string.Empty;
        var (title, glyph, action, tip, automation) = prompt.Action switch
        {
            EntryNameAction.Rename => (Strings.Caption(CommandId.Rename), CommandIcons.Rename, Strings.Caption(CommandId.Rename),
                Strings.Get("dialogs", "rename_tip"), "Rename"),
            EntryNameAction.CreateFile => (Strings.Caption(CommandId.NewFile), Segoe.FilePlus, Strings.Get("buttons", "create"),
                Strings.Get("dialogs", "new_file_tip"), "NewFile"),
            _ => (Strings.Caption(CommandId.NewFolder), CommandIcons.NewFolder, Strings.Get("buttons", "create"),
                Strings.Get("dialogs", "new_folder_tip"), "NewFolder"),
        };
        var name = new TextBox
        {
            Header = Strings.Get("dialogs", "name"), Text = original, AccessKey = Strings.Get("dialogs", "name_key"),
            IsSpellCheckEnabled = false,
        };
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
            Content = Lines(PathFact(prompt.Parent), name, issue.Line),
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
            issue.Show(valid || name.Text.Length == 0 ? null : Strings.Get("dialogs", "invalid_name"));
            dialog.IsPrimaryButtonEnabled = valid && name.Text != original;
            dialog.Footer = name.Text.Length == 0 ? new DialogFooter.Detail(Strings.Get("dialogs", "enter_name"))
                : valid && name.Text == original ? new DialogFooter.Detail(Strings.Get("dialogs", "enter_different_name")) : null;
        }
    }

    /// <summary>Asks for the mask of Select or Unselect. The last mask stays for the next question.</summary>
    internal Task<NameMask?> EditMaskAsync(bool select)
    {
        var caption = Strings.Caption(select ? CommandId.SelectByMask : CommandId.UnselectByMask);
        return AskMaskAsync(caption, Segoe.SquareCheck, caption,
            select ? Strings.Get("dialogs", "select_tip") : Strings.Get("dialogs", "unselect_tip"), _mask, "SelectionMask");
    }

    /// <summary>Asks for a panel's filter by mask, starting from <paramref name="current"/>, or else from the last mask.</summary>
    internal Task<NameMask?> EditFilterMaskAsync(string? current) =>
        AskMaskAsync(Strings.Caption(CommandId.FilterByMask), Segoe.Funnel, Strings.Get("buttons", "apply"),
            Strings.Get("dialogs", "filter_mask_tip"), current ?? _mask, "FilterMask");

    /// <param name="automation">The automation id of the text box; the dialog's is the same with "Dialog" after it.</param>
    private async Task<NameMask?> AskMaskAsync(string title, string glyph, string action, string tip, string text, string automation)
    {
        var names = new TextBox
        {
            Header = Strings.Get("dialogs", "names"), Text = text, PlaceholderText = "*.jpg;*.png",
            AccessKey = Strings.Get("dialogs", "names_key"), IsSpellCheckEnabled = false,
        };
        ToolTipService.SetToolTip(names, Strings.Get("dialogs", "mask_tip"));
        AutomationProperties.SetAutomationId(names, automation);
        var dialog = new Dialog
        {
            Title = title,
            Glyph = glyph,
            Content = Lines(names),
            PrimaryButtonText = action,
            PrimaryGlyph = glyph,
            PrimaryToolTip = tip,
        };
        AutomationProperties.SetAutomationId(dialog, automation + "Dialog");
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
            dialog.Footer = valid ? null : new DialogFooter.Detail(Strings.Get("dialogs", "enter_mask"));
        }
    }

    /// <summary>Asks for the names to find in <paramref name="folder"/> and its subfolders. The last text stays for the next question.</summary>
    internal async Task<string?> EditFindTextAsync(string folder)
    {
        var names = new TextBox
        {
            Header = Strings.Get("dialogs", "names"), Text = _findText, PlaceholderText = Strings.Get("dialogs", "find_placeholder"),
            AccessKey = Strings.Get("dialogs", "names_key"), IsSpellCheckEnabled = false,
        };
        ToolTipService.SetToolTip(names, Strings.Get("dialogs", "find_text_tip"));
        AutomationProperties.SetAutomationId(names, "FindText");
        var dialog = new Dialog
        {
            Title = Strings.Caption(CommandId.FindInPanel),
            Glyph = Segoe.Search,
            Content = Lines(PathFact(folder), names),
            PrimaryButtonText = Strings.Get("buttons", "find"),
            PrimaryGlyph = Segoe.Search,
            PrimaryToolTip = Strings.Get("dialogs", "find_tip"),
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
            dialog.Footer = valid ? null : new DialogFooter.Detail(Strings.Get("dialogs", "enter_mask"));
        }
    }

    internal async Task<DeleteChoice> ConfirmDeleteAsync(DeletePrompt prompt)
    {
        var lines = Lines(prompt.Results is { Folders: > 1 } many
            ? Fact(Strings.Format("delete", "in_folders", many.Folders)) : PathFact(prompt.Folder.Path));
        if (prompt.Results?.Size is { } size)
            lines.Children.Add(Fact(size));
        if (prompt.HasFolders)
            lines.Children.Add(Sentence(Strings.Get("delete", "folders_with_contents")));
        if (ProtectedKinds(prompt.ProtectedAttributes) is { } kinds)
            lines.Children.Add(Sentence(Strings.Format("delete", "includes_protected", kinds)));
        if (prompt.Results?.Unlisted is { } unlisted)
            lines.Children.Add(Sentence(unlisted));
        TextBox? word = null;
        if (prompt.Results is { HasUnseen: true })
        {
            // Search reaches files on every drive, so a selection the person did not see waits for a typed word.
            lines.Children.Add(Sentence(Strings.Get("delete", "unseen")));
            word = new TextBox
            {
                Header = Strings.Format("delete", "type_word", ResultsDelete.Word), AccessKey = Strings.Get("delete", "type_word_key"),
                IsSpellCheckEnabled = false,
            };
            AutomationProperties.SetAutomationId(word, "DeleteWord");
            lines.Children.Add(word);
        }

        var overlaps = prompt.Overlaps is { Transfers.IsEmpty: false } ? prompt.Overlaps : null;
        if (overlaps is not null)
            lines.Children.Add(Sentence(Describe(overlaps)));

        var dialog = new Dialog
        {
            Title = prompt.Entries is [var entry]
                ? Strings.Format("delete", "title_named", entry.Name) : Strings.Format("delete", "title_many", prompt.Entries.Length),
            Glyph = Segoe.Trash2,
            Content = lines,
        };
        AutomationProperties.SetAutomationId(dialog, "DeleteDialog");
        if (overlaps is not { CanQueue: true })
        {
            dialog.PrimaryButtonText = Strings.Caption(CommandId.Delete);
            dialog.PrimaryGlyph = Segoe.Trash2;
            dialog.PrimaryToolTip = Strings.Get("delete", "delete_tip");
            dialog.Destructive = true;
            if (word is not null)
            {
                dialog.IsPrimaryButtonEnabled = false;
                word.TextChanged += (_, _) => dialog.IsPrimaryButtonEnabled = ResultsDelete.Confirms(word.Text);
            }
            return await ShowAsync(dialog) == ContentDialogResult.Primary ? DeleteChoice.Delete : DeleteChoice.Cancel;
        }

        dialog.PrimaryButtonText = Strings.Get("delete", "queue");
        dialog.PrimaryGlyph = Segoe.Hourglass;
        dialog.PrimaryToolTip = Strings.Get("delete", "queue_tip");
        dialog.SecondaryButtonText = Strings.Caption(CommandId.Delete);
        dialog.SecondaryGlyph = Segoe.Trash2;
        dialog.SecondaryToolTip = Strings.Get("delete", "delete_all_tip");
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
            Title = Strings.Get("delete", "continue_title"),
            Glyph = Segoe.Trash2,
            Content = Lines(PathFact(operation.Source)),
            PrimaryButtonText = Strings.Caption(CommandId.Delete),
            PrimaryGlyph = Segoe.Trash2,
            PrimaryToolTip = Strings.Get("delete", "continue_tip"),
            Destructive = true,
        };
        return await ShowAsync(dialog) == ContentDialogResult.Primary;
    }

    /// <summary>
    /// Asks before a command of the File operations page that nothing takes back. The title is the act as a question,
    /// and the line says what stays.
    /// </summary>
    internal async Task<bool> ConfirmAsync(LaneQuestion question)
    {
        var (title, line, act, glyph) = question switch
        {
            LaneQuestion.Stop stop => (Strings.Format("operations", "stop_question", stop.Operations),
                stop.Lane == OperationLane.Deletes ? Strings.Get("operations", "stop_deletes_line")
                    : Strings.Get("operations", "stop_line"),
                Strings.Get("operations", "stop"), CommandIcons.Stop),
            LaneQuestion.Dismiss dismiss => (Strings.Format("operations", "dismiss_question", dismiss.Operations),
                Strings.Get("operations", "dismiss_line"), Strings.Get("operations", "dismiss"), Segoe.X),
            LaneQuestion.StopAll { Lane: OperationLane.Deletes } => (Strings.Get("operations", "stop_all_deletes_question"),
                Strings.Get("operations", "stop_deletes_line"), Strings.Get("operations", "stop_all"), CommandIcons.Stop),
            LaneQuestion.StopAll => (Strings.Get("operations", "stop_all_transfers_question"),
                Strings.Get("operations", "stop_line"), Strings.Get("operations", "stop_all"), CommandIcons.Stop),
            LaneQuestion.Clear clear => (Strings.FormatCount("operations", "clear_question", clear.Files),
                Strings.Get("operations", "clear_line"), Strings.Get("operations", "clear"), Segoe.Eraser),
            _ => throw new ArgumentOutOfRangeException(nameof(question))
        };
        var dialog = new Dialog
        {
            Title = title,
            Glyph = glyph,
            Content = Lines(Fact(line)),
            PrimaryButtonText = act,
            PrimaryGlyph = glyph,
            // Clear removes the list of the files that were not done, which is the person's record of what is left.
            Destructive = question is LaneQuestion.Clear,
        };
        return await ShowAsync(dialog) == ContentDialogResult.Primary;
    }

    internal async Task<bool> ConfirmExitAsync(ImmutableArray<ExitOperation> operations)
    {
        var lines = Lines();
        AddGroup(Strings.Get("dialogs", "exit_resumable"), operations.Where(static operation => operation.HasRecoveryRecord));
        AddGroup(Strings.Get("dialogs", "exit_canceled"), operations.Where(static operation => !operation.HasRecoveryRecord));
        var dialog = new Dialog
        {
            Title = Strings.Get("dialogs", "exit_title"),
            Glyph = Segoe.Power,
            Content = lines,
            PrimaryButtonText = Strings.Caption(CommandId.Exit),
            PrimaryGlyph = Segoe.Power,
            PrimaryToolTip = Strings.Get("dialogs", "exit_tip"),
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
                lines.Children.Add(PathFact(item.Source, item.Destination is { } destination
                    ? Strings.Format("dialogs", "exit_item_to", OperationText.Name(item.Kind), item.Source, destination)
                    : Strings.Format("dialogs", "exit_item", OperationText.Name(item.Kind), item.Source)));
            if (items.Length > Shown)
                lines.Children.Add(Fact(Strings.Format("dialogs", "exit_more", items.Length - Shown)));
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
            return Strings.Format("delete", "used_by_transfers", overlaps.SelectedEntries, overlaps.Transfers.Length);

        var (entries, destination) = (transfer.SelectedEntries, transfer.Destination);
        return (transfer.Kind, transfer.Interrupted.HasValue) switch
        {
            (FileOperationKind.Copy, false) => Strings.Format("delete", "queued_copy", entries, destination),
            (FileOperationKind.Move, false) => Strings.Format("delete", "queued_move", entries, destination),
            (FileOperationKind.Mirror, false) => Strings.Format("delete", "queued_mirror", entries, destination),
            (_, false) => Strings.Format("delete", "queued_sync", entries, destination),
            (FileOperationKind.Copy, true) => Strings.Format("delete", "interrupted_copy", entries, destination),
            (FileOperationKind.Move, true) => Strings.Format("delete", "interrupted_move", entries, destination),
            (FileOperationKind.Mirror, true) => Strings.Format("delete", "interrupted_mirror", entries, destination),
            (_, true) => Strings.Format("delete", "interrupted_sync", entries, destination)
        };
    }

    /// <returns>The protected kinds among <paramref name="attributes"/> as words, such as "read-only and hidden".</returns>
    internal static string? ProtectedKinds(FileAttributes attributes)
    {
        List<string> kinds = [];
        if ((attributes & FileAttributes.ReadOnly) != 0)
            kinds.Add(Strings.Get("delete", "read_only"));
        if ((attributes & FileAttributes.Hidden) != 0)
            kinds.Add(Strings.Get("delete", "hidden"));
        if ((attributes & FileAttributes.System) != 0)
            kinds.Add(Strings.Get("delete", "system"));
        return kinds.Count switch
        {
            0 => null,
            1 => kinds[0],
            2 => Strings.Format("delete", "kinds_two", kinds[0], kinds[1]),
            _ => Strings.Format("delete", "kinds_three", kinds[0], kinds[1], kinds[2])
        };
    }

    private static StackPanel Lines(params UIElement[] children)
    {
        var lines = new StackPanel { Spacing = 12 };
        foreach (var child in children)
            lines.Children.Add(child);
        return lines;
    }

    /// <summary>One line that names a fact of this case; it trims and shows the rest in a tooltip.</summary>
    private static TextBlock Fact(string text)
    {
        var fact = new TextBlock { Text = text, Style = TextStyle("SecondaryTextStyle") };
        Trimming.SetShowsToolTip(fact, true);
        return fact;
    }

    /// <summary>One line that names a path, alone or inside <paramref name="sentence"/>; it keeps the path's end.</summary>
    private static PathText PathFact(string path, string? sentence = null) =>
        new() { Path = path, Sentence = sentence, TextStyle = TextStyle("SecondaryTextStyle") };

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
