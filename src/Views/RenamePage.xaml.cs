using System.Collections.Immutable;
using System.ComponentModel;
using System.Diagnostics;
using Kit.Controls;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.Windows.Storage.Pickers;
using Syno.Files;
using Syno.SyCo.Models;
using Syno.SyCo.Services;
using Syno.SyCo.Services.Desktop;
using Syno.SyCo.Services.Storage;
using Syno.SyCo.ViewModels;
using Syno.TableView;
using Windows.System;
using Windows.UI.Core;

namespace Syno.SyCo.Views;

/// <summary>
/// The Multi-Rename page. It renders <see cref="RenameBatch"/> and owns focus, keys, the Insert menus,
/// the row menu and the two dialogs the page asks.
/// </summary>
public sealed partial class RenamePage : UserControl
{
    // The tokens are mask syntax and stay as they are; their descriptions follow the language.
    private static readonly (string Token, Func<string> Describe)[] NamePlaceholders =
    [
        ("[N]", static () => Strings.Get("rename", "placeholder_name")),
        ("[N2-5]", static () => Strings.Get("rename", "placeholder_name_range")),
        ("[A]", static () => Strings.Get("rename", "placeholder_whole_name")),
        ("[P]", static () => Strings.Get("rename", "placeholder_folder")),
        ("[G]", static () => Strings.Get("rename", "placeholder_parent_folder")),
        ("[C]", static () => Strings.Get("rename", "placeholder_counter")),
        ("[YMD]", static () => Strings.Get("rename", "placeholder_date")),
        ("[hms]", static () => Strings.Get("rename", "placeholder_time")),
        ("[T4][YMD]", static () => Strings.Get("rename", "placeholder_date_taken")),
        ("[d]", static () => Strings.Get("rename", "placeholder_local_date")),
        ("[S]", static () => Strings.Get("rename", "placeholder_size")),
        ("[X]", static () => Strings.Get("rename", "placeholder_clipboard")),
        ("[U]", static () => Strings.Get("rename", "placeholder_upper")),
        ("[L]", static () => Strings.Get("rename", "placeholder_lower")),
        ("[F]", static () => Strings.Get("rename", "placeholder_each_word")),
        ("[n]", static () => Strings.Get("rename", "placeholder_old_case")),
        ("\\", static () => Strings.Get("rename", "placeholder_subfolder")),
    ];

    private static readonly (string Token, Func<string> Describe)[] ExtensionPlaceholders =
    [
        ("[E]", static () => Strings.Get("rename", "placeholder_extension")),
        ("[E1-3]", static () => Strings.Get("rename", "placeholder_extension_range")),
        ("[C]", static () => Strings.Get("rename", "placeholder_counter")),
        ("[U]", static () => Strings.Get("rename", "placeholder_upper")),
        ("[L]", static () => Strings.Get("rename", "placeholder_lower")),
    ];

    private static readonly string[] DigitCounts = ["1", "2", "3", "4", "5", "6", "7", "8", "9", "10"];

    private readonly Dialogs _dialogs;
    private readonly MenuFlyout _rowMenu = new();
    private readonly MenuFlyoutItem _typeName;
    private readonly MenuFlyoutItem _useRule;
    private readonly MenuFlyoutItem _moveUp;
    private readonly MenuFlyoutItem _moveDown;
    private readonly MenuFlyoutItem _remove;
    private readonly MenuFlyoutItem _editNames;
    private readonly MenuFlyoutItem _loadNames;
    private readonly List<(MenuFlyoutItem Item, string Token, Func<string> Describe)> _placeholderItems = [];
    private readonly HistoryBox[] _historyBoxes;
    private long _shownList;
    private bool _listingSaved;

    internal RenamePage(Operations operations, Dialogs dialogs, RenameRulesFile rules)
    {
        _dialogs = dialogs;
        Model = new RenameBatch(operations.RenameAsync, operations.UndoRenameAsync, ConfirmUndoAsync, ClipboardText.ReadAsync,
            LoadRulesAsync(rules), rules.SaveAsync);
        InitializeComponent();
        _historyBoxes =
        [
            new(NameBox, nameof(RenameBatch.NameMask), nameof(RenameBatch.NameHistory),
                () => Model.NameMask, text => Model.NameMask = text, () => Model.NameHistory, RenameFromBox,
                text => Forget(RenameField.Name, text)),
            new(ExtensionBox, nameof(RenameBatch.ExtensionMask), nameof(RenameBatch.ExtensionHistory),
                () => Model.ExtensionMask, text => Model.ExtensionMask = text, () => Model.ExtensionHistory, RenameFromBox,
                text => Forget(RenameField.Extension, text)),
            new(SearchBox, nameof(RenameBatch.SearchFor), nameof(RenameBatch.SearchHistory),
                () => Model.SearchFor, text => Model.SearchFor = text, () => Model.SearchHistory, RenameFromBox,
                text => Forget(RenameField.Search, text)),
            new(ReplaceBox, nameof(RenameBatch.ReplaceWith), nameof(RenameBatch.ReplaceHistory),
                () => Model.ReplaceWith, text => Model.ReplaceWith = text, () => Model.ReplaceHistory, RenameFromBox,
                text => Forget(RenameField.Replacement, text)),
        ];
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
            var current = Entries.Selection.Current as RenameItem;
            _useRule.IsEnabled = current is not null && Model.IsEdited(current);
            _moveUp.IsEnabled = current is not null && Model.CanMove(current, -1);
            _moveDown.IsEnabled = current is not null && Model.CanMove(current, 1);
            if (request.Position is { } point)
                _rowMenu.ShowAt(request.Target, point);
            else
                _rowMenu.ShowAt(request.Target);
        };
        RulesPane.KeyDown += OnRulesKeyDown;
        PreviewKeyDown += OnPageKeyDown;
        RulesToggle.Click += (_, _) => ShowRules(RulesToggle.IsChecked == true);
        ExpressionsButton.Click += (_, _) =>
        {
            if (!_dialogs.IsOpen)
                _ = Work.ObserveAsync(_dialogs.ShowRenameExpressionsAsync());
        };

        NameInsert.Flyout = InsertMenu(_historyBoxes[0], NamePlaceholders);
        ExtensionInsert.Flyout = InsertMenu(_historyBoxes[1], ExtensionPlaceholders);
        _typeName = AddMenuItem(Segoe.Pencil, () => _ = Work.ObserveAsync(EditAsync(Entries.Selection.Current as RenameItem)));
        _useRule = AddMenuItem(Segoe.RotateCcw, () =>
        {
            if (Entries.Selection.Current is RenameItem current)
                Model.SetEdit(current, null);
        });
        _rowMenu.Items.Add(new MenuFlyoutSeparator());
        _moveUp = AddMenuItem(Segoe.ArrowUp, () => MoveCurrent(-1));
        _moveDown = AddMenuItem(Segoe.ArrowDown, () => MoveCurrent(1));
        _rowMenu.Items.Add(new MenuFlyoutSeparator());
        _remove = AddMenuItem(Segoe.ListX, RemoveSelected);

        var names = new MenuFlyout();
        names.Items.Add(_editNames = NamesItem(Segoe.Pencil, () => EditNamesAsync(Model.ReadNamesAsync())));
        names.Items.Add(_loadNames = NamesItem(Segoe.FolderOpen, LoadNamesAsync));
        NamesButton.Flyout = names;

        Loaded += (sender, args) =>
        {
            Strings.Changed += ApplyText;
            ApplyText();
        };
        Unloaded += (sender, args) => Strings.Changed -= ApplyText;
        ApplyText();
    }

    internal RenameBatch Model { get; }

    /// <summary>The root of the XAML's text bindings.</summary>
    internal Catalogue Catalogue => Catalogue.Shared;

    /// <summary>
    /// Sets the text that code builds in the current language: the menus, the choices of Case and Digits, (Default) in
    /// Saved renames and the model's words. The rules, the list and the choices made stay.
    /// </summary>
    private void ApplyText()
    {
        Entries.Strings = Strings.Table;
        foreach (var (item, token, describe) in _placeholderItems)
            item.Text = Strings.Format("rename", "insert_item", token, describe());
        _typeName.Text = Strings.Get("rename", "type_new_name_item");
        _typeName.KeyboardAcceleratorTextOverride = Strings.ShortcutText(VirtualKey.F2);
        _useRule.Text = Strings.Get("rename", "use_rule");
        _moveUp.Text = Strings.Get("rename", "move_up");
        _moveUp.KeyboardAcceleratorTextOverride = Strings.ShortcutText(VirtualKey.Up, VirtualKeyModifiers.Menu);
        _moveDown.Text = Strings.Get("rename", "move_down");
        _moveDown.KeyboardAcceleratorTextOverride = Strings.ShortcutText(VirtualKey.Down, VirtualKeyModifiers.Menu);
        _remove.Text = Strings.Get("rename", "remove");
        _remove.KeyboardAcceleratorTextOverride = Strings.ShortcutText(VirtualKey.Delete);
        _editNames.Text = Strings.Get("rename", "edit_names_item");
        _loadNames.Text = Strings.Get("rename", "load_names_item");
        ToolTipService.SetToolTip(RulesToggle, Strings.WithShortcut(Strings.Get("rename", "rules_tip"),
            Strings.ShortcutText(VirtualKey.F, VirtualKeyModifiers.Control | VirtualKeyModifiers.Shift)));
        ShowChoices(CaseBox, [Strings.Get("rename", "case_unchanged"), Strings.Get("rename", "case_lower"),
            Strings.Get("rename", "case_upper"), Strings.Get("rename", "case_first_letter"),
            Strings.Get("rename", "case_each_word"), Strings.Get("rename", "case_title")], Model.CaseIndex);
        ShowChoices(DigitsBox, [.. DigitCounts, Strings.Get("rename", "digits_auto")], Model.DigitsIndex);
        ListSaved();
        Model.RefreshText();
    }

    // A new list clears the box's selection, which the model ignores, so the choice is selected again.
    private static void ShowChoices(ComboBox box, string[] choices, int selected)
    {
        box.ItemsSource = choices;
        box.SelectedIndex = selected;
    }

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
        NamesButton.Flyout?.Hide();
        SavedBox.IsDropDownOpen = false;
        foreach (var box in _historyBoxes)
            box.Box.IsDropDownOpen = false;
    }

    /// <summary>Puts the caret in the name mask with its text selected, as Total Commander's tool opens; the list takes
    /// the focus while the rules are hidden.</summary>
    internal bool FocusContent()
    {
        if (RulesBorder.Visibility != Visibility.Visible)
            return Entries.FocusRows(FocusState.Keyboard) || Entries.Focus(FocusState.Keyboard);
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
        if (RunStepKey(args))
            return;
        switch (args.Key)
        {
            // The table ignores Alt, so the page gives Alt+Up and Alt+Down their meaning, as in the operations list.
            case VirtualKey.Up or VirtualKey.Down when IsDown(VirtualKey.Menu):
                args.Handled = true;
                MoveCurrent(args.Key == VirtualKey.Up ? -1 : 1);
                break;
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
        if (RunStepKey(args))
            return;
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

    // Ctrl+Shift+F shows and hides the rules from anywhere on the page, as it does the Search page's filters.
    private void OnPageKeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (args.Key != VirtualKey.F || !IsDown(VirtualKey.Control) || !IsDown(VirtualKey.Shift) || IsDown(VirtualKey.Menu))
            return;
        args.Handled = true;
        ShowRules(RulesBorder.Visibility != Visibility.Visible);
    }

    /// <summary>Shows or hides the rules. Hidden with the focus in them, the focus goes to the list.</summary>
    private void ShowRules(bool show)
    {
        var focusInRules = false;
        for (var element = FocusManager.GetFocusedElement(XamlRoot) as DependencyObject; element is not null && !focusInRules;
             element = VisualTreeHelper.GetParent(element))
            focusInRules = element == RulesBorder;
        RulesBorder.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        RulesToggle.IsChecked = show;
        if (show || focusInRules)
            FocusContent();
    }

    /// <summary>F5 is Next step and F10 opens the names menu from the rules and the list, as in Total Commander's tool.</summary>
    private bool RunStepKey(KeyRoutedEventArgs args)
    {
        if (args.Key is not (VirtualKey.F5 or VirtualKey.F10) ||
            IsDown(VirtualKey.Shift) || IsDown(VirtualKey.Control) || IsDown(VirtualKey.Menu))
            return false;
        args.Handled = true;
        if (args.Key == VirtualKey.F5)
            Model.NextStep.Execute(null);
        else
            NamesButton.Flyout?.ShowAt(NamesButton);
        return true;
    }

    private static bool IsDown(VirtualKey key) =>
        (InputKeyboardSource.GetKeyStateForCurrentThread(key) & CoreVirtualKeyStates.Down) != 0;

    private void RenameFromBox() => Model.Rename.Execute(null);

    /// <summary>Moves the current row, keeps it current and leaves any column sort, because the order is now the person's.</summary>
    private void MoveCurrent(int offset)
    {
        if (Entries.Selection.Current is not RenameItem current || !Model.CanMove(current, offset))
            return;
        Model.Move(current, offset);
        if (Entries.Sort is not null)
            Entries.Sort = null;
        Entries.Selection = new Selection([current], current);
        Entries.ScrollIntoView(current);
        Entries.FocusRows(FocusState.Keyboard);
    }

    private void Forget(RenameField box, string text) => _ = Work.ObserveAsync(Model.ForgetAsync(box, text));

    private static MenuFlyoutItem NamesItem(string glyph, Func<Task> act)
    {
        var item = new MenuFlyoutItem { Icon = new FontIcon { Glyph = glyph } };
        item.Click += (_, _) => _ = Work.ObserveAsync(act());
        return item;
    }

    private async Task LoadNamesAsync()
    {
        if (_dialogs.IsOpen || XamlRoot?.ContentIslandEnvironment is not { } environment)
            return;
        var picker = new FileOpenPicker(environment.AppWindowId);
        picker.FileTypeFilter.Add(".txt");
        picker.FileTypeFilter.Add("*");
        if ((await picker.PickSingleFileAsync())?.Path is { } path)
            await EditNamesAsync(Model.ReadNamesFileAsync(path));
    }

    /// <summary>
    /// Shows the new names as one text, one per line, for the person to change, and gives each entry the name on its
    /// line. OK waits until there is one name for each entry.
    /// </summary>
    private async Task EditNamesAsync(Task<RenameNames?> reading)
    {
        if (_dialogs.IsOpen || await reading is not { } names || _dialogs.IsOpen)
            return;
        var box = new TextBox
        {
            Header = Strings.Get("rename", "new_names"), Text = names.Text, AccessKey = Strings.Get("rename", "new_names_key"),
            AcceptsReturn = true, TextWrapping = TextWrapping.NoWrap, IsSpellCheckEnabled = false, Height = 360,
        };
        ScrollViewer.SetHorizontalScrollBarVisibility(box, ScrollBarVisibility.Auto);
        ScrollViewer.SetVerticalScrollBarVisibility(box, ScrollBarVisibility.Auto);
        var dialog = new Dialog
        {
            Title = Strings.Get("rename", "edit_names_title"),
            Glyph = Segoe.Pencil,
            Content = box,
            PrimaryButtonText = Strings.Get("buttons", "ok"),
            PrimaryGlyph = Segoe.Check,
            PrimaryToolTip = Strings.Get("rename", "edit_names_ok_tip"),
        };
        // The dialog opens on its first one-line box; this dialog is for typing, so the names box takes the focus.
        dialog.Opened += (_, _) =>
        {
            box.Focus(FocusState.Programmatic);
            box.Select(0, 0);
        };
        box.TextChanged += (_, _) => Check();
        Check();
        if (await _dialogs.ShowAsync(dialog) == ContentDialogResult.Primary)
            await Model.SetNamesAsync(names, box.Text);

        void Check()
        {
            var problem = RenameBatch.DescribeNameCount(RenameBatch.CountNames(box.Text), names.Items.Length);
            dialog.IsPrimaryButtonEnabled = problem is null;
            dialog.Footer = problem is null ? null : new DialogFooter.Detail(problem);
        }
    }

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
            string[] items = [Strings.Get("rename", "default_saved"), .. Model.SavedNames];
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
            Header = Strings.Get("rename", "saved_name"), Text = Model.ChosenSaved ?? string.Empty,
            AccessKey = Strings.Get("rename", "saved_name_key"), IsSpellCheckEnabled = false, MaxLength = RenameRules.NameLimit,
        };
        var dialog = new Dialog
        {
            Title = Strings.Get("buttons", "save"),
            Glyph = Segoe.Save,
            Content = Lines(Line(Strings.Get("rename", "save_prompt"), "BodyTextStyle"), name),
            PrimaryButtonText = Strings.Get("buttons", "save"),
            PrimaryGlyph = Segoe.Save,
            PrimaryToolTip = Strings.Get("rename", "save_ok_tip"),
        };
        name.Loaded += (_, _) => name.SelectAll();
        name.TextChanged += (_, _) => Check();
        Check();
        if (await _dialogs.ShowAsync(dialog) != ContentDialogResult.Primary)
            return;
        var chosen = name.Text.Trim();
        if (Model.IsSaved(chosen) && !await ConfirmAsync(Strings.Get("buttons", "save"), Segoe.Save,
                Strings.Format("rename", "replace_saved_question", chosen), Strings.Get("buttons", "replace"),
                Strings.Get("rename", "replace_saved_tip")))
            return;
        await Model.SaveRulesAsync(chosen);

        void Check()
        {
            var valid = name.Text.Trim().Length > 0;
            dialog.IsPrimaryButtonEnabled = valid;
            dialog.Footer = valid ? null : new DialogFooter.Detail(Strings.Get("rename", "enter_name"));
        }
    }

    private async Task DeleteSavedAsync()
    {
        if (_dialogs.IsOpen || Model.ChosenSaved is not { } name)
            return;
        if (await ConfirmAsync(Strings.Get("buttons", "delete"), Segoe.Trash2,
                Strings.Format("rename", "delete_saved_question", name), Strings.Get("buttons", "delete"),
                Strings.Get("rename", "delete_saved_tip")))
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

    private MenuFlyout InsertMenu(HistoryBox box, (string Token, Func<string> Describe)[] placeholders)
    {
        var menu = new MenuFlyout();
        foreach (var (token, describe) in placeholders)
        {
            var item = new MenuFlyoutItem();
            item.Click += (_, _) => Insert(box, token);
            menu.Items.Add(item);
            _placeholderItems.Add((item, token, describe));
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

    private MenuFlyoutItem AddMenuItem(string glyph, Action act)
    {
        var item = new MenuFlyoutItem { Icon = new FontIcon { Glyph = glyph } };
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
        var name = new TextBox
        {
            Header = Strings.Get("rename", "new_name"), Text = original, AccessKey = Strings.Get("rename", "new_name_key"),
            IsSpellCheckEnabled = false,
        };
        var dialog = new Dialog
        {
            Title = Strings.Get("rename", "type_new_name_title"),
            Glyph = Segoe.Pencil,
            Content = Lines(Line(item.OldName, "SecondaryTextStyle"), name),
            PrimaryButtonText = Strings.Get("buttons", "ok"),
            PrimaryGlyph = Segoe.Check,
            PrimaryToolTip = Strings.Get("rename", "type_new_name_ok_tip"),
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
            dialog.Footer = valid ? null : name.Text.Length == 0 ? new DialogFooter.Detail(Strings.Get("rename", "enter_name"))
                : new DialogFooter.Detail(Strings.Get("rename", "invalid_name"));
        }
    }

    private async Task<bool> ConfirmUndoAsync(string question)
    {
        var dialog = new Dialog
        {
            Title = Strings.Get("buttons", "undo"),
            Glyph = Segoe.Undo2,
            Content = Lines(Line(question, "BodyTextStyle"),
                Line(Strings.Get("rename", "undo_keeps_changed"), "DescriptionTextStyle")),
            PrimaryButtonText = Strings.Get("buttons", "undo"),
            PrimaryGlyph = Segoe.Undo2,
            PrimaryToolTip = Strings.Get("rename", "undo_ok_tip"),
        };
        return await _dialogs.ShowAsync(dialog) == ContentDialogResult.Primary;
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
            Action<string> write, Func<ImmutableArray<string>> history, Action submit, Action<string> forget)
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
                if (args.Key == VirtualKey.Delete && box.IsDropDownOpen && IsDown(VirtualKey.Shift))
                {
                    if (Highlighted() is not { } text)
                        return;
                    args.Handled = true;
                    forget(text);
                    return;
                }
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

        // The arrow keys in the open list write the entry into the box (TakeChosen), so the box's text is the
        // highlighted entry unless the focus is on an item of the list.
        private string? Highlighted()
        {
            if (FocusManager.GetFocusedElement(Box.XamlRoot) is ComboBoxItem item && Box.ItemFromContainer(item) is string chosen)
                return chosen;
            return Editor?.Text is { } typed && _history().Contains(typed) ? typed : null;
        }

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
