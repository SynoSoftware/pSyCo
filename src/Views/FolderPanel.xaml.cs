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
using Syno.Index;
using Syno.SyCo.Models;
using Syno.SyCo.Services;
using Syno.SyCo.ViewModels;
using Windows.System;
using Windows.UI.Core;
using Column = Syno.TableView.Column;
using ColumnLayout = Syno.TableView.ColumnLayout;
using ItemInvokedEventArgs = Syno.TableView.ItemInvokedEventArgs;
using PathSegment = Syno.SyCo.Models.PathSegment;
using SortDirection = Syno.TableView.SortDirection;

namespace Syno.SyCo.Views;

public sealed partial class FolderPanel : UserControl
{
    private readonly Tab _tab;
    private readonly PanelSummary _summary = new();
    private bool _summaryRecountQueued;
    // The tab's activity as the panel last applied it.
    private bool _isShown;
    private VirtualKey _lastKey;
    // The cursor's row before a plain Up reached the table; null for any other key.
    private object? _upFrom;
    private MenuFlyoutItem? _driveStatus;
    private MenuFlyout? _placesMenu;
    private PanelSearch? _shownSearch;
    private Side? _side;
    private bool _isActive;
    // The language the panel's text is in, so loading again rewords the rows only after a change of language.
    private string? _language;
    // What the path bar shows, split from the tab's path each time it changes.
    private PathSegment[] _segments = [];

    // The ids of the chosen columns that the panel hides because it is too narrow for them.
    private ImmutableHashSet<string> _hiddenForRoom = [];

    /// <summary>The table's fill leaves a name or folder column with content no less than this.</summary>
    private const double NarrowestFlexibleColumn = 150;

    /// <summary>The most subfolders a segment's menu lists beside the one on the path; it counts the rest.</summary>
    private const int SubfolderLimit = 50;

    public FolderPanel(Tab tab)
    {
        _tab = tab;
        _isShown = tab.IsActive;
        InitializeComponent();
        ShowSegments();
        ShowPathArea(editing: false);
        Listing.Schema<EntryRow>().Key(row => (row.Folder, row.Name))
            .SortKey(ColumnOf(EntryColumn.Name), EntrySort.Name, EntrySort.TextOrder)
            .SortKey(ColumnOf(EntryColumn.Extension), EntrySort.Extension, EntrySort.TextOrder)
            .SortKey(ColumnOf(EntryColumn.Size), EntrySort.Size)
            .SortKey(ColumnOf(EntryColumn.Modified), EntrySort.Modified)
            .SortKey(CreatedColumn, EntrySort.Created)
            .SortKey(GroupColumn, EntrySort.Group)
            .SortKey(FilesColumn, EntrySort.Files, emptyLast: true)
            .SortKey(FoldersColumn, EntrySort.Folders, emptyLast: true)
            .SortKey(WritesColumn, EntrySort.Writes, emptyLast: true)
            .SortKey(WrittenColumn, EntrySort.Written, emptyLast: true);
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
            // A column the person or a sort shows again is no longer hidden, until the panel's width changes.
            var layout = Listing.Layout;
            _hiddenForRoom = _hiddenForRoom.Except(Listing.Columns.Where(each => IsShown(layout, each)).Select(each => each.Id!));
            tab.Columns = SavedColumns(layout);
            // A shown Writes column asks about the files on screen too.
            ObserveVisibleRows(Listing.RealizedItems);
        };
        Listing.SizeChanged += (_, args) =>
        {
            if (args.NewSize.Width != args.PreviousSize.Width)
                FitColumnsToPanel();
        };
        tab.QuickSearch.Changed += (_, _) => ShowSummary();
        ListingFrame.PreviewKeyDown += OnTypingKey;
        Listing.CharacterReceived += OnCharacter;
        Listing.LosingFocus += (_, args) =>
        {
            if (args.NewFocusedElement is not DependencyObject next || !VisualTree.IsWithin(next, Listing))
                tab.QuickSearch.Close();
        };
        Listing.AddHandler(UIElement.PointerPressedEvent,
            new PointerEventHandler((_, _) => tab.QuickSearch.Close()), true);
        tab.PropertyChanged += OnTabChanged;
        tab.HistoryChanged += (_, _) => ShowDrive();
        // The table then shows the next rows at once and fits its columns to them.
        tab.ListChosen += (_, _) => Listing.Withdraw();
        tab.SizesChanged += OnSizesChanged;
        tab.ValuesChanged += OnValuesChanged;
        tab.RevealRequested += OnRevealRequested;
        tab.MarksRequested += (_, marks) => Listing.Selection = new(marks, Listing.Selection.Current);
        tab.SortRequested += (_, sort) => SortBy(sort);
        PathBox.QuerySubmitted += (sender, args) => _ = Work.ObserveAsync(SubmitPathAsync(args.QueryText));
        PathBox.PreviewKeyDown += OnPathKeyDown;
        PathBox.LostFocus += (_, _) =>
        {
            if (!IsFocusWithin(PathBox))
                ShowPathArea(editing: false);
        };
        PathBar.ItemClicked += OnSegmentClicked;
        PathBar.PreviewKeyDown += OnPathBarKeyDown;
        PathBar.ContextRequested += (_, args) =>
        {
            if (args.OriginalSource is DependencyObject source && SegmentItem(source) is { } item &&
                SegmentOf(item) is { } segment)
            {
                args.Handled = true;
                ShowSubfolders(segment, item);
            }
        };
        // The chevron after a segment opens its subfolders, as in Explorer. The template's chevron is a plain text block
        // beside the segment's button, so the bar sees its tap and the item does nothing with it.
        PathBar.AddHandler(UIElement.TappedEvent, new TappedEventHandler((_, args) =>
        {
            if (args.OriginalSource is TextBlock { Name: "PART_ChevronTextBlock" } chevron && SegmentItem(chevron) is { } item &&
                SegmentOf(item) is { } segment)
            {
                args.Handled = true;
                ShowSubfolders(segment, chevron);
            }
        }), true);
        // A click right of the last segment edits the path, as in Explorer.
        PathArea.Tapped += (_, args) =>
        {
            if (PathBox.Visibility == Visibility.Collapsed &&
                (args.OriginalSource is not DependencyObject source || SegmentItem(source) is null))
                EditPath();
        };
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
            tab.SetMarksAndFocus(selection.Items, IsOnParentRow ? null : selection.Current as EntryRow);
            _summary.SetMarks(selection.Items);
            ShowSummary();
        };
        StopSizing.Click += (_, _) => tab.StopMeasuring();
        ClearMaskFilter.Click += (_, _) => tab.ShowAll();
        Listing.RealizedItemsChanged += (_, items) => ObserveVisibleRows(items);
        Listing.PreviewKeyDown += OnListKeyDown;
        // The table marks Up handled even on its first row, so only the cursor that stayed shows that Up reached the top.
        Listing.AddHandler(UIElement.KeyDownEvent, new KeyEventHandler(OnListKeyHandled), true);
        Listing.GotFocus += OnListingFocused;
        // On `..` the cursor is on no entry, so the commands that need one are off, as in an empty folder; marks stay.
        ParentRow.GotFocus += (_, _) =>
        {
            if (SelectionFollowsCursor)
                Listing.Selection = new([], Listing.Selection.Current);
            tab.SetMarksAndFocus(Listing.Selection.Items, null);
        };
        ParentRow.Tapped += (_, _) => ParentRow.Focus(FocusState.Pointer);
        ParentRow.DoubleTapped += (_, _) => GoUp();
        ParentRow.KeyDown += OnParentRowKeyDown;
        ParentRow.CharacterReceived += OnCharacter;
        Services.Desktop.FileIcons.SetFileType(ParentIcon, FileType.OpenFolder);
        FileDragSource.Attach(Listing, DragPaths);
        Action<FileOperationKind, IReadOnlyList<string>, string> drop = (kind, paths, folder) => FilesDropped?.Invoke(kind, paths, folder);
        FolderDropTarget.Attach(Listing, ListingFrame, DropHighlight, ListingDropAt, drop, scrolls: true);
        FolderDropTarget.Attach(PathBar, PathArea, PathDropHighlight, SegmentDropAt, drop);
        FolderDropTarget.Attach(ParentRow, ListingFrame, DropHighlight,
            source => new(_tab.HasParentFolder ? _tab.DropInto(_tab.Parent) : null, ParentRow), drop);
        DriveMenu.Opening += (_, _) => OpenDriveMenu();
        DriveMenu.Closed += (_, _) => _driveStatus = null;
        Loaded += (sender, args) =>
        {
            Strings.Changed += ApplyText;
            if (_language != Strings.Language)
                ApplyText();
        };
        Unloaded += (sender, args) => Strings.Changed -= ApplyText;
        ApplyText();
    }

    /// <summary>The root of the XAML's text bindings.</summary>
    internal Catalogue Catalogue => Catalogue.Shared;

    /// <summary>
    /// Sets the text that code builds in the current language: the column names, the table's own text, the names that
    /// say the side, and the status lines. No folder is read, and the selection, scroll and focus stay.
    /// </summary>
    private void ApplyText()
    {
        _language = Strings.Language;
        NameColumn.DisplayName = Strings.Get("columns", "name");
        ExtensionColumn.DisplayName = Strings.Get("columns", "extension");
        FolderColumn.DisplayName = Strings.Get("columns", "folder");
        GroupColumn.DisplayName = Strings.Get("columns", "group");
        SizeColumn.DisplayName = Strings.Get("columns", "size");
        ModifiedColumn.DisplayName = Strings.Get("columns", "modified");
        AttributesColumn.DisplayName = Strings.Get("columns", "attributes");
        CreatedColumn.DisplayName = Strings.Get("search", "column_created");
        FilesColumn.DisplayName = Strings.Get("search", "column_files");
        FoldersColumn.DisplayName = Strings.Get("search", "column_folders");
        WritesColumn.DisplayName = Strings.Get("search", "column_writes");
        WrittenColumn.DisplayName = Strings.Get("search", "column_written");
        Listing.Strings = Strings.Table;
        ShowSideNames();
        ShowActive(_isActive);
        ShowFreeSpace();
        ShowStatus();
        ShowMaskFilter();
        // The status line stays empty until the first listing or search shows.
        if (Summary.Text.Length > 0)
            ShowSummary();
        foreach (var row in _tab.Rows)
            row.RefreshText();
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

    /// <summary>Files dropped on the listing or the path bar are to be copied or moved into the folder.</summary>
    internal event Action<FileOperationKind, IReadOnlyList<string>, string>? FilesDropped;

    /// <summary>A drop on the listing goes into the folder row under the pointer, else into the panel's folder.</summary>
    private DropPoint ListingDropAt(DependencyObject? source) =>
        VisualTree.Ancestor<Syno.TableView.Body.Row>(source, Listing) is { Item: EntryRow { Entry.IsDirectory: true } row } element
            ? new(_tab.DropInto(System.IO.Path.Join(row.Folder, row.Name)), element)
            : new(_tab.DropFolder, null);

    /// <summary>A drop on a segment of the path bar goes into that segment's folder.</summary>
    private DropPoint SegmentDropAt(DependencyObject? source) =>
        source is not null && SegmentItem(source) is { } item && SegmentOf(item) is { } segment ? new(_tab.DropInto(segment.Path), item) : default;
    internal Tab Tab => _tab;

    /// <summary>A drag carries the entries the file commands act on, when the pressed row is among them.</summary>
    private IReadOnlyList<string> DragPaths(object row) =>
        Listing.Selection.Items.Contains(row) && _tab.CaptureSelection() is { } snapshot
            ? snapshot.SelectedPaths(CancellationToken.None) : [];

    internal void SetSide(Side side)
    {
        _side = side;
        ShowSideNames();
    }

    private void ShowSideNames()
    {
        if (_side is not { } side)
            return;
        var left = side == Side.Left;
        AutomationProperties.SetName(Locations,
            left ? Strings.Get("panel", "locations_left") : Strings.Get("panel", "locations_right"));
        AutomationProperties.SetName(PathBar, left ? Strings.Get("panel", "path_bar_left") : Strings.Get("panel", "path_bar_right"));
        var pathBox = left ? Strings.Get("panel", "path_box_left") : Strings.Get("panel", "path_box_right");
        AutomationProperties.SetName(PathBox, pathBox);
        // The box copies its name to its inner text box once, so a swap of the panels renames that too.
        if (VisualTree.Descendant<TextBox>(PathBox) is { } text)
            AutomationProperties.SetName(text, pathBox);
        AutomationProperties.SetName(Listing, left ? Strings.Get("panel", "listing_left") : Strings.Get("panel", "listing_right"));
        AutomationProperties.SetName(StopSizing,
            left ? Strings.Get("panel", "stop_sizing_left") : Strings.Get("panel", "stop_sizing_right"));
    }

    internal Task LoadAsync() => _tab.NavigateAsync(_tab.Path);

    /// <summary>
    /// Focus the cursor row. The table draws no cursor of its own: the row's focus visual shows
    /// it, and Windows draws that visual only for keyboard focus.
    /// </summary>
    internal bool FocusListing() => Listing.FocusRows(FocusState.Keyboard) || Listing.Focus(FocusState.Keyboard)
        || FocusCurrentSegment();

    /// <summary>
    /// Shows the path box in place of the path bar and puts the caret in it with the path selected, so typing
    /// replaces it. The bar returns when the box loses the focus.
    /// </summary>
    internal void EditPath()
    {
        ShowPathArea(editing: true);
        // The box was collapsed, so its template applies only at the next layout.
        PathBox.UpdateLayout();
        if (PathBox.Focus(FocusState.Keyboard) && VisualTree.Descendant<TextBox>(PathBox) is { } text)
            text.SelectAll();
        else
            ShowPathArea(editing: false);
    }

    /// <summary>Puts the keyboard focus on the current folder in the path bar; results in the panel have no bar.</summary>
    internal void FocusPathBar()
    {
        ShowPathArea(editing: false);
        if (!FocusCurrentSegment())
            FocusListing();
    }

    private bool FocusCurrentSegment()
    {
        if (PathBar.Visibility == Visibility.Collapsed)
            return false;
        PathBar.UpdateLayout();
        return VisualTree.Descendant<ItemsRepeater>(PathBar) is { ItemsSourceView: { Count: > 0 } items } repeater &&
            repeater.TryGetElement(items.Count - 1) is Control current && current.Focus(FocusState.Keyboard);
    }

    /// <summary>
    /// Shows one of the path area's three faces: the path box while the person edits the path, else the description
    /// of the results the panel shows, else the path bar.
    /// </summary>
    private void ShowPathArea(bool editing)
    {
        if (!editing)
            PathBox.Text = _tab.Path;
        var hasResults = _tab.Search is not null;
        PathBox.Visibility = editing ? Visibility.Visible : Visibility.Collapsed;
        ResultsFolder.Visibility = !editing && hasResults ? Visibility.Visible : Visibility.Collapsed;
        PathBar.Visibility = !editing && !hasResults ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>The segments are derived from the tab's path; nothing else stores them.</summary>
    private void ShowSegments()
    {
        // An array, because the bar's items source must be a list that WinRT reads.
        _segments = [.. PathSegments.Split(_tab.Path)];
        PathBar.ItemsSource = _segments;
        ResultsFolder.Path = _tab.Path;
    }

    /// <summary>The panel shows while its tab is active.</summary>
    private void FollowTabActivity()
    {
        _isShown = _tab.IsActive;
        if (!_isShown)
        {
            _tab.StopMeasuring();
            _driveStatus = null;
            DriveMenu.Hide();
            _placesMenu?.Hide();
        }
        ObserveVisibleRows(Listing.RealizedItems);
    }

    internal void ShowActive(bool isActive)
    {
        _isActive = isActive;
        AutomationProperties.SetItemStatus(Listing, isActive ? Strings.Get("panel", "active") : string.Empty);
    }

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

    /// <summary>A click or Enter on a parent segment opens that folder; on the current folder it only returns to the listing.</summary>
    private void OnSegmentClicked(BreadcrumbBar sender, BreadcrumbBarItemClickedEventArgs args)
    {
        if (args.Item is not PathSegment segment)
            return;
        OpenFromPathBar(args.Index < _segments.Length - 1 ? segment.Path : null);
    }

    /// <summary>
    /// The keyboard returns to the listing, as in Total Commander. It moves after a closing menu has given the focus back
    /// to the bar, so the bar does not keep it.
    /// </summary>
    private void OpenFromPathBar(string? folder)
    {
        DispatcherQueue.TryEnqueue(() => FocusListing());
        if (folder is not null)
            _ = Work.ObserveAsync(_tab.NavigateAsync(folder));
    }

    /// <summary>The bar moves with Left and Right and opens with Enter itself. Down opens the focused segment's subfolders; Esc returns to the listing.</summary>
    private void OnPathBarKeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (IsDown(VirtualKey.Control) || IsDown(VirtualKey.Menu) || IsDown(VirtualKey.Shift))
            return;
        if (args.Key == VirtualKey.Escape)
            FocusListing();
        else if (args.Key == VirtualKey.Down && FocusManager.GetFocusedElement(XamlRoot) is DependencyObject focused &&
            SegmentItem(focused) is { } item && SegmentOf(item) is { } segment)
            ShowSubfolders(segment, item);
        else
            return;
        args.Handled = true;
    }

    private BreadcrumbBarItem? SegmentItem(DependencyObject element)
    {
        for (DependencyObject? node = element; node is not null && !ReferenceEquals(node, PathBar); node = VisualTreeHelper.GetParent(node))
        {
            if (node is BreadcrumbBarItem item)
                return item;
        }
        return null;
    }

    /// <returns>Null for the ellipsis, which holds the segments that do not fit.</returns>
    private static PathSegment? SegmentOf(BreadcrumbBarItem item) => item.Content as PathSegment ?? item.DataContext as PathSegment;

    /// <summary>
    /// Opens the menu of a segment's subfolders, to jump to a sibling of the folder on the path. The menu shows at
    /// once and fills when the read ends, so a slow share never holds the window; closing the menu cancels the read.
    /// The root's menu lists the drives above its subfolders, so the path bar also changes the drive.
    /// </summary>
    private void ShowSubfolders(PathSegment segment, FrameworkElement target)
    {
        _placesMenu?.Hide();
        var menu = new MenuFlyout { Placement = FlyoutPlacementMode.BottomEdgeAlignedLeft };
        var read = new CancellationTokenSource();
        var index = Array.IndexOf(_segments, segment);
        if (index == 0)
        {
            var drives = new MenuFlyoutItem { Text = Strings.Get("panel", "finding_drives"), IsEnabled = false };
            menu.Items.Add(drives);
            menu.Items.Add(new MenuFlyoutSeparator());
            _ = Work.ObserveAsync(FillDrivesAsync(menu.Items, drives, OpenFromPathBar, () => !read.IsCancellationRequested));
        }
        var status = new MenuFlyoutItem { Text = Strings.Get("panel", "reading_folders"), IsEnabled = false };
        menu.Items.Add(status);
        _placesMenu = menu;
        menu.Closed += (_, _) =>
        {
            read.Cancel();
            if (_placesMenu == menu)
                _placesMenu = null;
        };
        var onPath = index >= 0 && index + 1 < _segments.Length ? _segments[index + 1].Name : null;
        menu.ShowAt(target);
        _ = Work.ObserveAsync(FillSubfoldersAsync(menu, status, segment.Path, onPath, read.Token));
    }

    private async Task FillSubfoldersAsync(MenuFlyout menu, MenuFlyoutItem status, string folder, string? onPath,
        CancellationToken cancellationToken)
    {
        SubfolderNames found;
        try
        {
            found = await _tab.ReadSubfoldersAsync(folder, SubfolderLimit, onPath, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return;
        }
        if (cancellationToken.IsCancellationRequested)
            return;
        if (found.Total == 0)
        {
            status.Text = found.IsComplete ? Strings.Get("panel", "no_folders")
                : found.Failure is { } unreadable ? Strings.Format("panel", "folder_unreadable_reason", ViewerDocument.Describe(unreadable))
                : Strings.Get("panel", "folder_unreadable");
            return;
        }

        menu.Items.Remove(status);
        foreach (var name in found.Names)
        {
            var path = System.IO.Path.Join(folder, name);
            var isOnPath = string.Equals(name, onPath, StringComparison.OrdinalIgnoreCase);
            menu.Items.Add(ActionItem(name, () => OpenFromPathBar(path), isOnPath ? Strings.Get("panel", "on_path") : null));
        }
        if (found.Total > found.Names.Length)
            menu.Items.Add(new MenuFlyoutItem
            {
                Text = Strings.Format("panel", "more_folders", found.Total - found.Names.Length), IsEnabled = false
            });
        if (!found.IsComplete)
            menu.Items.Add(new MenuFlyoutItem
            {
                Text = found.Failure is { } stopped
                    ? Strings.Format("panel", "some_unreadable_reason", ViewerDocument.Describe(stopped))
                    : Strings.Get("panel", "some_unreadable"),
                IsEnabled = false
            });
    }

    private bool IsFocusWithin(UIElement area) =>
        VisualTree.IsWithin(FocusManager.GetFocusedElement(XamlRoot) as DependencyObject, area);

    private Column ColumnOf(EntryColumn column) =>
        Listing.Columns.First(candidate => candidate.Id == column.ToString());

    /// <summary>
    /// Sorts through the table's own property, as a header click does, so the header shows the mark. The table sorts
    /// only by a shown column, so a hidden one shows first. Null shows the listing's own order, as the header menu's
    /// Clear sort does.
    /// </summary>
    private void SortBy(EntrySort? requested)
    {
        if (requested is not { } sort)
        {
            Listing.Sort = null;
            return;
        }
        var column = ColumnOf(sort.Column);
        var layout = Listing.Layout;
        var id = column.Id!;
        if (!IsShown(layout, column))
            Listing.Layout = layout with
            {
                VisibilityOverrides = new Dictionary<string, bool>(layout.VisibilityOverrides, StringComparer.Ordinal) { [id] = true }
            };
        Listing.Sort = new Syno.TableView.Sort(column, sort.Descending ? SortDirection.Descending : SortDirection.Ascending);
    }

    private static bool IsShown(ColumnLayout layout, Column column) =>
        layout.VisibilityOverrides.TryGetValue(column.Id!, out var shown) ? shown : column.IsVisible;

    /// <summary>The person chose the column, also while the panel is too narrow to show it.</summary>
    private bool IsChosen(ColumnLayout layout, Column column) => _hiddenForRoom.Contains(column.Id!) || IsShown(layout, column);

    /// <summary>
    /// Hides Ext and then Date modified while the panel is too narrow for the chosen columns, so Name and Size stay
    /// whole, and shows them again when there is room. The sorted column stays, because the table sorts only by a shown one.
    /// </summary>
    private void FitColumnsToPanel()
    {
        if (Listing.ActualWidth <= 0)
            return;
        var layout = Listing.Layout;
        var date = DateCell.FullWidth() + Listing.CellPadding.Left + Listing.CellPadding.Right;
        var missing = Listing.Columns.Where(column => IsChosen(layout, column)).Sum(LeastWidth) - Listing.ActualWidth;
        var hidden = ImmutableHashSet<string>.Empty;
        foreach (var column in new[] { ExtensionColumn, ModifiedColumn })
        {
            if (missing <= 0 || !IsChosen(layout, column) || layout.SortColumnId == column.Id)
                continue;
            hidden = hidden.Add(column.Id!);
            missing -= LeastWidth(column);
        }
        if (hidden.SetEquals(_hiddenForRoom))
            return;
        var shown = new Dictionary<string, bool>(layout.VisibilityOverrides, StringComparer.Ordinal);
        foreach (var id in _hiddenForRoom.Union(hidden))
            shown[id] = !hidden.Contains(id);
        _hiddenForRoom = hidden;
        Listing.Layout = layout with { VisibilityOverrides = shown };

        double LeastWidth(Column column) =>
            column.CanShrink ? Math.Min(column.Width, NarrowestFlexibleColumn)
            : ReferenceEquals(column, ModifiedColumn) || ReferenceEquals(column, CreatedColumn) ? date
            : column.Width;
    }

    /// <summary>
    /// The columns the panel keeps across restarts, as the person chose them. Folder shows exactly while the panel shows
    /// search results, and Group while it shows duplicates, so both are left out.
    /// </summary>
    private PanelColumns SavedColumns(ColumnLayout layout)
    {
        var shown = ImmutableDictionary.CreateBuilder<string, bool>(StringComparer.Ordinal);
        foreach (var column in Listing.Columns)
        {
            if (column.Id is { } id && !ReferenceEquals(column, FolderColumn) && !ReferenceEquals(column, GroupColumn))
                shown[id] = IsChosen(layout, column);
        }
        return new PanelColumns([.. layout.Order], shown.ToImmutable());
    }

    /// <summary>
    /// Search results and the folder are different lists, so the next rows replace the shown ones whole, from the
    /// top. The Folder column shows while the results do. Duplicates also show their Group column and stand in group
    /// order, so the copies of one file stand together; the folder's order returns with the folder.
    /// </summary>
    private void ShowSearch()
    {
        var search = _tab.Search;
        if (ReferenceEquals(search, _shownSearch))
            return;
        var wasSearching = _shownSearch is not null;
        var wasGrouped = _shownSearch is { Kind: PanelSearchKind.Duplicates };
        _shownSearch = search;
        Listing.Withdraw();
        var searching = search is not null;
        var grouped = search is { Kind: PanelSearchKind.Duplicates };
        if (searching == wasSearching && grouped == wasGrouped)
            return;
        var layout = Listing.Layout;
        var shown = new Dictionary<string, bool>(layout.VisibilityOverrides, StringComparer.Ordinal)
        {
            [FolderColumn.Id!] = searching,
            [GroupColumn.Id!] = grouped
        };
        Listing.Layout = layout with { VisibilityOverrides = shown };
        FitColumnsToPanel();
        if (grouped)
            Listing.Sort = new Syno.TableView.Sort(GroupColumn, SortDirection.Ascending);
        else if (wasGrouped)
            // The tab gave back the folder's own order before it told the panel that duplicates no longer show.
            SortBy(_tab.Sort);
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
        Listing.Selection = new(SelectionFollowsCursor ? [row] : Listing.Selection.Items, row);
        // Setting the cursor does not move keyboard focus, and a reveal can arrive after the
        // table has placed focus on another row of the new listing.
        if (IsFocusWithin(Listing) || IsOnParentRow)
            FocusListing();
    }

    /// <summary>
    /// An arrow key selects the row it moves to. Such a selection of the cursor's row alone moves with the cursor, so a
    /// command never acts on the row the cursor has left. Marks the person made stay where they are.
    /// </summary>
    private bool SelectionFollowsCursor =>
        Listing.Selection is { Items: [var only], Current: { } current } && ReferenceEquals(only, current);

    /// <summary>
    /// With no cursor, as in a folder just opened, the table gives the focus to a row and leaves the cursor unset. That
    /// row looks like the cursor, so it becomes the cursor and the commands act on it.
    /// </summary>
    private void OnListingFocused(object sender, RoutedEventArgs args)
    {
        if (Listing.Selection.Current is null && args.OriginalSource is Microsoft.UI.Xaml.Controls.Primitives.SelectorItem item &&
            VisualTree.Descendant<Syno.TableView.Body.Row>(item) is { Item: EntryRow row } && _tab.Rows.Contains(row))
            Listing.Selection = new(Listing.Selection.Items, row);
        _tab.SetMarksAndFocus(Listing.Selection.Items, Listing.Selection.Current as EntryRow);
    }

    private bool IsOnParentRow => ParentRow.FocusState != FocusState.Unfocused;

    /// <summary>Shows `..` above the entries while the folder has a parent; a cursor on it moves to the entries as it hides.</summary>
    private void ShowParentRow()
    {
        var shown = _tab.HasParentFolder;
        if (!shown && IsOnParentRow)
            FocusListing();
        ParentRow.Visibility = shown ? Visibility.Visible : Visibility.Collapsed;
    }

    private void FocusParentRow() => ParentRow.Focus(FocusState.Keyboard);

    private void GoUp() => _ = Work.ObserveAsync(_tab.UpAsync());

    /// <summary>
    /// The keys on `..`, as in Total Commander: Enter and Backspace go up; Down and PgDn go to the first entry, End to the
    /// last. Nothing marks it. Other keys reach the panel's owner as the listing's keys do.
    /// </summary>
    private void OnParentRowKeyDown(object sender, KeyRoutedEventArgs args)
    {
        var control = IsDown(VirtualKey.Control);
        if (IsDown(VirtualKey.Menu))
        {
            ListKeyDown?.Invoke(this, args);
            return;
        }
        if (args.Key is VirtualKey.Enter or VirtualKey.Back && !control)
            GoUp();
        else if (args.Key is VirtualKey.Down or VirtualKey.PageDown or VirtualKey.End && !control)
            ShowCursor(_tab.QuickSearch.Edge(first: args.Key != VirtualKey.End));
        else if (args.Key is not (VirtualKey.Up or VirtualKey.Home or VirtualKey.Space))
        {
            ListKeyDown?.Invoke(this, args);
            return;
        }
        args.Handled = true;
    }

    /// <summary>Up that left the cursor on the listing's first row goes on to `..`.</summary>
    private void OnListKeyHandled(object sender, KeyRoutedEventArgs args)
    {
        var from = _upFrom;
        _upFrom = null;
        if (args.Key == VirtualKey.Up && from is not null && ReferenceEquals(Listing.Selection.Current, from) &&
            _tab.HasParentFolder)
            FocusParentRow();
    }

    private void OpenEntry(object? sender, ItemInvokedEventArgs args)
    {
        if (args.Item is EntryRow row)
            _ = Work.ObserveAsync(_tab.OpenAsync(row));
    }

    private void OnListKeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (args.Key == VirtualKey.Back)
        {
            // With a modifier, a command that has the key goes first.
            ListKeyDown?.Invoke(this, args);
            if (args.Handled || !_tab.CanGoUp)
                return;
            args.Handled = true;
            GoUp();
            return;
        }
        var plain = !IsDown(VirtualKey.Control) && !IsDown(VirtualKey.Shift) && !IsDown(VirtualKey.Menu);
        if (args.Key == VirtualKey.Home && plain && _tab.HasParentFolder)
        {
            args.Handled = true;
            FocusParentRow();
            return;
        }
        _upFrom = args.Key == VirtualKey.Up && plain ? Listing.Selection.Current : null;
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
                ShowSegments();
                ShowParentRow();
                break;
            case nameof(Tab.Rows):
                Listing.ItemsSource = _tab.Rows;
                ShowParentRow();
                _summary.SetRows(_tab.Rows, _tab.HiddenCount, _tab.Filter);
                _summary.SetMarks(Listing.Selection.Items);
                ShowSummary();
                ShowMaskFilter();
                break;
            case nameof(Tab.Search):
                ShowParentRow();
                ShowSearch();
                ShowSummary();
                ShowStatus();
                ShowPathArea(editing: PathBox.Visibility == Visibility.Visible);
                break;
            case nameof(Tab.FreeBytes):
                ShowFreeSpace();
                break;
            case nameof(Tab.IsActive):
                FollowTabActivity();
                break;
            case nameof(Tab.Message) or nameof(Tab.IndexGap):
                ShowStatus();
                break;
            case nameof(Tab.IsMeasuring):
                if (!_tab.IsMeasuring && _isShown && StopSizing.FocusState != FocusState.Unfocused)
                    FocusListing();
                Sizing.Visibility = _tab.IsMeasuring ? Visibility.Visible : Visibility.Collapsed;
                break;
        }
    }

    /// <summary>The filter by mask and how many entries it hides, while it applies to the folder the panel shows.</summary>
    private void ShowMaskFilter()
    {
        if (_tab.MaskFilter is not { } mask || _tab.Search is not null || !_tab.HasFolder)
        {
            if (_isShown && ClearMaskFilter.FocusState != FocusState.Unfocused)
                FocusListing();
            MaskFilter.Visibility = Visibility.Collapsed;
            return;
        }
        MaskFilterText.Text = Strings.Format("panel", "filter_mask", _tab.MaskHiddenCount, mask.Text);
        MaskFilter.Visibility = Visibility.Visible;
    }

    private void ShowFreeSpace() =>
        FreeSpace.Text = _tab.FreeBytes is { } free ? Strings.Format("panel", "free", ByteSize.Format(free)) : string.Empty;

    /// <summary>The tab's message; without one, how many entries the index left without a value in a shown column, and why.</summary>
    private void ShowStatus()
    {
        var message = _tab.Message ?? (_tab.IndexGap is { } gap ? Describe(gap) : null);
        Status.Text = message ?? string.Empty;
        Status.Visibility = message is null ? Visibility.Collapsed : Visibility.Visible;
    }

    private static string Describe(IndexGap gap) => Strings.FormatCount("panel", "index_values_missing", gap.Entries,
        gap switch
        {
            { Failure: null, IsPending: true } => Strings.Get("panel", "index_values_pending"),
            { Failure: null or { Kind: IndexFailureKind.Refused } } => Strings.Get("panel", "index_values_not_indexed"),
            { Failure.Kind: IndexFailureKind.Unavailable } => Strings.Get("search", "index_unavailable"),
            { Failure.Kind: IndexFailureKind.TimedOut } => Strings.Get("search", "index_timed_out"),
            { Failure.Kind: IndexFailureKind.Untrusted } => Strings.Get("search", "index_untrusted"),
            { Failure.Kind: IndexFailureKind.Incompatible or IndexFailureKind.UnknownRequest } =>
                Strings.Get("search", "index_incompatible"),
            { Failure: { } failure } => Strings.Format("search", "index_failed", failure.Message)
        });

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
                menu.Items.Add(ActionItem(history[index], () =>
                {
                    if (_tab.History == history)
                        _ = Work.ObserveAsync(_tab.GoToHistoryAsync(entry));
                }, index == _tab.HistoryIndex ? Strings.Get("panel", "current_folder") : null));
            }
            if (menu.Items.Count == 0)
                menu.Items.Add(new MenuFlyoutItem { Text = Strings.Get("panel", "no_history"), IsEnabled = false });
        }
        else
        {
            AddFavorites(menu.Items, commander);
        }
        menu.ShowAt(Locations);
    }

    private void AddFavorites(IList<MenuFlyoutItemBase> items, Commander commander)
    {
        var path = _tab.HasFolder ? _tab.Path : null;
        var favorites = commander.Favorites;
        var usedKeys = new HashSet<char>();
        AddFavoriteNodes(items, favorites, path, usedKeys);
        if (!favorites.IsEmpty)
            items.Add(new MenuFlyoutSeparator());

        var isFavorite = path is not null && FavoriteTree.Contains(favorites, path);
        var isFull = !isFavorite && FavoriteTree.Count(favorites) >= FavoriteTree.NodeLimit;
        var toggle = ActionItem(path is null ? Strings.Get("panel", "favorite_needs_folder")
            : isFavorite ? Strings.Get("panel", "favorite_remove")
            : isFull ? Strings.Get("panel", "favorites_full") : Strings.Get("panel", "favorite_add"), () =>
            {
                if (path is not null)
                    commander.ToggleFavorite(path);
            });
        toggle.IsEnabled = path is not null && !isFull;
        SetAccessKey(toggle, toggle.Text, usedKeys);
        items.Add(toggle);
        var edit = ActionItem(Strings.Get("favorites", "edit"), () => _ = Work.ObserveAsync(commander.EditFavoritesAsync()));
        SetAccessKey(edit, edit.Text, usedKeys);
        items.Add(edit);
    }

    private void AddFavoriteNodes(IList<MenuFlyoutItemBase> items, ImmutableArray<FavoriteNode> nodes, string? current,
        HashSet<char> usedKeys)
    {
        foreach (var node in nodes)
        {
            switch (node)
            {
                case Favorite favorite:
                    var isCurrent = current is not null && FavoriteTree.IsSameFolder(favorite.Folder, current);
                    var item = ActionItem(favorite.Title, () => _ = Work.ObserveAsync(_tab.NavigateAsync(favorite.Folder)),
                        isCurrent ? Strings.Get("panel", "current_folder") : null);
                    ToolTipService.SetToolTip(item, favorite.Folder);
                    SetAccessKey(item, favorite.Title, usedKeys);
                    items.Add(item);
                    break;
                case FavoriteGroup group:
                    var submenu = new MenuFlyoutSubItem { Text = group.Title };
                    SetAccessKey(submenu, group.Title, usedKeys);
                    if (group.Children.IsEmpty)
                        submenu.Items.Add(new MenuFlyoutItem { Text = Strings.Get("favorites", "group_empty"), IsEnabled = false });
                    AddFavoriteNodes(submenu.Items, group.Children, current, []);
                    items.Add(submenu);
                    break;
                case FavoriteSeparator:
                    items.Add(new MenuFlyoutSeparator());
                    break;
            }
        }
    }

    /// <summary>Gives a menu item the first letter or digit of its title that no earlier item of the same menu has.</summary>
    private static void SetAccessKey(MenuFlyoutItemBase item, string title, HashSet<char> usedKeys)
    {
        foreach (var character in title)
        {
            if (!char.IsLetterOrDigit(character) || !usedKeys.Add(char.ToUpperInvariant(character)))
                continue;
            item.AccessKey = character.ToString();
            return;
        }
    }

    private void OpenDriveMenu()
    {
        DriveMenu.Items.Clear();
        var status = new MenuFlyoutItem { Text = Strings.Get("panel", "finding_drives"), IsEnabled = false };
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
        Func<bool> isOpen = () => _driveStatus == status;
        _ = Work.ObserveAsync(FillDrivesAsync(DriveMenu.Items, status,
            drive => _ = Work.ObserveAsync(_tab.NavigateAsync(drive)), isOpen));
        _ = Work.ObserveAsync(FillPlacesAsync(isOpen));
    }

    /// <summary>
    /// The one drive list, for the drive menu and the path bar's root: it replaces <paramref name="status"/> with a row
    /// per drive before the menu shows, or says why there is none. Then each row fills in as its drive answers, and an
    /// answer for a closed menu is dropped.
    /// </summary>
    /// <remarks>
    /// <see cref="Directory.GetLogicalDrives"/> reads Windows' bitmask of drive letters and touches no drive, so it runs
    /// here and the menu opens with every letter. A row and its icon exist from the start, so a late answer changes the
    /// row's text and glyph and moves nothing.
    /// </remarks>
    private async Task FillDrivesAsync(IList<MenuFlyoutItemBase> items, MenuFlyoutItem status, Action<string> open,
        Func<bool> isOpen)
    {
        string[] drives;
        try
        {
            drives = Directory.GetLogicalDrives();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            status.Text = Strings.Get("panel", "drives_failed");
            return;
        }
        if (drives.Length == 0)
        {
            status.Text = Strings.Get("panel", "no_drives");
            return;
        }

        var root = _tab.Root;
        var at = items.IndexOf(status);
        var answers = new List<Task>(drives.Length);
        foreach (var drive in drives)
        {
            var icon = new FontIcon { FontFamily = Segoe.Font, Glyph = Segoe.HardDrive };
            var item = new ToggleMenuFlyoutItem
            {
                Text = DriveList.Letter(drive),
                AccessKey = drive[..1],
                Icon = icon,
                IsChecked = string.Equals(root, drive, StringComparison.OrdinalIgnoreCase)
            };
            item.Click += (_, _) => open(drive);
            if (item.IsChecked)
                AutomationProperties.SetItemStatus(item, Strings.Get("panel", "current_drive"));
            items.Insert(at++, item);
            answers.Add(ShowDriveAsync(item, icon, drive, isOpen));
        }
        items.Remove(status);
        await Task.WhenAll(answers);
    }

    private static async Task ShowDriveAsync(MenuFlyoutItem item, FontIcon icon, string drive, Func<bool> isOpen)
    {
        var answer = await DriveList.Shared.ReadAsync(drive);
        if (!isOpen())
            return;
        item.Text = DriveList.Caption(drive, answer);
        icon.Glyph = answer.Kind switch
        {
            DriveKind.Network => Segoe.Network,
            DriveKind.Optical => Segoe.Disc,
            DriveKind.Ram => Segoe.MemoryStick,
            // The kit has no glyph for a removable drive, so it shares the fixed drive's.
            _ => Segoe.HardDrive
        };
    }

    /// <summary>
    /// Adds the person's Desktop, Documents and Downloads at the end of the drive menu, so their late arrival moves no
    /// other row.
    /// </summary>
    private async Task FillPlacesAsync(Func<bool> isOpen)
    {
        var places = await Task.Run(Services.Desktop.KnownFolders.ReadPlaces);
        if (!isOpen() || places.Count == 0)
            return;
        DriveMenu.Items.Add(new MenuFlyoutSeparator());
        foreach (var (place, path) in places)
        {
            var (caption, glyph) = place switch
            {
                KnownPlace.Desktop => (Strings.Get("panel", "place_desktop"), Segoe.Monitor),
                KnownPlace.Documents => (Strings.Get("panel", "place_documents"), Segoe.FileText),
                _ => (Strings.Get("panel", "place_downloads"), Segoe.Download)
            };
            var item = FolderItem(path);
            item.Text = caption;
            item.Icon = new FontIcon { FontFamily = Segoe.Font, Glyph = glyph };
            ToolTipService.SetToolTip(item, path);
            DriveMenu.Items.Add(item);
        }
    }

    private MenuFlyoutItem FolderItem(string path) =>
        ActionItem(path, () => _ = Work.ObserveAsync(_tab.NavigateAsync(path)));

    /// <param name="place">What Narrator says of the item of the place the panel shows, which is checked; null for another place.</param>
    private static MenuFlyoutItem ActionItem(string caption, Action action, string? place = null)
    {
        var item = place is null ? new MenuFlyoutItem() : new ToggleMenuFlyoutItem { IsChecked = true };
        item.Text = caption;
        if (place is not null)
            AutomationProperties.SetItemStatus(item, place);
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
        var files = (_tab.Needs & ColumnNeeds.Writes) != 0;
        var names = new List<string>(Math.Min(rows.Count, Folders.VisibleSizeLimit));
        foreach (var item in rows)
        {
            if (item is EntryRow row && (files || row.Entry.IsDirectory))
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
            QuickSearchMode.Jump => Strings.Format("panel", "quick_find", search.Text),
            QuickSearchMode.Filter => Strings.Format("panel", "quick_filter", search.Text, counts),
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

    /// <summary>Counts and writes fill in place; only a sort by one of their columns places the changed rows again.</summary>
    private void OnValuesChanged(object? sender, IReadOnlyList<EntryRow> rows)
    {
        if (Listing.Sort?.Column is { } sorted && (ReferenceEquals(sorted, FilesColumn) || ReferenceEquals(sorted, FoldersColumn) ||
            ReferenceEquals(sorted, WritesColumn) || ReferenceEquals(sorted, WrittenColumn)))
            Listing.RefreshView(rows);
    }
}
