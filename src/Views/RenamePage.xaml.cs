using System.ComponentModel;
using System.Runtime.InteropServices;
using Kit.Controls;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Syno.SyCo.Services;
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
        ("[S]", "The size in bytes"),
        ("[X]", "The text on the clipboard"),
        ("[U]", "Uppercase from here on"),
        ("[L]", "Lowercase from here on"),
        ("[F]", "First letter of each word uppercase from here on"),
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

    private readonly Dialogs _dialogs;
    private readonly MenuFlyout _rowMenu = new();
    private readonly MenuFlyoutItem _useRule;
    private long _shownList;

    internal RenamePage(Operations operations, Dialogs dialogs)
    {
        _dialogs = dialogs;
        Model = new RenameBatch(operations.RenameAsync, operations.UndoRenameAsync, ConfirmUndoAsync, ReadClipboardAsync);
        InitializeComponent();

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

        NameInsert.Flyout = InsertMenu(NameBox, NamePlaceholders);
        ExtensionInsert.Flyout = InsertMenu(ExtensionBox, ExtensionPlaceholders);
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
    }

    /// <summary>Puts the caret in the name mask with its text selected, as Total Commander's tool opens.</summary>
    internal bool FocusContent()
    {
        if (!NameBox.Focus(FocusState.Keyboard))
            return false;
        NameBox.SelectAll();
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

    // Bubbling, so a button, a combo box and a number box take their own Enter first.
    private void OnRulesKeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (args.Key != VirtualKey.Enter)
            return;
        args.Handled = true;
        Model.Rename.Execute(null);
    }

    private void RemoveSelected()
    {
        var removed = Entries.Selection.Items.OfType<RenameItem>().ToList();
        Model.Remove(removed);
        if (removed.Count != 0)
            Entries.FocusRows(FocusState.Keyboard);
    }

    private MenuFlyout InsertMenu(TextBox box, (string Token, string Text)[] placeholders)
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
    private static void Insert(TextBox box, string token)
    {
        var start = box.SelectionStart;
        box.Text = box.Text.Remove(start, box.SelectionLength).Insert(start, token);
        box.Select(start + token.Length, 0);
        box.Focus(FocusState.Programmatic);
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
}
