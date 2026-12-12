using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.Windows.Storage.Pickers;
using Syno.SyCo.Commands;
using Syno.SyCo.Models;
using Syno.SyCo.Services;
using Syno.SyCo.ViewModels;
using Windows.System;
using Windows.UI.Core;

namespace Syno.SyCo.Views;

/// <summary>
/// The tree of the favorites edit dialog, the buttons that change it, and the fields of the selected entry. In the tree,
/// Insert adds a favorite, Delete removes the entry, F2 goes to its title, and Alt with an arrow moves it.
/// </summary>
public sealed partial class FavoritesEditor : UserControl
{
    private readonly FavoritesDraft _draft;
    private readonly string _newFolder;
    private FavoriteItem? _item;

    // The entry that takes the selection and the keyboard once the tree has laid out its row.
    private FavoriteItem? _next;

    /// <param name="folder">The folder a new favorite starts with; null when the active panel shows none.</param>
    internal FavoritesEditor(FavoritesDraft draft, string? folder)
    {
        InitializeComponent();
        _draft = draft;
        _newFolder = folder ?? string.Empty;
        TitleBox.MaxLength = FavoriteTree.TitleLimit;
        SetTip(AddButton, Strings.Get("favorites", "add_tip"), new(VirtualKey.Insert));
        SetTip(DeleteButton, Strings.Get("favorites", "delete_tip"), new(VirtualKey.Delete));
        SetTip(UpButton, Strings.Get("favorites", "up_tip"), new(VirtualKey.Up, VirtualKeyModifiers.Menu));
        SetTip(DownButton, Strings.Get("favorites", "down_tip"), new(VirtualKey.Down, VirtualKeyModifiers.Menu));
        SetTip(InButton, Strings.Get("favorites", "in_tip"), new(VirtualKey.Right, VirtualKeyModifiers.Menu));
        SetTip(OutButton, Strings.Get("favorites", "out_tip"), new(VirtualKey.Left, VirtualKeyModifiers.Menu));

        Tree.ItemsSource = draft.Items;
        Tree.SelectionChanged += (_, _) =>
        {
            _item = Tree.SelectedItem as FavoriteItem;
            ShowItem();
        };
        Tree.PreviewKeyDown += OnTreeKey;
        draft.Changed += ShowActions;
        AddButton.Click += (_, _) => AddFavorite();
        GroupButton.Click += (_, _) =>
        {
            if (_draft.Add(FavoriteKind.Group, _item) is { } group)
                Select(group, TitleBox);
        };
        SeparatorButton.Click += (_, _) => Select(_draft.Add(FavoriteKind.Separator, _item) ?? _item);
        DeleteButton.Click += (_, _) => Delete();
        UpButton.Click += (_, _) => Move(_draft.MoveUp);
        DownButton.Click += (_, _) => Move(_draft.MoveDown);
        InButton.Click += (_, _) => Move(_draft.MoveIn);
        OutButton.Click += (_, _) => Move(_draft.MoveOut);
        TitleBox.TextChanged += (_, _) =>
        {
            if (_item is { } item && TitleBox.Text != item.Title)
                _draft.Rename(item, TitleBox.Text);
        };
        FolderBox.TextChanged += (_, _) =>
        {
            if (_item is not { } item || FolderBox.Text == item.Folder)
                return;
            var title = item.Title;
            _draft.ChangeFolder(item, FolderBox.Text);
            if (item.Title != title)
                TitleBox.Text = item.Title;
        };
        BrowseButton.Click += (_, _) => _ = Work.ObserveAsync(BrowseAsync());
        ShowActions();
    }

    /// <summary>The root of the XAML's text bindings.</summary>
    internal Catalogue Catalogue => Catalogue.Shared;

    public static string TextOf(bool isSeparator, string title) =>
        isSeparator ? Strings.Get("favorites", "separator") : title;

    public static string GlyphOf(bool isGroup, bool isSeparator) =>
        isGroup ? Segoe.Folder : isSeparator ? Segoe.Minus : Segoe.Star;

    /// <summary>Puts the keyboard on the first entry, or on Add while there is none.</summary>
    internal void Start()
    {
        if (_draft.Items is [var first, ..])
            Select(first);
        else
            AddButton.Focus(FocusState.Programmatic);
    }

    private static void SetTip(UIElement button, string tip, Shortcut key) =>
        ToolTipService.SetToolTip(button, Strings.WithShortcut(tip, Strings.ShortcutText(key)));

    private void ShowItem()
    {
        TitleBox.Text = _item?.Title ?? string.Empty;
        FolderBox.Text = _item?.Folder ?? string.Empty;
        TitleBox.IsEnabled = _item is { IsSeparator: false };
        FolderBox.IsEnabled = BrowseButton.IsEnabled = _item is { Kind: FavoriteKind.Favorite };
        ShowActions();
    }

    private void ShowActions()
    {
        AddButton.IsEnabled = SeparatorButton.IsEnabled = _draft.CanAdd;
        GroupButton.IsEnabled = _draft.CanAddGroup(_item);
        DeleteButton.IsEnabled = _item is not null;
        UpButton.IsEnabled = _item is { } up && _draft.CanMoveUp(up);
        DownButton.IsEnabled = _item is { } down && _draft.CanMoveDown(down);
        InButton.IsEnabled = _item is { } inner && _draft.CanMoveIn(inner);
        OutButton.IsEnabled = _item is { } outer && FavoritesDraft.CanMoveOut(outer);
    }

    /// <summary>Selects the entry and puts the keyboard on its row, or on <paramref name="focus"/> when one is given.</summary>
    private void Select(FavoriteItem? item, Control? focus = null)
    {
        _item = _next = item;
        ShowItem();
        if (item is null)
        {
            AddButton.Focus(FocusState.Programmatic);
            return;
        }
        // The row of an entry that was added or moved exists only after the tree's next layout.
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            if (_next is not { } next)
                return;
            Tree.SelectedItem = next;
            var row = Tree.ContainerFromItem(next) as Control;
            row?.StartBringIntoView();
            (focus ?? row ?? Tree).Focus(FocusState.Keyboard);
        });
    }

    private void AddFavorite() => Select(
        _draft.Add(FavoriteKind.Favorite, _item, FavoriteTree.TitleFor(_newFolder), _newFolder) ?? _item);

    private void Delete()
    {
        if (_item is { } item)
            Select(_draft.Delete(item));
    }

    private void Move(Action<FavoriteItem> move)
    {
        if (_item is not { } item)
            return;
        move(item);
        Select(item);
    }

    private void OnTreeKey(object sender, KeyRoutedEventArgs args)
    {
        Action? act = (args.Key, IsDown(VirtualKey.Menu)) switch
        {
            (VirtualKey.Insert, false) => AddFavorite,
            (VirtualKey.Delete, false) => Delete,
            (VirtualKey.F2, false) => EditTitle,
            (VirtualKey.Up, true) => () => Move(_draft.MoveUp),
            (VirtualKey.Down, true) => () => Move(_draft.MoveDown),
            (VirtualKey.Right, true) => () => Move(_draft.MoveIn),
            (VirtualKey.Left, true) => () => Move(_draft.MoveOut),
            _ => null
        };
        if (act is null)
            return;
        args.Handled = true;
        act();
    }

    private void EditTitle()
    {
        if (TitleBox.Focus(FocusState.Keyboard))
            TitleBox.SelectAll();
    }

    private async Task BrowseAsync()
    {
        if (XamlRoot?.ContentIslandEnvironment is not { } environment)
            return;
        // A library or another shell folder has no path to open.
        if ((await new FolderPicker(environment.AppWindowId).PickSingleFolderAsync())?.Path is not { Length: > 0 } picked)
            return;
        FolderBox.Text = picked;
        FolderBox.Focus(FocusState.Programmatic);
    }

    private static bool IsDown(VirtualKey key) =>
        (InputKeyboardSource.GetKeyStateForCurrentThread(key) & CoreVirtualKeyStates.Down) != 0;
}
