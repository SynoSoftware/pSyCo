using System.Collections.Immutable;
using System.ComponentModel;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Syno.Files;
using Syno.SyCo.Models;
using Syno.SyCo.Services;
using Syno.SyCo.ViewModels;
using Windows.System;
using Windows.UI.Core;
using Column = Syno.TableView.Column;
using ColumnLayout = Syno.TableView.ColumnLayout;
using ItemInvokedEventArgs = Syno.TableView.ItemInvokedEventArgs;
using SortDirection = Syno.TableView.SortDirection;

namespace Syno.SyCo.Views;

public sealed partial class FolderPanel : UserControl
{
    private readonly Tab _tab;
    private readonly PanelSummary _summary = new();
    private bool _summaryRecountQueued;
    private bool _isShown = true;
    private VirtualKey _lastKey;
    private MenuFlyoutItem? _driveStatus;
    private MenuFlyout? _placesMenu;
    private PanelSearch? _shownSearch;

    public FolderPanel(Tab tab)
    {
        _tab = tab;
        InitializeComponent();
        PathBox.Text = tab.Path;
        Listing.Schema<EntryRow>().Key(row => (row.Folder, row.Name))
            .SortKey(ColumnOf(EntryColumn.Name), EntrySort.Name, EntrySort.TextOrder)
            .SortKey(ColumnOf(EntryColumn.Extension), EntrySort.Extension, EntrySort.TextOrder)
            .SortKey(ColumnOf(EntryColumn.Size), EntrySort.Size)
            .SortKey(ColumnOf(EntryColumn.Modified), EntrySort.Modified);
        if (tab.Columns is { } columns)
            Listing.Layout = new ColumnLayout(columns.Order, columns.Shown, tab.Sort?.Column.ToString(),
                tab.Sort is { Descending: true } ? SortDirection.Descending : SortDirection.Ascending);
        else if (tab.Sort is { } sort)
            Listing.Sort = new Syno.TableView.Sort(ColumnOf(sort.Column),
                sort.Descending ? SortDirection.Descending : SortDirection.Ascending);
        Listing.LayoutChanged += (_, _) =>
        {
            tab.Sort = Listing.Sort is { } shown && Enum.TryParse<EntryColumn>(shown.Column.Id, out var column)
                ? new EntrySort(column, shown.Direction == SortDirection.Descending) : null;
            tab.Columns = SavedColumns(Listing.Layout);
        };
        tab.QuickSearch.Changed += (_, _) => ShowSummary();
        ListingFrame.PreviewKeyDown += OnTypingKey;
        Listing.CharacterReceived += OnCharacter;
        Listing.LosingFocus += (_, args) =>
        {
            if (args.NewFocusedElement is not DependencyObject next || !IsWithin(next, Listing))
                tab.QuickSearch.Close();
        };
        Listing.AddHandler(UIElement.PointerPressedEvent,
            new PointerEventHandler((_, _) => tab.QuickSearch.Close()), true);
        tab.PropertyChanged += OnTabChanged;
        tab.HistoryChanged += (_, _) => ShowDrive();
        tab.SizesChanged += OnSizesChanged;
        tab.RevealRequested += OnRevealRequested;
        tab.MarksRequested += (_, marks) => Listing.Selection = new(marks, Listing.Selection.Current);
        tab.SortRequested += (_, sort) => SortBy(sort);
        PathBox.QuerySubmitted += (_, args) => Work.ObserveAsync(SubmitPathAsync(args.QueryText));
        PathBox.PreviewKeyDown += OnPathKeyDown;
        Listing.ItemInvoked += OpenEntry;
        Listing.ItemContextRequested += (_, request) => EntryMenuRequested?.Invoke(request.Target, request.Position);
        // The table leaves a request from its empty area unhandled, so it reaches the listing.
        Listing.ContextRequested += (_, args) =>
        {
            if (args.Handled)
                return;
            args.Handled = true;
            FolderAreaMenuRequested?.Invoke(Listing, args.TryGetPosition(Listing, out var point) ? point : null);
        };
        Listing.SelectionChanged += (_, selection) =>
        {
            tab.SetMarksAndFocus(selection.Items, selection.Current as EntryRow);
            _summary.SetMarks(selection.Items);
            ShowSummary();
        };
        StopSizing.Click += (_, _) => tab.StopMeasuring();
        Listing.RealizedItemsChanged += (_, items) => ObserveVisibleRows(items);
        Listing.PreviewKeyDown += OnListKeyDown;
        FileDragSource.Attach(Listing, DragPaths);
        FolderDropTarget.Attach(tab, Listing, ListingFrame, DropHighlight,
            (kind, paths, folder) => FilesDropped?.Invoke(kind, paths, folder));
        DriveMenu.Opening += (_, _) => OpenDriveMenu();
        DriveMenu.Closed += (_, _) => _driveStatus = null;
    }

    private void ShowDrive()
    {
        if (_tab.Root is not { } root)
            return;

        var caption = root.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\" : root.TrimEnd('\\');
        if (!Equals(Locations.Content, caption))
            Locations.Content = caption;
    }

    internal event EventHandler<KeyRoutedEventArgs>? ListKeyDown;

    /// <summary>A row asks for its menu, at a point of that row or, from the keyboard, at the row.</summary>
    internal event Action<FrameworkElement, Windows.Foundation.Point?>? EntryMenuRequested;

    /// <summary>The listing's empty area asks for the folder's menu, at a point of the listing or, from the keyboard, at the listing.</summary>
    internal event Action<FrameworkElement, Windows.Foundation.Point?>? FolderAreaMenuRequested;

    /// <summary>Files dropped on the listing are to be copied or moved into the folder.</summary>
    internal event Action<FileOperationKind, IReadOnlyList<string>, string>? FilesDropped;
    internal Tab Tab => _tab;

    /// <summary>A drag carries the entries the file commands act on, when the pressed row is among them.</summary>
    private IReadOnlyList<string> DragPaths(object row) =>
        Listing.Selection.Items.Contains(row) && _tab.CaptureSelection() is { } snapshot
            ? snapshot.SelectedPaths(CancellationToken.None) : [];

    internal void SetSide(Side side)
    {
        AutomationProperties.SetName(Locations, $"{side} drives and recent folders");
        AutomationProperties.SetName(PathBox, $"{side} folder path");
        // The box copies its name to its inner text box once, so a swap of the panels renames that too.
        if (Descendant<TextBox>(PathBox) is { } text)
            AutomationProperties.SetName(text, $"{side} folder path");
        AutomationProperties.SetName(Listing, $"{side} folder listing");
        AutomationProperties.SetName(StopSizing,
            $"Stop calculating folder sizes in the {side.ToString().ToLowerInvariant()} panel");
    }

    internal Task LoadAsync() => _tab.NavigateAsync(_tab.Path);

    /// <summary>
    /// Focus the cursor row. The table draws no cursor of its own: the row's focus visual shows
    /// it, and Windows draws that visual only for keyboard focus.
    /// </summary>
    internal bool FocusListing() => Listing.FocusRows(FocusState.Keyboard) || Listing.Focus(FocusState.Keyboard)
        || PathBox.Focus(FocusState.Keyboard);

    /// <summary>Puts the caret in the path box with the path selected, so typing replaces it.</summary>
    internal void EditPath()
    {
        if (PathBox.Focus(FocusState.Keyboard) && Descendant<TextBox>(PathBox) is { } text)
            text.SelectAll();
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

    internal void SetShown(bool shown)
    {
        _isShown = shown;
        if (!shown)
        {
            _tab.StopMeasuring();
            _driveStatus = null;
            DriveMenu.Hide();
            _placesMenu?.Hide();
        }
        ObserveVisibleRows(Listing.RealizedItems);
    }

    internal void ShowActive(bool isActive) =>
        AutomationProperties.SetItemStatus(Listing, isActive ? "Active panel" : string.Empty);

    /// <summary>When the typed folder opens, the cursor returns to its listing, as in Explorer.</summary>
    private async Task SubmitPathAsync(string path)
    {
        if (await _tab.NavigateAsync(path) && IsFocusWithin(PathBox))
        {
            PathBox.Text = _tab.Path;
            FocusListing();
        }
    }

    /// <summary>Esc puts back the current folder's path and returns to the listing, as Esc in the command line does.</summary>
    private void OnPathKeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (args.Key != VirtualKey.Escape)
            return;

        args.Handled = true;
        PathBox.Text = _tab.Path;
        FocusListing();
    }

    private bool IsFocusWithin(UIElement area) =>
        FocusManager.GetFocusedElement(XamlRoot) is DependencyObject focused && IsWithin(focused, area);

    private static bool IsWithin(DependencyObject element, UIElement area)
    {
        for (DependencyObject? node = element; node is not null; node = VisualTreeHelper.GetParent(node))
        {
            if (ReferenceEquals(node, area))
                return true;
        }
        return false;
    }

    private Column ColumnOf(EntryColumn column) =>
        Listing.Columns.First(candidate => candidate.Id == column.ToString());

    /// <summary>
    /// Sorts through the table's own property, as a header click does, so the header shows the mark. The table sorts
    /// only by a shown column, so a hidden one shows first.
    /// </summary>
    private void SortBy(EntrySort sort)
    {
        var column = ColumnOf(sort.Column);
        var layout = Listing.Layout;
        var id = column.Id!;
        if (!(layout.VisibilityOverrides.TryGetValue(id, out var visible) ? visible : column.IsVisible))
            Listing.Layout = layout with
            {
                VisibilityOverrides = new Dictionary<string, bool>(layout.VisibilityOverrides, StringComparer.Ordinal) { [id] = true }
            };
        Listing.Sort = new Syno.TableView.Sort(column, sort.Descending ? SortDirection.Descending : SortDirection.Ascending);
    }

    /// <summary>The columns the panel keeps across restarts. Folder shows exactly while the panel shows search results, so it is left out.</summary>
    private PanelColumns SavedColumns(ColumnLayout layout)
    {
        var shown = ImmutableDictionary.CreateBuilder<string, bool>(StringComparer.Ordinal);
        foreach (var column in Listing.Columns)
        {
            if (column.Id is { } id && !ReferenceEquals(column, FolderColumn))
                shown[id] = layout.VisibilityOverrides.TryGetValue(id, out var visible) ? visible : column.IsVisible;
        }
        return new PanelColumns([.. layout.Order], shown.ToImmutable());
    }

    /// <summary>
    /// Search results and the folder are different lists, so the next rows replace the shown ones whole, from the
    /// top. The Folder column shows while the results do.
    /// </summary>
    private void ShowSearch()
    {
        var search = _tab.Search;
        if (ReferenceEquals(search, _shownSearch))
            return;
        var wasSearching = _shownSearch is not null;
        _shownSearch = search;
        Listing.Withdraw();
        var searching = search is not null;
        if (searching == wasSearching)
            return;
        var layout = Listing.Layout;
        var shown = new Dictionary<string, bool>(layout.VisibilityOverrides, StringComparer.Ordinal) { [FolderColumn.Id!] = searching };
        Listing.Layout = layout with { VisibilityOverrides = shown };
    }

    /// <summary>
    /// The keys of an open quick search, before the table takes them: Backspace and Space edit the text,
    /// Up and Down go to the other matches, Esc ends it. A key that acts elsewhere ends it and then acts.
    /// With no quick search, Esc shows the entries a filter hides; then it stops a search in the panel, and then it
    /// shows the folder again.
    /// </summary>
    private void OnTypingKey(object sender, KeyRoutedEventArgs args)
    {
        _lastKey = args.Key;
        var search = _tab.QuickSearch;
        var plain = !IsDown(VirtualKey.Control) && !IsDown(VirtualKey.Menu);
        if (search.Mode == QuickSearchMode.Closed)
        {
            if (args.Key != VirtualKey.Escape || !plain)
                return;
            if (_tab.Filter is not null)
                _tab.ClearFilter();
            else if (_tab.Search is { State: PanelSearchState.Searching } running)
                running.Stop();
            else if (_tab.Search is not null)
                _tab.EndSearch();
            else
                return;
            args.Handled = true;
            return;
        }

        switch (args.Key)
        {
            case VirtualKey.Escape:
                search.Cancel();
                break;
            case VirtualKey.Back when plain:
                ShowCursor(search.Erase());
                break;
            case VirtualKey.Space when plain:
                ShowCursor(search.Type(' '));
                break;
            case VirtualKey.Up or VirtualKey.Down when plain && search.Mode == QuickSearchMode.Jump:
                ShowCursor(search.Step(_tab.Current, forward: args.Key == VirtualKey.Down));
                break;
            default:
                if (EndsTyping(args.Key))
                    search.Close();
                return;
        }
        args.Handled = true;
    }

    private static bool EndsTyping(VirtualKey key) => key is VirtualKey.Enter or VirtualKey.Tab or VirtualKey.Left
        or VirtualKey.Right or VirtualKey.PageUp or VirtualKey.PageDown or VirtualKey.Home or VirtualKey.End
        or VirtualKey.Insert or VirtualKey.Delete or VirtualKey.Application or VirtualKey.Add or VirtualKey.Subtract
        or VirtualKey.Multiply or VirtualKey.Divide || (int)key is >= (int)VirtualKey.F1 and <= (int)VirtualKey.F24;

    /// <summary>
    /// A typed character starts or extends quick search. Space is typed by <see cref="OnTypingKey"/>, because the
    /// table marks with it. Ctrl or Alt alone with a key is a command, and AltGr, which is both, types. The number
    /// pad's operators are the selection commands.
    /// </summary>
    private void OnCharacter(UIElement sender, CharacterReceivedRoutedEventArgs args)
    {
        var character = args.Character;
        if (char.IsControl(character) || character == ' ' || IsDown(VirtualKey.Control) != IsDown(VirtualKey.Menu) ||
            _lastKey is VirtualKey.Add or VirtualKey.Subtract or VirtualKey.Multiply or VirtualKey.Divide)
            return;

        args.Handled = true;
        ShowCursor(_tab.QuickSearch.Type(character));
    }

    private void ShowCursor(EntryRow? row)
    {
        if (row is null)
            return;
        Listing.ScrollIntoView(row);
        Listing.Selection = new(Listing.Selection.Items, row);
        // Setting the cursor does not move keyboard focus, and a reveal can arrive after the
        // table has placed focus on another row of the new listing.
        if (IsFocusWithin(Listing))
            FocusListing();
    }

    private void OpenEntry(object? sender, ItemInvokedEventArgs args)
    {
        if (args.Item is EntryRow row)
            _ = Work.ObserveAsync(_tab.OpenAsync(row));
    }

    private void OnListKeyDown(object sender, KeyRoutedEventArgs args)
    {
        // Ctrl+PgUp goes up, as in Total Commander; the table would otherwise take it as a page move.
        var goesUp = args.Key == VirtualKey.Back || args.Key == VirtualKey.PageUp && IsDown(VirtualKey.Control)
            && !IsDown(VirtualKey.Shift) && !IsDown(VirtualKey.Menu);
        if (goesUp && (_tab.Search is not null || _tab.Parent is { Length: > 0 }))
        {
            args.Handled = true;
            _ = Work.ObserveAsync(_tab.UpAsync());
            return;
        }
        ListKeyDown?.Invoke(this, args);
    }

    private static bool IsDown(VirtualKey key) =>
        (InputKeyboardSource.GetKeyStateForCurrentThread(key) & CoreVirtualKeyStates.Down) != 0;

    private void OnTabChanged(object? sender, PropertyChangedEventArgs args)
    {
        switch (args.PropertyName)
        {
            case nameof(Tab.Path):
                PathBox.Text = _tab.Path;
                break;
            case nameof(Tab.Rows):
                Listing.ItemsSource = _tab.Rows;
                _summary.SetRows(_tab.Rows, _tab.HiddenCount);
                _summary.SetMarks(Listing.Selection.Items);
                ShowSummary();
                break;
            case nameof(Tab.Search):
                ShowSearch();
                ShowSummary();
                break;
            case nameof(Tab.FreeBytes):
                FreeSpace.Text = _tab.FreeBytes is { } free ? $"{ByteSize.Format(free)} free" : string.Empty;
                break;
            case nameof(Tab.Message):
                Status.Text = _tab.Message ?? string.Empty;
                Status.Visibility = _tab.Message is null ? Visibility.Collapsed : Visibility.Visible;
                break;
            case nameof(Tab.IsMeasuring):
                if (!_tab.IsMeasuring && _isShown && StopSizing.FocusState != FocusState.Unfocused)
                    FocusListing();
                Sizing.Visibility = _tab.IsMeasuring ? Visibility.Visible : Visibility.Collapsed;
                break;
        }
    }

    private void OnRevealRequested(object? sender, EntryRow row)
    {
        if (_isShown)
            ShowCursor(row);
    }

    internal void ShowLocations(FolderMenu kind, Commander commander)
    {
        _placesMenu?.Hide();
        if (kind == FolderMenu.Drives)
        {
            DriveMenu.ShowAt(Locations);
            return;
        }

        var menu = new MenuFlyout { Placement = FlyoutPlacementMode.BottomEdgeAlignedLeft };
        _placesMenu = menu;
        menu.Closed += (_, _) =>
        {
            if (_placesMenu == menu)
                _placesMenu = null;
        };
        if (kind == FolderMenu.History)
        {
            var history = _tab.History;
            for (var index = history.Length - 1; index >= 0; index--)
            {
                var entry = index;
                var item = ActionItem(history[index], () =>
                {
                    if (_tab.History == history)
                        _ = Work.ObserveAsync(_tab.GoToHistoryAsync(entry));
                });
                if (index == _tab.HistoryIndex)
                {
                    item.Icon = new SymbolIcon(Symbol.Accept);
                    AutomationProperties.SetItemStatus(item, "Current folder");
                }
                menu.Items.Add(item);
            }
            if (menu.Items.Count == 0)
                menu.Items.Add(new MenuFlyoutItem { Text = "No folder history yet", IsEnabled = false });
        }
        else
        {
            var path = _tab.HasFolder ? _tab.Path : null;
            var favorites = commander.Favorites;
            var isFavorite = path is not null && favorites.Contains(path);
            var action = path is null ? "Open a folder to add it" : isFavorite ? "Remove current folder" : "Add current folder";
            var toggle = ActionItem(action, () =>
            {
                if (path is not null)
                    commander.ToggleFavorite(path);
            });
            toggle.IsEnabled = path is not null && (isFavorite || favorites.Length < ViewState.FavoriteLimit);
            if (!toggle.IsEnabled && path is not null)
                toggle.Text = "Favorites is full";
            menu.Items.Add(toggle);
            if (!favorites.IsEmpty)
            {
                menu.Items.Add(new MenuFlyoutSeparator());
                foreach (var favorite in favorites)
                    menu.Items.Add(FolderItem(favorite));
            }
        }
        menu.ShowAt(Locations);
    }

    private void OpenDriveMenu()
    {
        DriveMenu.Items.Clear();
        var status = new MenuFlyoutItem { Text = "Finding drives…", IsEnabled = false };
        _driveStatus = status;
        DriveMenu.Items.Add(status);
        var accessKey = 1;
        foreach (var path in _tab.Recent)
        {
            if (_tab.HasFolder && path == _tab.Path)
                continue;
            if (accessKey == 1)
                DriveMenu.Items.Add(new MenuFlyoutSeparator());
            var item = FolderItem(path);
            item.AccessKey = (accessKey % 10).ToString(System.Globalization.CultureInfo.InvariantCulture);
            DriveMenu.Items.Add(item);
            if (accessKey++ == ViewState.RecentLimit)
                break;
        }
        _ = Work.ObserveAsync(FillDrivesAsync(status));
    }

    private async Task FillDrivesAsync(MenuFlyoutItem status)
    {
        string[] drives;
        try
        {
            drives = await Task.Run(Directory.GetLogicalDrives);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            if (_driveStatus == status)
                status.Text = "Couldn’t list drives";
            return;
        }
        if (_driveStatus != status)
            return;
        if (drives.Length == 0)
        {
            status.Text = "No drives available";
            return;
        }

        var root = _tab.Root;
        for (var index = 0; index < drives.Length; index++)
        {
            var drive = drives[index];
            var item = FolderItem(drive);
            item.AccessKey = drive[..1];
            if (string.Equals(root, drive, StringComparison.OrdinalIgnoreCase))
            {
                item.Icon = new SymbolIcon(Symbol.Accept);
                AutomationProperties.SetItemStatus(item, "Current drive");
            }
            DriveMenu.Items.Insert(index, item);
        }
        DriveMenu.Items.Remove(status);
    }

    private MenuFlyoutItem FolderItem(string path) =>
        ActionItem(path, () => _ = Work.ObserveAsync(_tab.NavigateAsync(path)));

    private static MenuFlyoutItem ActionItem(string caption, Action action)
    {
        var item = new MenuFlyoutItem { Text = caption };
        item.Click += (_, _) => action();
        return item;
    }

    private void ObserveVisibleRows(IReadOnlyList<object> rows)
    {
        if (!_isShown)
        {
            _tab.SetVisibleFolders([]);
            return;
        }
        var names = new List<string>(Math.Min(rows.Count, Folders.VisibleSizeLimit));
        foreach (var item in rows)
        {
            if (item is EntryRow { Entry.IsDirectory: true } row)
                names.Add(row.Name);
            if (names.Count == Folders.VisibleSizeLimit)
                break;
        }
        _tab.SetVisibleFolders(names);
    }

    /// <summary>
    /// The status line, which an open quick search takes over with its text. Search results say so, and how to leave them.
    /// </summary>
    private void ShowSummary()
    {
        var search = _tab.QuickSearch;
        var counts = _tab.Search is { } found ? found.Describe(_summary.Text) : _summary.Text;
        var text = search.Mode switch
        {
            QuickSearchMode.Jump => $"Find: {search.Text}",
            QuickSearchMode.Filter => $"Filter: {search.Text} · {counts}",
            _ => counts
        };
        if (Summary.Text != text)
            Summary.Text = text;
    }

    private void OnSizesChanged(object? sender, IReadOnlyList<EntryRow> rows)
    {
        // Sizes can arrive one folder at a time, so many arrivals share one recount.
        if (!_summaryRecountQueued)
            _summaryRecountQueued = DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
            {
                _summaryRecountQueued = false;
                _summary.RefreshSizes();
                ShowSummary();
            });
        if (ReferenceEquals(Listing.Sort?.Column, ColumnOf(EntryColumn.Size)))
            Listing.RefreshView(rows);
    }
}
