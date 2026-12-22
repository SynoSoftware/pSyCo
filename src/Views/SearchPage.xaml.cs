using System.Collections.Immutable;
using System.Collections.ObjectModel;
using System.ComponentModel;
using Kit.Controls;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Syno.Index;
using Syno.SyCo.Models;
using Syno.SyCo.Services;
using Syno.SyCo.ViewModels;
using Syno.TableView;
using Windows.Storage.Pickers;
using Windows.System;
using Windows.UI.Core;
using Windows.UI.Text;

namespace Syno.SyCo.Views;

public sealed partial class SearchPage : UserControl
{
    // The match list's items, in the order the page lists them.
    private static readonly QueryMatch[] MatchModes =
        [QueryMatch.WordStart, QueryMatch.NameStart, QueryMatch.Anywhere, QueryMatch.WholeWords, QueryMatch.Regex];

    /// <summary>The export formats as the Save dialog lists them, named in the current language.</summary>
    internal static (string Label, string Extension, SearchExportFormat Format)[] ExportFormats =>
    [
        (Strings.Get("export", "csv"), ".csv", SearchExportFormat.Csv),
        (Strings.Get("export", "tsv"), ".tsv", SearchExportFormat.Tsv),
        (Strings.Get("export", "txt"), ".txt", SearchExportFormat.Txt)
    ];

    // The table's 32 px header and five of its 32 px rows, with its border and the 8 px gap above it: the least the
    // results keep while the inspector shows.
    private const double ResultsMinHeight = 32 + 5 * 32 + 2 + 8;
    // The heading, three facts and the status line, so a pane the person makes small still says what it shows.
    private const double InspectorMinHeight = 160;

    // The search box keeps this width: the buttons beside it lose their words first, then the match options go below it.
    private const double QueryWidth = 200;
    // Three icon-only buttons of 32 and the gaps between them.
    private const double ResultIconsWidth = 112;

    private readonly nint _window;
    private readonly MainViewModel _shell;
    private readonly Inspector _inspector = new(offersPanelCommands: false);
    private readonly QuickViewPane _inspectorPane;
    private readonly ColumnFacts[] _columns;
    private readonly MenuFlyout _rowMenu = new();
    // The row menu's entries in its order, with the setting that shows each item; null for a separator.
    private readonly List<(SearchMenuItem? Item, MenuFlyoutItemBase Entry)> _rowMenuEntries = [];
    // In the order of AttributeFilters.Listed.
    private readonly ComboBox[] _attributeBoxes;
    // The Location list's items as it shows them, so a selected position names the item the person saw.
    private IReadOnlyList<SearchLocation> _locations = [];
    // The Location list's rows, one per item of _locations at the same position.
    private readonly ObservableCollection<LocationItem> _locationItems = [];
    private bool _isShowingLocations;
    private long _shownList;
    private bool _isPicking;

    /// <summary>Runs the command a key has, which the window knows; false when the key has none here.</summary>
    internal Func<Commands.Shortcut, bool>? RunShortcut { get; set; }

    /// <summary>Whether <paramref name="focused"/> is the results' table or lies in it.</summary>
    internal bool IsInResults(DependencyObject? focused) => VisualTree.IsWithin(focused, Results);

    /// <param name="shell">The window's model, which holds whether the inspector shows and its height.</param>
    /// <param name="window">The window that owns the Save dialog.</param>
    internal SearchPage(Search model, MainViewModel shell, nint window)
    {
        Model = model;
        _shell = shell;
        _window = window;
        InitializeComponent();
        _inspectorPane = new QuickViewPane(_inspector, Strings.Caption(CommandId.Inspector), Strings.Get("search", "inspector_keys"));
        _inspectorPane.PreviewKeyDown += OnInspectorKey;
        _inspectorPane.ShowActions(new PaneActions(
            Close: shell.ToggleSearchInspector,
            Open: () => Act(Results.Selection.Current as ResultRow, locate: false),
            Locate: () => Act(Results.Selection.Current as ResultRow, locate: true),
            Copy: () => _ = Work.ObserveAsync(model.CopyPathsAsync())));
        _inspectorPane.EnableActions(model.CanAct, model.CanCopy);
        InspectorHost.Children.Add(_inspectorPane);
        _attributeBoxes = [HiddenBox, SystemBox, ReadOnlyBox, LinkBox, CompressedBox, EncryptedBox];
        ApplyText();
        shell.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(MainViewModel.SearchInspector))
                ShowInspector();
        };
        ResultsArea.SizeChanged += (_, _) => ShowInspector();
        foreach (var part in new FrameworkElement[] { Toolbar, FiltersToggle, MatchOptions })
            part.SizeChanged += (_, _) => FitToolbar();
        InspectorSplit.ValueChanged += (_, height) => shell.SetSearchInspectorHeight(height);
        _columns =
        [
            new(NameColumn, SearchSortKey.Name, SearchFields.None, null),
            new(PathColumn, SearchSortKey.Path, SearchFields.None, null),
            new(SizeColumn, SearchSortKey.Size, SearchFields.Size, SearchExportColumn.Size),
            new(ModifiedColumn, SearchSortKey.DateModified, SearchFields.DateModified, SearchExportColumn.DateModified),
            new(CreatedColumn, SearchSortKey.DateCreated, SearchFields.DateCreated, SearchExportColumn.DateCreated),
            new(ExtensionColumn, SearchSortKey.Extension, SearchFields.None, SearchExportColumn.Extension),
            new(AttributesColumn, null, SearchFields.Attributes, SearchExportColumn.Attributes),
            new(FilesColumn, SearchSortKey.Files, SearchFields.Counts, SearchExportColumn.Files),
            new(FoldersColumn, SearchSortKey.Folders, SearchFields.Counts, SearchExportColumn.Folders),
            new(WritesColumn, SearchSortKey.Writes, SearchFields.Writes, SearchExportColumn.Writes),
            new(WrittenColumn, SearchSortKey.Written, SearchFields.Writes, SearchExportColumn.Written)
        ];
        // External sort mode reads no sort key; a key only gives its column the sort gesture.
        var schema = Results.Schema<ResultRow>();
        foreach (var column in _columns.Where(column => column.Key is not null))
            schema.SortKey(column.Column, NotRead);
        Results.Sort = new Sort(NameColumn);
        _shownList = model.ListVersion;
        Results.ItemsSource = model.Rows;
        MatchMode.SelectedIndex = Array.IndexOf(MatchModes, model.Match);
        ShowFilters();
        ShowFilterPane(moveFocus: false);
        _ = Work.ObserveAsync(model.SetFieldsAsync(FieldsOf(_columns.Where(column => column.Column.IsVisible))));

        // Open is one command with two items, so the person's choice for folders and for files can differ.
        foreach (var openItem in new[] { SearchMenuItem.OpenFolders, SearchMenuItem.OpenFiles })
            AddMenuItem(openItem, () => Strings.Get("search", "open"), Segoe.ExternalLink, static () => new(VirtualKey.Enter), () => model.CanAct,
                () => Act(Results.Selection.Current as ResultRow, locate: false));
        AddMenuItem(SearchMenuItem.ShowInCommander, () => Strings.Get("search", "show_in_commander"), Segoe.LocateFixed,
            static () => new(VirtualKey.Enter, VirtualKeyModifiers.Control), () => model.CanAct,
            () => Act(Results.Selection.Current as ResultRow, locate: true));
        AddMenuItem(SearchMenuItem.OpenLocation, () => Strings.Get("search", "open_location"), Segoe.FolderOpen,
            static () => new(VirtualKey.Enter, VirtualKeyModifiers.Control | VirtualKeyModifiers.Shift), () => model.CanOpenLocation,
            () => _ = Work.ObserveAsync(model.OpenLocationAsync()));
        AddMenuSeparator();
        AddCommand(SearchMenuItem.CopyPaths, CommandId.CopyPaths, () => Strings.Caption(CommandId.CopyPaths), Segoe.Link);
        AddCommand(SearchMenuItem.CopyNames, CommandId.CopyNames, () => Strings.Caption(CommandId.CopyNames), CommandIcons.Rename);
        AddCommand(SearchMenuItem.CopyToFolder, CommandId.Copy, () => Strings.Get("search", "copy_to_folder"), CommandIcons.For(CommandId.Copy));
        AddCommand(SearchMenuItem.MoveToFolder, CommandId.Move, () => Strings.Get("search", "move_to_folder"), CommandIcons.For(CommandId.Move));
        AddCommand(SearchMenuItem.Delete, CommandId.Delete, () => Strings.Caption(CommandId.Delete), CommandIcons.For(CommandId.Delete));
        AddMenuSeparator();
        AddCommand(SearchMenuItem.Properties, CommandId.ShowProperties, () => Strings.Caption(CommandId.ShowProperties), Segoe.Info);

        model.PropertyChanged += OnModelChanged;
        model.SelectionReplaced += row => Results.Selection = row is null ? Selection.Empty : new Selection([row], row);
        Query.TextChanged += (_, _) => _ = Work.ObserveAsync(model.FindAsync(Query.Text));
        Query.PreviewKeyDown += OnQueryKeyDown;
        Query.GotFocus += (_, _) => _selectsOnRelease = SelectsQueryOnClick && Query.FocusState == FocusState.Pointer;
        // The box handles its own pointer events, so the release is taken with handled events too.
        Query.AddHandler(PointerReleasedEvent, new PointerEventHandler(OnQueryPointerReleased), handledEventsToo: true);
        PreviewKeyDown += OnPageKeyDown;
        MatchCaseToggle.Click += (_, _) => ApplyMatch();
        MatchPathToggle.Click += (_, _) => ApplyMatch();
        MatchMode.SelectionChanged += (_, _) => ApplyMatch();
        Results.PreviewKeyDown += OnResultsKeyDown;
        Results.ItemInvoked += (_, args) => Act(args.Item as ResultRow, locate: false);
        Results.SelectionChanged += (_, selection) =>
            _ = Work.ObserveAsync(model.SelectAsync(selection.Items, selection.Current as ResultRow));
        Results.ItemContextRequested += (_, request) =>
        {
            if (!ApplyRowMenuChoices())
                return;
            if (request.Position is { } point)
                _rowMenu.ShowAt(request.Target, point);
            else
                _rowMenu.ShowAt(request.Target);
        };
        Results.RealizedItemsChanged += (_, items) => _ = Work.ObserveAsync(model.ReadVisibleAsync(items));
        FileDragSource.Attach(Results, row => row is ResultRow pressed ? model.DragPaths(pressed) : []);
        Results.LayoutChanged += (_, _) => OnLayoutChanged();
        OpenButton.Click += (_, _) => Act(Results.Selection.Current as ResultRow, locate: false);
        LocateButton.Click += (_, _) => Act(Results.Selection.Current as ResultRow, locate: true);
        ExportButton.Click += (_, _) => _ = Work.ObserveAsync(ExportAsync());
        CancelExportButton.Click += (_, _) => model.CancelExport();
        RetryButton.Click += (_, _) => _ = Work.ObserveAsync(model.RetryAsync());

        // Each control changes only its own filter, so showing the model's filters in them changes nothing.
        FiltersToggle.Click += (_, _) => model.ShowFilterPane(FiltersToggle.IsChecked == true);
        ClearFiltersButton.Click += (_, _) => _ = Work.ObserveAsync(model.ClearFiltersAsync());
        LocationList.SelectionChanged += (_, _) =>
        {
            if (!_isShowingLocations && LocationList.SelectedIndex is var index and >= 0 && index < _locations.Count)
                SetFilters(model.Filters with { Location = _locations[index].Folder });
        };
        BrowseButton.Click += (_, _) => _ = Work.ObserveAsync(BrowseAsync());
        DirectChildrenBox.Click += (_, _) => SetFilters(model.Filters with { DirectChildren = DirectChildrenBox.IsChecked == true });
        KindBox.SelectionChanged += (_, _) => SetFilters(model.Filters with { Kind = (KindFilter)Math.Max(0, KindBox.SelectedIndex) });
        ModifiedBox.SelectionChanged += (_, _) =>
            SetFilters(model.Filters with { Modified = (ModifiedFilter)Math.Max(0, ModifiedBox.SelectedIndex) });
        ModifiedFromBox.DateChanged += (_, args) => SetFilters(model.Filters with { ModifiedFrom = DayOf(args.NewDate) });
        ModifiedToBox.DateChanged += (_, args) => SetFilters(model.Filters with { ModifiedTo = DayOf(args.NewDate) });
        SizeBox.SelectionChanged += (_, _) => SetFilters(model.Filters with { Size = (SizeFilter)Math.Max(0, SizeBox.SelectedIndex) });
        MinimumSizeBox.ValueChanged += (_, args) => SetFilters(model.Filters with { MinimumSize = AmountOf(args.NewValue) });
        MaximumSizeBox.ValueChanged += (_, args) => SetFilters(model.Filters with { MaximumSize = AmountOf(args.NewValue) });
        SizeUnitBox.SelectionChanged += (_, _) =>
            SetFilters(model.Filters with { SizeUnit = (SizeUnit)Math.Max(0, SizeUnitBox.SelectedIndex) });
        for (var position = 0; position < _attributeBoxes.Length; position++)
        {
            var box = _attributeBoxes[position];
            var attribute = AttributeFilters.Listed[position].Attribute;
            box.SelectionChanged += (_, _) => SetFilters(model.Filters with
            {
                Attributes = model.Filters.Attributes.With(attribute, (AttributeChoice)Math.Max(0, box.SelectedIndex))
            });
        }

        Loaded += (sender, args) =>
        {
            Strings.Changed += ApplyText;
            ApplyText();
        };
        Unloaded += (sender, args) => Strings.Changed -= ApplyText;
        FollowShown();
    }

    internal Search Model { get; }

    /// <summary>The root of the XAML's text bindings.</summary>
    internal Catalogue Catalogue => Catalogue.Shared;

    /// <summary>
    /// Limits the row of buttons to the room beside the search box, because a ButtonRow in an Auto column never learns
    /// that it is too wide. Where even their icons leave the box too narrow, the match options take a line of their own.
    /// </summary>
    private void FitToolbar()
    {
        var room = Toolbar.ActualWidth - FiltersToggle.ActualWidth - MatchOptions.ActualWidth - 3 * Toolbar.ColumnSpacing - QueryWidth;
        var isBelow = room < ResultIconsWidth;
        ResultButtons.MaxWidth = Math.Max(ResultIconsWidth, room);
        Grid.SetRow(MatchOptions, isBelow ? 1 : 0);
        Grid.SetColumn(MatchOptions, isBelow ? 0 : 2);
        Grid.SetColumnSpan(MatchOptions, isBelow ? Toolbar.ColumnDefinitions.Count : 1);
        MatchOptions.Margin = new Thickness(0, isBelow ? 8 : 0, 0, 0);
        // The box takes the empty column too, or the column's spacing would double the gap to the buttons.
        Grid.SetColumnSpan(Query, isBelow ? 2 : 1);
    }

    /// <summary>Sets the text that code gives the page: the table's own text, its column names and the inspector's name.
    /// The row menu words its items when it opens.</summary>
    private void ApplyText()
    {
        Results.Strings = Strings.Table;
        NameColumn.DisplayName = Strings.Get("search", "column_name");
        PathColumn.DisplayName = Strings.Get("search", "column_path");
        SizeColumn.DisplayName = Strings.Get("search", "column_size");
        ModifiedColumn.DisplayName = Strings.Get("search", "column_modified");
        ModifiedColumn.ShortName = Strings.Get("search", "column_modified_short");
        CreatedColumn.DisplayName = Strings.Get("search", "column_created");
        CreatedColumn.ShortName = Strings.Get("search", "column_created_short");
        ExtensionColumn.DisplayName = Strings.Get("search", "column_extension");
        ExtensionColumn.ShortName = Strings.Get("search", "column_extension_short");
        AttributesColumn.DisplayName = Strings.Get("search", "column_attributes");
        FilesColumn.DisplayName = Strings.Get("search", "column_files");
        FoldersColumn.DisplayName = Strings.Get("search", "column_folders");
        WritesColumn.DisplayName = Strings.Get("search", "column_writes");
        WrittenColumn.DisplayName = Strings.Get("search", "column_written");
        AutomationProperties.SetName(_inspectorPane, Strings.Caption(CommandId.Inspector));
        _inspectorPane.ShowCaption(Strings.Caption(CommandId.Inspector), Strings.Get("search", "inspector_keys"));
        ShowLocations();
    }

    /// <summary>Puts the caret in the search box with its text selected, so typing replaces it.</summary>
    internal bool FocusQuery()
    {
        if (!Query.Focus(FocusState.Programmatic))
            return false;
        Query.SelectAll();
        return true;
    }

    /// <summary>Searches for <paramref name="text"/> at once, as if the person typed it here and submitted it.</summary>
    internal void Find(string text)
    {
        Query.Text = text;
        FocusQuery();
        // The box reports the text later; the model ignores that report, because it has the text already.
        _ = Work.ObserveAsync(Model.FindAsync(text));
        _ = Work.ObserveAsync(Model.SubmitAsync());
    }

    /// <summary>The click that puts the caret in the search box selects its text. The window sets it from the settings.</summary>
    internal static bool SelectsQueryOnClick { get; set; }

    /// <summary>The box took the focus from a press, so the release of that click selects its text.</summary>
    private bool _selectsOnRelease;

    /// <summary>
    /// Selects the text once the click that gave the box the focus ends, because the press places the caret after the
    /// focus arrives. A drag in that click that selected part of the text keeps its selection.
    /// </summary>
    private void OnQueryPointerReleased(object sender, PointerRoutedEventArgs args)
    {
        if (!_selectsOnRelease)
            return;
        _selectsOnRelease = false;
        if (Query.SelectionLength == 0)
            Query.SelectAll();
    }

    /// <summary>Shows a start request's text in the search box and searches at once, as Enter does. The model
    /// takes the request's filters, match options and order, and the page shows them as it shows any change.</summary>
    internal Task TakeRequestAsync(StartAction.Search request)
    {
        if (request.Text is { } text)
            Query.Text = text;
        // An order by writes says nothing without the figures it sorts by.
        if (request.SortKey is SearchSortKey.Writes or SearchSortKey.Written)
        {
            var layout = Results.Layout;
            Results.Layout = layout with
            {
                VisibilityOverrides = new Dictionary<string, bool>(layout.VisibilityOverrides)
                {
                    [WritesColumn.Id!] = true,
                    [WrittenColumn.Id!] = true
                }
            };
            _ = Work.ObserveAsync(Model.SetFieldsAsync(FieldsOf(ShownColumns())));
        }
        return Model.TakeRequestAsync(request);
    }

    private void FollowShown()
    {
        if (!Model.IsShown)
            _rowMenu.Hide();
        IndexRepair.SetShown(Model.IsShown);
        ShowInspector();
    }

    /// <summary>
    /// Shows the inspector at the height the person chose, or lower where the window leaves less room, so the results
    /// keep five rows. The inspector follows the results only while the page and the pane show. A pane that hides
    /// with the keyboard in it hands the keyboard to the results.
    /// </summary>
    private void ShowInspector()
    {
        var layout = _shell.SearchInspector;
        var losesFocus = !layout.IsOpen && XamlRoot is { } root && FocusManager.GetFocusedElement(root) is DependencyObject focused &&
            (IsInside(focused, InspectorHost) || IsInside(focused, InspectorSplit));
        InspectorSplit.Visibility = InspectorHost.Visibility = layout.IsOpen ? Visibility.Visible : Visibility.Collapsed;
        var room = Math.Max(0, ResultsArea.ActualHeight - ResultsMinHeight - InspectorSplit.Height);
        InspectorSplit.SetBounds(Math.Min(InspectorMinHeight, room), room, layout.Height);
        InspectorRow.Height = new GridLength(layout.IsOpen ? InspectorSplit.Value : 0);
        _inspector.Follow(layout.IsOpen && Model.IsShown ? Model : null);
        if (losesFocus)
            FocusResults();
    }

    private bool FocusResults() => Results.FocusRows(FocusState.Keyboard) || Results.Focus(FocusState.Keyboard);

    /// <summary>Tab and Esc in the inspector return to the results, as Tab in Quick View returns to the active panel.</summary>
    private void OnInspectorKey(object sender, KeyRoutedEventArgs args)
    {
        if (args.Key is not (VirtualKey.Tab or VirtualKey.Escape) ||
            IsDown(VirtualKey.Shift) || IsDown(VirtualKey.Control) || IsDown(VirtualKey.Menu))
            return;
        args.Handled = FocusResults();
    }

    /// <summary>Shows why the index service can't search, and its fix, when a search fails.</summary>
    internal void ShowRepairs(IndexHealth health) => IndexRepair.Attach(health, Model.RetryAsync);

    public static string NoticeGlyph(string notice, bool isError) =>
        notice.Length == 0 ? string.Empty : isError ? Segoe.CircleX : Segoe.TriangleAlert;

    public static Tone NoticeTone(bool isError) => isError ? Tone.Critical : Tone.Caution;

    /// <param name="language">The catalogue, which the binding names so the word follows a change of language.</param>
    public static string NoticeName(bool isError, Catalogue language) =>
        isError ? Strings.Get("search", "error") : Strings.Get("search", "warning");

    public static string ExportGlyph(bool isError) => isError ? Segoe.CircleX : string.Empty;

    /// <summary>A row that a Move or Delete took shows struck through.</summary>
    public static TextDecorations TakenDecorations(bool isTaken) => isTaken ? TextDecorations.Strikethrough : TextDecorations.None;

    // About the ratio of Fluent's disabled text to primary text, so a taken row reads gray in both themes.
    public static double TakenOpacity(bool isTaken) => isTaken ? 0.4 : 1;

    private static int NotRead(ResultRow row) => row.Position;

    private static SearchFields FieldsOf(IEnumerable<ColumnFacts> columns) =>
        columns.Aggregate(SearchFields.None, (fields, column) => fields | column.Fields);

    private void OnModelChanged(object? sender, PropertyChangedEventArgs args)
    {
        switch (args.PropertyName)
        {
            case nameof(Search.Filters):
                ShowFilters();
                return;
            case nameof(Search.Locations):
                ShowLocations();
                return;
            case nameof(Search.IsFilterPaneOpen):
                ShowFilterPane(moveFocus: true);
                return;
            case nameof(Search.CanAct) or nameof(Search.CanCopy):
                _inspectorPane.EnableActions(Model.CanAct, Model.CanCopy);
                return;
            case nameof(Search.IsShown):
                FollowShown();
                return;
            case nameof(Search.Match) or nameof(Search.MatchCase) or nameof(Search.MatchPath):
                // The toggles first, so the list's change reads the new options.
                MatchCaseToggle.IsChecked = Model.MatchCase;
                MatchPathToggle.IsChecked = Model.MatchPath;
                MatchMode.SelectedIndex = Array.IndexOf(MatchModes, Model.Match);
                return;
            case nameof(Search.Order):
                var order = Model.Order;
                Results.Sort = new Sort(_columns.First(column => column.Key == order.Key).Column,
                    order.Descending ? SortDirection.Descending : SortDirection.Ascending);
                return;
            case not nameof(Search.Rows):
                return;
        }
        // Another answer is the person's choice: it replaces the rows whole, from the top.
        if (_shownList != Model.ListVersion)
        {
            _shownList = Model.ListVersion;
            Results.Withdraw();
        }
        Results.ItemsSource = Model.Rows;
    }

    private void OnLayoutChanged()
    {
        _ = Work.ObserveAsync(Model.SetFieldsAsync(FieldsOf(ShownColumns())));
        _ = Work.ObserveAsync(Model.SortAsync(OrderOf(Results.Sort)));
    }

    /// <returns>The shown columns, in their shown order.</returns>
    private IEnumerable<ColumnFacts> ShownColumns()
    {
        var layout = Results.Layout;
        foreach (var id in layout.Order)
        {
            var facts = _columns.First(column => column.Column.Id == id);
            if (layout.VisibilityOverrides.TryGetValue(id, out var shown) ? shown : facts.Column.IsVisible)
                yield return facts;
        }
    }

    private SearchSort OrderOf(Sort? sort)
    {
        if (sort is not { } chosen)
            return default;
        var key = _columns.First(column => column.Column == chosen.Column).Key ?? SearchSortKey.Name;
        return new SearchSort(key, chosen.Direction == SortDirection.Descending);
    }

    private void ApplyMatch()
    {
        var match = MatchModes[Math.Max(0, MatchMode.SelectedIndex)];
        _ = Work.ObserveAsync(Model.SetMatchAsync(match, MatchCaseToggle.IsChecked == true, MatchPathToggle.IsChecked == true));
    }

    private void SetFilters(SearchFilters filters) => _ = Work.ObserveAsync(Model.SetFiltersAsync(filters));

    /// <summary>Shows the model's filters in the pane; a custom range shows its fields only while chosen.</summary>
    private void ShowFilters()
    {
        var filters = Model.Filters;
        SelectLocation();
        DirectChildrenBox.IsChecked = filters.DirectChildren;
        DirectChildrenBox.IsEnabled = filters.Location is not null;
        KindBox.SelectedIndex = (int)filters.Kind;
        ModifiedBox.SelectedIndex = (int)filters.Modified;
        var customDates = filters.Modified == ModifiedFilter.Custom ? Visibility.Visible : Visibility.Collapsed;
        ModifiedFromBox.Visibility = customDates;
        ModifiedToBox.Visibility = customDates;
        ModifiedFromBox.Date = DateOf(filters.ModifiedFrom);
        ModifiedToBox.Date = DateOf(filters.ModifiedTo);
        SizeBox.SelectedIndex = (int)filters.Size;
        SizeRange.Visibility = filters.Size == SizeFilter.Custom ? Visibility.Visible : Visibility.Collapsed;
        MinimumSizeBox.Value = filters.MinimumSize ?? double.NaN;
        MaximumSizeBox.Value = filters.MaximumSize ?? double.NaN;
        SizeUnitBox.SelectedIndex = (int)filters.SizeUnit;
        for (var position = 0; position < _attributeBoxes.Length; position++)
            _attributeBoxes[position].SelectedIndex = (int)filters.Attributes[AttributeFilters.Listed[position].Attribute];
    }

    /// <summary>
    /// Gives the Location list the model's items in the current language and selects the Location. The list changes in
    /// place: an item that stays keeps its row, so a drive that appears, goes or changes its index's state moves neither
    /// the focus nor the scroll.
    /// </summary>
    private void ShowLocations()
    {
        _locations = Model.Locations;
        // The list moves its selection while its items move; the Location is selected again at the end.
        _isShowingLocations = true;
        for (var position = _locationItems.Count - 1; position >= 0; position--)
        {
            if (!_locations.Any(location => SameFolder(location.Folder, _locationItems[position].Folder)))
                _locationItems.RemoveAt(position);
        }
        for (var position = 0; position < _locations.Count; position++)
        {
            var location = _locations[position];
            var found = -1;
            for (var later = position; later < _locationItems.Count && found < 0; later++)
            {
                if (SameFolder(_locationItems[later].Folder, location.Folder))
                    found = later;
            }
            if (found < 0)
                _locationItems.Insert(position, new LocationItem(location.Folder));
            else if (found != position)
                _locationItems.Move(found, position);
            _locationItems[position].Text = TextOf(location);
        }
        if (LocationList.ItemsSource is null)
            LocationList.ItemsSource = _locationItems;
        _isShowingLocations = false;
        SelectLocation();
    }

    private static bool SameFolder(string? folder, string? other) => string.Equals(folder, other, StringComparison.OrdinalIgnoreCase);

    private void SelectLocation()
    {
        var location = Model.Filters.Location;
        LocationList.SelectedIndex = _locations.ToList().FindIndex(item =>
            string.Equals(item.Folder, location, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>An item of the Location list: a volume names its index's state when the index is not complete, as
    /// "D:\ (indexing)".</summary>
    private static string TextOf(SearchLocation location) => location switch
    {
        { Folder: { } folder, Volume: IndexDriveState.Indexing } => Strings.Format("search", "location_indexing", folder),
        { Folder: { } folder, Volume: IndexDriveState.NotUpdating } => Strings.Format("search", "location_not_updating", folder),
        { Folder: { } folder, Volume: IndexDriveState.NotIndexed } => Strings.Format("search", "location_not_indexed", folder),
        { Folder: { } folder } => folder,
        _ => Strings.Get("search", "everywhere")
    };

    private static DateTimeOffset? DateOf(DateOnly? day) =>
        day is { } date ? new DateTimeOffset(date.ToDateTime(TimeOnly.MinValue)) : null;

    private static DateOnly? DayOf(DateTimeOffset? date) => date is { } chosen ? DateOnly.FromDateTime(chosen.DateTime) : null;

    private static ulong? AmountOf(double value) => double.IsNaN(value) || value < 0 ? null : (ulong)Math.Round(value);

    /// <summary>Asks for a folder to search in, which joins the Location list's latest folders; Cancel keeps the
    /// Location.</summary>
    private async Task BrowseAsync()
    {
        if (_isPicking)
            return;
        var picker = new FolderPicker();
        picker.FileTypeFilter.Add("*");
        WinRT.Interop.InitializeWithWindow.Initialize(picker, _window);
        _isPicking = true;
        string? folder;
        try
        {
            folder = (await picker.PickSingleFolderAsync())?.Path;
        }
        finally
        {
            _isPicking = false;
        }
        // A library or another shell folder has no path to search in.
        if (!string.IsNullOrEmpty(folder))
            await Model.ChooseFolderAsync(folder);
    }

    /// <summary>Shows the filter pane as the model holds it. With <paramref name="moveFocus"/>, a pane that opens takes
    /// the focus, and one that hides with the focus in it gives it to the search box.</summary>
    private void ShowFilterPane(bool moveFocus)
    {
        var show = Model.IsFilterPaneOpen;
        var focusInPane = moveFocus && XamlRoot is { } root &&
            FocusManager.GetFocusedElement(root) is DependencyObject focused && IsInside(focused, FilterPane);
        FilterPane.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        FiltersToggle.IsChecked = show;
        if (show && moveFocus)
            LocationList.Focus(FocusState.Keyboard);
        else if (focusInPane)
            Query.Focus(FocusState.Keyboard);
    }

    private static bool IsInside(DependencyObject element, DependencyObject container)
    {
        for (var current = element; current is not null; current = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(current))
        {
            if (current == container)
                return true;
        }
        return false;
    }

    private void Act(ResultRow? row, bool locate)
    {
        if (row is null)
            return;
        _ = Work.ObserveAsync(locate ? Model.ShowInCommanderAsync(row) : Model.OpenAsync(row));
    }

    /// <summary>Asks where to save every match and in which format, then exports.</summary>
    private async Task ExportAsync()
    {
        if (_isPicking || !Model.CanExport)
            return;
        var picker = new FileSavePicker { SuggestedFileName = Strings.Get("export", "file_name"), DefaultFileExtension = ".csv" };
        foreach (var (label, extension, _) in ExportFormats)
            picker.FileTypeChoices.Add(label, [extension]);
        WinRT.Interop.InitializeWithWindow.Initialize(picker, _window);

        _isPicking = true;
        try
        {
            if (await picker.PickSaveFileAsync() is not { } file)
                return;
            var format = ExportFormats.FirstOrDefault(choice =>
                string.Equals(choice.Extension, file.FileType, StringComparison.OrdinalIgnoreCase)).Format;
            var columns = ShownColumns().Select(column => column.Export).OfType<SearchExportColumn>().ToArray();
            await Model.ExportAsync(file.Path, format, columns);
        }
        finally
        {
            _isPicking = false;
        }
    }

    private void OnQueryKeyDown(object sender, KeyRoutedEventArgs args)
    {
        switch (args.Key)
        {
            case VirtualKey.Down when Model.Rows.Count > 0:
                args.Handled = Results.FocusRows(FocusState.Keyboard) || Results.Focus(FocusState.Keyboard);
                break;
            case VirtualKey.Enter:
                args.Handled = true;
                _ = Work.ObserveAsync(Model.EnterAsync(locate: IsDown(VirtualKey.Control)));
                break;
            case VirtualKey.Escape when Query.Text.Length > 0:
                args.Handled = true;
                Query.Text = string.Empty;
                break;
        }
    }

    // The page's own keys, which work in the search box too: Filters, Refresh and Export.
    private void OnPageKeyDown(object sender, KeyRoutedEventArgs args)
    {
        var control = IsDown(VirtualKey.Control);
        if (args.Key == VirtualKey.F && control && IsDown(VirtualKey.Shift) && !IsDown(VirtualKey.Menu))
        {
            args.Handled = true;
            Model.ShowFilterPane(!Model.IsFilterPaneOpen);
            return;
        }
        if (IsDown(VirtualKey.Menu) || IsDown(VirtualKey.Shift))
            return;
        switch (args.Key)
        {
            case VirtualKey.R when control:
                args.Handled = true;
                _ = Work.ObserveAsync(Model.RefreshAsync());
                break;
            case VirtualKey.S when control:
                args.Handled = true;
                _ = Work.ObserveAsync(ExportAsync());
                break;
        }
    }

    private void OnResultsKeyDown(object sender, KeyRoutedEventArgs args)
    {
        var control = IsDown(VirtualKey.Control);
        var shift = IsDown(VirtualKey.Shift);
        var alt = IsDown(VirtualKey.Menu);
        switch (args.Key)
        {
            // The table takes Enter with any modifier as Open, so the other Enter keys are taken before it.
            case VirtualKey.Enter when control && shift:
                args.Handled = true;
                _ = Work.ObserveAsync(Model.OpenLocationAsync());
                break;
            case VirtualKey.Enter when control:
                args.Handled = true;
                Act(Results.Selection.Current as ResultRow, locate: true);
                break;
            // Shift+Delete is the Delete key here, as in File Explorer's permanent delete.
            case VirtualKey.Delete when shift && !control && !alt:
                args.Handled = RunShortcut?.Invoke(new(VirtualKey.Delete)) == true;
                break;
            case VirtualKey.Escape:
                args.Handled = Query.Focus(FocusState.Keyboard);
                break;
            // The results keep the keyboard while the person moves through them; Tab reaches the inspector.
            case VirtualKey.Tab when !control && !shift && !alt && _shell.SearchInspector.IsOpen:
                args.Handled = _inspectorPane.FocusContent();
                break;
            default:
                // An Alt+Enter that no command takes now must not open the result.
                if (ModifiedKey.Read(args.Key) is { } shortcut)
                    args.Handled = RunShortcut?.Invoke(shortcut) == true || args.Key == VirtualKey.Enter && alt;
                break;
        }
    }

    /// <summary>When the row menu shows each item, from the settings. The window sets it.</summary>
    internal static ImmutableDictionary<SearchMenuItem, MenuItemVisibility> RowMenuChoices { get; set; } =
        ImmutableDictionary<SearchMenuItem, MenuItemVisibility>.Empty;

    /// <summary>Shows the row menu's items that the settings show for the focused row, with Shift read now.</summary>
    /// <returns>Whether any item shows; a menu without one does not open.</returns>
    private bool ApplyRowMenuChoices()
    {
        var folder = Results.Selection.Current is ResultRow { Entry.IsDirectory: true };
        var shown = RowMenu.Shown([.. _rowMenuEntries.Select(entry => entry.Item)], RowMenuChoices,
            IsDown(VirtualKey.Shift), folder);
        for (var position = 0; position < shown.Length; position++)
            _rowMenuEntries[position].Entry.Visibility = shown[position] ? Visibility.Visible : Visibility.Collapsed;
        return shown.Contains(true);
    }

    private void AddMenuSeparator()
    {
        var separator = new MenuFlyoutSeparator();
        _rowMenu.Items.Add(separator);
        _rowMenuEntries.Add((null, separator));
    }

    /// <summary>Adds the item of a command, which shows the key the person gave the command.</summary>
    private void AddCommand(SearchMenuItem setting, CommandId id, Func<string> text, string glyph)
    {
        var command = _shell.Commands.All.First(each => each.Id == id);
        AddMenuItem(setting, text, glyph, () => _shell.Commands.PrimaryShortcut(command), () => command.CanExecute(null),
            () => command.Execute(null));
    }

    private void AddMenuItem(SearchMenuItem setting, Func<string> text, string glyph, Func<Commands.Shortcut?> key,
        Func<bool> canRun, Action run)
    {
        var item = new MenuFlyoutItem { Icon = new FontIcon { Glyph = glyph } };
        _rowMenuEntries.Add((setting, item));
        item.Click += (_, _) => run();
        // The menu shows the acts the selection allows when it opens, as a disabled item rather than a gap, in the
        // current language.
        _rowMenu.Opening += (_, _) =>
        {
            item.Text = text();
            item.KeyboardAcceleratorTextOverride = Strings.ShortcutText(key());
            item.IsEnabled = canRun();
        };
        _rowMenu.Items.Add(item);
    }

    private static bool IsDown(VirtualKey key) =>
        (InputKeyboardSource.GetKeyStateForCurrentThread(key) & CoreVirtualKeyStates.Down) != 0;

    /// <summary>What a column needs from the index and gives to an export: its sort key, the
    /// facts its cells show and its export column. Name and Path are parts of the full path,
    /// which every export writes.</summary>
    private readonly record struct ColumnFacts(Column Column, SearchSortKey? Key, SearchFields Fields, SearchExportColumn? Export);
}

/// <summary>A row of Search's Location list: its folder, null for Everywhere, and its words, which change in place.</summary>
public sealed class LocationItem(string? folder) : INotifyPropertyChanged
{
    private string _text = string.Empty;

    internal string? Folder { get; } = folder;

    public string Text
    {
        get => _text;
        set
        {
            if (_text == value)
                return;
            _text = value;
            PropertyChanged?.Invoke(this, new(nameof(Text)));
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    // The list's item names its row to Narrator and to type-ahead by this text.
    public override string ToString() => Text;
}
