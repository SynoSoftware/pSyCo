using System.Collections.Immutable;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Kit.Controls;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Syno.SyCo.Models;
using Syno.SyCo.Services;
using Syno.SyCo.Services.Storage;
using Syno.SyCo.ViewModels;
using Syno.TableView;
using Windows.ApplicationModel.DataTransfer;
using Windows.System;

namespace Syno.SyCo.Views;

/// <summary>
/// The Multi-Rename page. It renders <see cref="RenameBatch"/> and owns focus, keys, the Insert menus,
/// the row menu and the two dialogs the page asks.
/// </summary>
public sealed partial class RenamePage : UserControl
{
    private static readonly (string Token, string Text)[] NamePlaceholders =
    [
        ("[N]", "The name without its extension"),
        ("[N2-5]", "Characters 2 to 5 of the name"),
        ("[A]", "The whole name, with its extension"),
        ("[P]", "The folder that holds the entry"),
        ("[G]", "The folder above that"),
        ("[C]", "The counter"),
        ("[YMD]", "The date modified, such as 20261211"),
        ("[hms]", "The time modified, such as 091402"),
        ("[T4][YMD]", "The date a photo or video was taken"),
        ("[d]", "The date modified as this country writes it"),
        ("[S]", "The size in bytes"),
        ("[X]", "The text on the clipboard"),
        ("[U]", "Uppercase from here on"),
        ("[L]", "Lowercase from here on"),
        ("[F]", "First letter of each word uppercase from here on"),
        ("[n]", "The case of the old name from here on"),
        ("\\", "Put the entry in a subfolder"),
    ];

    private static readonly (string Token, string Text)[] ExtensionPlaceholders =
    [
        ("[E]", "The extension"),
        ("[E1-3]", "Characters 1 to 3 of the extension"),
        ("[C]", "The counter"),
        ("[U]", "Uppercase from here on"),
        ("[L]", "Lowercase from here on"),
    ];

    private const string DefaultSaved = "(Default)";

    private readonly Dialogs _dialogs;
    private readonly MenuFlyout _rowMenu = new();
    private readonly MenuFlyoutItem _useRule;
    private readonly HistoryBox[] _historyBoxes;
    private long _shownList;
    private bool _listingSaved;

    internal RenamePage(Operations operations, Dialogs dialogs, RenameRulesFile rules)
    {
        _dialogs = dialogs;
        Model = new RenameBatch(operations.RenameAsync, operations.UndoRenameAsync, ConfirmUndoAsync, ReadClipboardAsync,
            LoadRulesAsync(rules), rules.SaveAsync);
        InitializeComponent();
        _historyBoxes =
        [
            new(NameBox, nameof(RenameBatch.NameMask), nameof(RenameBatch.NameHistory),
                () => Model.NameMask, text => Model.NameMask = text, () => Model.NameHistory, RenameFromBox),
            new(ExtensionBox, nameof(RenameBatch.ExtensionMask), nameof(RenameBatch.ExtensionHistory),
                () => Model.ExtensionMask, text => Model.ExtensionMask = text, () => Model.ExtensionHistory, RenameFromBox),
            new(SearchBox, nameof(RenameBatch.SearchFor), nameof(RenameBatch.SearchHistory),
                () => Model.SearchFor, text => Model.SearchFor = text, () => Model.SearchHistory, RenameFromBox),
            new(ReplaceBox, nameof(RenameBatch.ReplaceWith), nameof(RenameBatch.ReplaceHistory),
                () => Model.ReplaceWith, text => Model.ReplaceWith = text, () => Model.ReplaceHistory, RenameFromBox),
        ];
        ListSaved();
        SavedBox.SelectionChanged += (_, _) => ApplySaved();
        SaveButton.Click += (_, _) => _ = Work.ObserveAsync(SaveRulesAsync());
        DeleteButton.Click += (_, _) => _ = Work.ObserveAsync(DeleteSavedAsync());

        // External sort mode reads no sort key; a key only gives its column the sort gesture.
        Entries.Schema<RenameItem>()
            .SortKey(OldNameColumn, NotRead)
            .SortKey(ExtensionColumn, NotRead)
            .SortKey(SizeColumn, NotRead)
            .SortKey(ModifiedColumn, NotRead)
            .SortKey(LocationColumn, NotRead);
        _shownList = Model.ListVersion;
        Entries.ItemsSource = Model.Rows;

        Model.PropertyChanged += OnModelChanged;
        Model.Releasing += rows => Entries.Release(rows);
        Entries.LayoutChanged += (_, _) => _ = Work.ObserveAsync(Model.SortAsync(OrderOf(Entries.Sort)));
        Entries.ItemInvoked += (_, args) => _ = Work.ObserveAsync(EditAsync(args.Item as RenameItem));
        Entries.PreviewKeyDown += OnEntriesKeyDown;
        Entries.ItemContextRequested += (_, request) =>
        {
            _useRule.IsEnabled = Entries.Selection.Current is RenameItem current && Model.IsEdited(current);
            if (request.Position is { } point)
                _rowMenu.ShowAt(request.Target, point);
            else
                _rowMenu.ShowAt(request.Target);
        };
        RulesPane.KeyDown += OnRulesKeyDown;

        NameInsert.Flyout = InsertMenu(_historyBoxes[0], NamePlaceholders);
        ExtensionInsert.Flyout = InsertMenu(_historyBoxes[1], ExtensionPlaceholders);
        AddMenuItem("Type new name…", Segoe.Pencil, "F2", () => _ = Work.ObserveAsync(EditAsync(Entries.Selection.Current as RenameItem)));
        _useRule = AddMenuItem("Use the rule's name", Segoe.RotateCcw, null, () =>
        {
            if (Entries.Selection.Current is RenameItem current)
                Model.SetEdit(current, null);
        });
        _rowMenu.Items.Add(new MenuFlyoutSeparator());
        AddMenuItem("Remove from list", Segoe.ListX, "Delete", RemoveSelected);
    }

    internal RenameBatch Model { get; }

    public static string RenameGlyph => CommandIcons.Rename;

    /// <summary>Lists the captured entries. The rules stay as the person left them.</summary>
    internal void Open(RenameDraft draft) => Model.Open(draft);

    internal void SetShown(bool shown)
    {
        if (shown)
            return;
        _rowMenu.Hide();
        NameInsert.Flyout?.Hide();
        ExtensionInsert.Flyout?.Hide();
        SavedBox.IsDropDownOpen = false;
        foreach (var box in _historyBoxes)
            box.Box.IsDropDownOpen = false;
    }

    /// <summary>Puts the caret in the name mask with its text selected, as Total Commander's tool opens.</summary>
    internal bool FocusContent()
    {
        if (!NameBox.Focus(FocusState.Keyboard))
            return false;
        _historyBoxes[0].Editor?.SelectAll();
        return true;
    }

    public static string StateGlyph(RenameItemState state) => state switch
    {
        RenameItemState.Invalid or RenameItemState.Failed => Segoe.CircleX,
        RenameItemState.Numbered => Segoe.Hash,
        _ => string.Empty
    };

    public static Tone StateTone(RenameItemState state) =>
        state is RenameItemState.Invalid or RenameItemState.Failed ? Tone.Critical : Tone.Info;

    public static string ErrorGlyph(bool isError) => isError ? Segoe.CircleX : string.Empty;

    private static int NotRead(RenameItem item) => item.Position;

    private void OnModelChanged(object? sender, PropertyChangedEventArgs args)
    {
        foreach (var box in _historyBoxes)
            box.Show(args.PropertyName);
        if (args.PropertyName is nameof(RenameBatch.SavedNames) or nameof(RenameBatch.ChosenSaved))
            ListSaved();
        if (args.PropertyName != nameof(RenameBatch.Rows))
            return;
        // Another capture is the person's new list: it replaces the rows whole, from the top, in the capture's order.
        if (_shownList != Model.ListVersion)
        {
            _shownList = Model.ListVersion;
            Entries.Withdraw();
            Entries.Sort = null;
        }
        Entries.ItemsSource = Model.Rows;
    }

    private RenameSort? OrderOf(Sort? sort)
    {
        if (sort is not { } chosen)
            return null;
        var key = chosen.Column == ExtensionColumn ? RenameSortKey.Extension
            : chosen.Column == SizeColumn ? RenameSortKey.Size
            : chosen.Column == ModifiedColumn ? RenameSortKey.Modified
            : chosen.Column == LocationColumn ? RenameSortKey.Location
            : RenameSortKey.Name;
        return new RenameSort(key, chosen.Direction == SortDirection.Descending);
    }

    private void OnEntriesKeyDown(object sender, KeyRoutedEventArgs args)
    {
        switch (args.Key)
        {
            // The table takes Enter as open; on this page Enter renames, as from the rules.
            case VirtualKey.Enter:
                args.Handled = true;
                Model.Rename.Execute(null);
                break;
            case VirtualKey.F2:
                args.Handled = true;
                _ = Work.ObserveAsync(EditAsync(Entries.Selection.Current as RenameItem));
                break;
            case VirtualKey.Delete:
                args.Handled = true;
                RemoveSelected();
                break;
        }
    }

    // Bubbling, so a button, a combo box and a number box take their own Enter first. F2 opens Saved renames from
    // the rules, as in Total Commander's tool; in the list F2 types a new name, as in a panel.
    private void OnRulesKeyDown(object sender, KeyRoutedEventArgs args)
    {
        switch (args.Key)
        {
            case VirtualKey.Enter:
                args.Handled = true;
                Model.Rename.Execute(null);
                break;
            case VirtualKey.F2:
                args.Handled = true;
                if (SavedBox.Focus(FocusState.Keyboard))
                    SavedBox.IsDropDownOpen = true;
                break;
        }
    }

    private void RenameFromBox() => Model.Rename.Execute(null);

    private void RemoveSelected()
    {
        var removed = Entries.Selection.Items.OfType<RenameItem>().ToList();
        Model.Remove(removed);
        if (removed.Count != 0)
            Entries.FocusRows(FocusState.Keyboard);
    }

    /// <summary>Lists (Default) and the saved renames, with the one chosen last selected.</summary>
    private void ListSaved()
    {
        _listingSaved = true;
        try
        {
            string[] items = [DefaultSaved, .. Model.SavedNames];
            if (!items.SequenceEqual(SavedBox.Items.OfType<string>()))
                SavedBox.ItemsSource = items;
            SavedBox.SelectedIndex = Model.ChosenSaved is { } chosen ? Math.Max(0, Model.SavedNames.IndexOf(chosen) + 1) : 0;
        }
        finally
        {
            _listingSaved = false;
        }
    }

    private void ApplySaved()
    {
        if (_listingSaved || SavedBox.SelectedIndex < 0)
            return;
        Model.ApplySaved(SavedBox.SelectedIndex == 0 ? null : SavedBox.SelectedItem as string);
        // A rename that runs keeps its rules, so the list shows the rename that applies.
        ListSaved();
    }

    /// <summary>Asks for a name and saves the rules under it, asking first before it replaces a saved rename.</summary>
    private async Task SaveRulesAsync()
    {
        if (_dialogs.IsOpen)
            return;
        var name = new TextBox
        {
            Header = "Name", Text = Model.ChosenSaved ?? string.Empty, AccessKey = "N", IsSpellCheckEnabled = false,
            MaxLength = RenameRules.NameLimit,
        };
        var dialog = new Dialog
        {
            Title = "Save",
            Glyph = Segoe.Save,
            Content = Lines(Line("Save the rules of Multi-Rename under this name.", "BodyTextStyle"), name),
            PrimaryButtonText = "Save",
            PrimaryGlyph = Segoe.Save,
            PrimaryToolTip = "Save the rules. Saved renames lists them",
        };
        name.Loaded += (_, _) => name.SelectAll();
        name.TextChanged += (_, _) => Check();
        Check();
        if (await _dialogs.ShowAsync(dialog) != ContentDialogResult.Primary)
            return;
        var chosen = name.Text.Trim();
        if (Model.IsSaved(chosen) && !await ConfirmAsync("Save", Segoe.Save,
                $"Replace the saved rename \"{chosen}\"?", "Replace", "Save these rules in its place"))
            return;
        await Model.SaveRulesAsync(chosen);

        void Check()
        {
            var valid = name.Text.Trim().Length > 0;
            dialog.IsPrimaryButtonEnabled = valid;
            dialog.Footer = valid ? null : new DialogFooter.Detail("Enter a name.");
        }
    }

    private async Task DeleteSavedAsync()
    {
        if (_dialogs.IsOpen || Model.ChosenSaved is not { } name)
            return;
        if (await ConfirmAsync("Delete", Segoe.Trash2, $"Delete the saved rename \"{name}\"?", "Delete",
                "Delete this saved rename. The rules stay as they are"))
            await Model.DeleteSavedAsync();
    }

    private async Task<bool> ConfirmAsync(string title, string glyph, string question, string act, string toolTip)
    {
        var dialog = new Dialog
        {
            Title = title,
            Glyph = glyph,
            Content = Lines(Line(question, "BodyTextStyle")),
            PrimaryButtonText = act,
            PrimaryGlyph = glyph,
            PrimaryToolTip = toolTip,
        };
        return await _dialogs.ShowAsync(dialog) == ContentDialogResult.Primary;
    }

    private static async Task<RenameRules> LoadRulesAsync(RenameRulesFile file)
    {
        var (rules, error) = await file.LoadAsync();
        if (error is not null)
            Trace.TraceWarning("Unable to read the saved renames: {0}", error);
        return rules;
    }

    private MenuFlyout InsertMenu(HistoryBox box, (string Token, string Text)[] placeholders)
    {
        var menu = new MenuFlyout();
        foreach (var (token, text) in placeholders)
        {
            var item = new MenuFlyoutItem { Text = $"{token}  {text}" };
            item.Click += (_, _) => Insert(box, token);
            menu.Items.Add(item);
        }
        return menu;
    }

    /// <summary>Puts the placeholder in place of the box's selection, with the caret after it, so the person sees and learns it.</summary>
    private static void Insert(HistoryBox box, string token)
    {
        if (box.Editor is not { } editor)
            return;
        var start = editor.SelectionStart;
        editor.Text = editor.Text.Remove(start, editor.SelectionLength).Insert(start, token);
        editor.Select(start + token.Length, 0);
        editor.Focus(FocusState.Programmatic);
    }

    private MenuFlyoutItem AddMenuItem(string text, string glyph, string? key, Action act)
    {
        var item = new MenuFlyoutItem { Text = text, Icon = new FontIcon { Glyph = glyph } };
        if (key is not null)
            item.KeyboardAcceleratorTextOverride = key;
        item.Click += (_, _) => act();
        _rowMenu.Items.Add(item);
        return item;
    }

    /// <summary>Asks for the new name of one entry. The name passes the same checks and numbering as a computed one.</summary>
    private async Task EditAsync(RenameItem? item)
    {
        if (item is null || _dialogs.IsOpen)
            return;
        var original = item.NewName;
        var name = new TextBox { Header = "New name", Text = original, AccessKey = "N", IsSpellCheckEnabled = false };
        var dialog = new Dialog
        {
            Title = "Type new name",
            Glyph = Segoe.Pencil,
            Content = Lines(Line(item.OldName, "SecondaryTextStyle"), name),
            PrimaryButtonText = "OK",
            PrimaryGlyph = Segoe.Check,
            PrimaryToolTip = "Use this name for the entry. Rename gives it the name",
        };
        name.Loaded += (_, _) =>
        {
            var dot = item.Row.Entry.IsDirectory ? -1 : original.LastIndexOf('.');
            name.Select(0, dot > 0 ? dot : original.Length);
        };
        name.TextChanged += (_, _) => Check();
        Check();
        if (await _dialogs.ShowAsync(dialog) == ContentDialogResult.Primary)
            Model.SetEdit(item, name.Text);

        void Check()
        {
            var valid = RenameBatch.ReadEdit(name.Text) is not null;
            dialog.IsPrimaryButtonEnabled = valid;
            dialog.Footer = valid ? null : name.Text.Length == 0 ? new DialogFooter.Detail("Enter a name.")
                : new DialogFooter.Detail("A name can’t contain / : * ? \" < > | or be a Windows device name.");
        }
    }

    private async Task<bool> ConfirmUndoAsync(string question)
    {
        var dialog = new Dialog
        {
            Title = "Undo",
            Glyph = Segoe.Undo2,
            Content = Lines(Line(question, "BodyTextStyle"),
                Line("Entries that changed since then keep their names.", "DescriptionTextStyle")),
            PrimaryButtonText = "Undo",
            PrimaryGlyph = Segoe.Undo2,
            PrimaryToolTip = "Give these entries their old names",
        };
        return await _dialogs.ShowAsync(dialog) == ContentDialogResult.Primary;
    }

    /// <summary>The clipboard's text for [X], or null when it holds none or another program keeps it.</summary>
    private static async Task<string?> ReadClipboardAsync()
    {
        try
        {
            var content = Clipboard.GetContent();
            return content.Contains(StandardDataFormats.Text) ? await content.GetTextAsync() : null;
        }
        catch (COMException)
        {
            return null;
        }
    }

    private static StackPanel Lines(params UIElement[] children)
    {
        var lines = new StackPanel { Spacing = 12 };
        foreach (var child in children)
            lines.Children.Add(child);
        return lines;
    }

    private static TextBlock Line(string text, string style)
    {
        var line = new TextBlock { Text = text, Style = (Style)Application.Current.Resources[style] };
        Trimming.SetShowsToolTip(line, true);
        return line;
    }

    /// <summary>
    /// One rule box: an editable combo box whose list holds the box's last texts. Its text box gives the model each
    /// keystroke, because the combo box's Text changes only when the text is committed. With its list closed, Enter
    /// renames, as in a text box; in the open list, Enter only closes the list.
    /// </summary>
    private sealed class HistoryBox
    {
        private readonly string _property;
        private readonly string _historyProperty;
        private readonly Func<string> _read;
        private readonly Action<string> _write;
        private readonly Func<ImmutableArray<string>> _history;

        internal HistoryBox(ComboBox box, string property, string historyProperty, Func<string> read,
            Action<string> write, Func<ImmutableArray<string>> history, Action submit)
        {
            Box = box;
            _property = property;
            _historyProperty = historyProperty;
            _read = read;
            _write = write;
            _history = history;
            ListHistory();
            box.Loaded += (_, _) => FindEditor();
            box.SelectionChanged += (_, _) => TakeChosen();
            box.PreviewKeyDown += (_, args) =>
            {
                if (args.Key != VirtualKey.Enter || box.IsDropDownOpen)
                    return;
                args.Handled = true;
                submit();
            };
        }

        internal ComboBox Box { get; }

        /// <summary>The combo box's text box, once its template is applied.</summary>
        internal TextBox? Editor { get; private set; }

        internal void Show(string? property)
        {
            if (property == _historyProperty)
                ListHistory();
            else if (property == _property && Editor is { } editor && editor.Text != _read())
                editor.Text = _read();
        }

        private void FindEditor()
        {
            if (Editor is not null || Descendant<TextBox>(Box) is not { } editor)
                return;
            Editor = editor;
            editor.IsSpellCheckEnabled = false;
            editor.Text = _read();
            editor.TextChanged += (_, _) => _write(editor.Text);
        }

        private void ListHistory() => Box.ItemsSource = _history().ToArray();

        // The chosen text becomes the box's text, and the list forgets the choice, so the same text can be
        // chosen again after an edit.
        private void TakeChosen()
        {
            if (Box.SelectedItem is not string chosen)
                return;
            _write(chosen);
            Box.SelectedIndex = -1;
            if (Editor is { } editor && editor.Text != chosen)
                editor.Text = chosen;
        }

        private static T? Descendant<T>(DependencyObject root) where T : DependencyObject
        {
            for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
            {
                var child = VisualTreeHelper.GetChild(root, index);
                if ((child as T ?? Descendant<T>(child)) is { } found)
                    return found;
            }
            return null;
        }
    }
}
