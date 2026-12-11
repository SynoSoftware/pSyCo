using System.ComponentModel;
using Kit.Controls;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Syno.Index;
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

    internal static readonly (string Label, string Extension, SearchExportFormat Format)[] ExportFormats =
    [
        ("Comma-separated values", ".csv", SearchExportFormat.Csv),
        ("Tab-separated values", ".tsv", SearchExportFormat.Tsv),
        ("Text, one path per line", ".txt", SearchExportFormat.Txt)
    ];

    private readonly nint _window;
    private readonly ColumnFacts[] _columns;
    private readonly MenuFlyout _rowMenu = new();
    private long _shownList;
    private bool _isPicking;

    /// <param name="window">The window that owns the Save dialog.</param>
    internal SearchPage(Search model, nint window)
    {
        Model = model;
        _window = window;
        InitializeComponent();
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
        _ = Work.ObserveAsync(model.SetFieldsAsync(FieldsOf(_columns.Where(column => column.Column.IsVisible))));

        AddMenuItem("Open", Segoe.ExternalLink, "Enter", () => model.CanAct, () => Act(Results.Selection.Current as ResultRow, locate: false));
        AddMenuItem("Show in Commander", Segoe.LocateFixed, "Ctrl+Enter", () => model.CanAct,
            () => Act(Results.Selection.Current as ResultRow, locate: true));
        AddMenuItem("Open file location", Segoe.FolderOpen, "Ctrl+Shift+Enter", () => model.CanOpenLocation,
            () => _ = Work.ObserveAsync(model.OpenLocationAsync()));
        _rowMenu.Items.Add(new MenuFlyoutSeparator());
        AddMenuItem("Copy path", Segoe.Link, "Ctrl+Shift+C", () => model.CanCopy, () => _ = Work.ObserveAsync(model.CopyPathsAsync()));
        AddMenuItem("Copy name", CommandIcons.Rename, string.Empty, () => model.CanCopy,
            () => _ = Work.ObserveAsync(model.CopyNamesAsync()));
        AddMenuItem("Copy to folder…", CommandIcons.For(CommandId.Copy), "F5", () => model.CanOperate,
            () => _ = Work.ObserveAsync(model.CopyToFolderAsync()));
        AddMenuItem("Move to folder…", CommandIcons.For(CommandId.Move), "F6", () => model.CanOperate,
            () => _ = Work.ObserveAsync(model.MoveToFolderAsync()));
        AddMenuItem("Delete", CommandIcons.For(CommandId.Delete), "F8", () => model.CanOperate,
            () => _ = Work.ObserveAsync(model.DeleteAsync()));
        _rowMenu.Items.Add(new MenuFlyoutSeparator());
        AddMenuItem("Properties", Segoe.Info, "Alt+Enter", () => model.CanShowProperties,
            () => _ = Work.ObserveAsync(model.ShowPropertiesAsync()));

        model.PropertyChanged += OnModelChanged;
        model.SelectionReplaced += row => Results.Selection = row is null ? Selection.Empty : new Selection([row], row);
        Query.TextChanged += (_, _) => _ = Work.ObserveAsync(model.FindAsync(Query.Text));
        Query.PreviewKeyDown += OnQueryKeyDown;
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
    }

    internal Search Model { get; }

    /// <summary>Puts the caret in the search box with its text selected, so typing replaces it.</summary>
    internal bool FocusQuery()
    {
        if (!Query.Focus(FocusState.Programmatic))
            return false;
        Query.SelectAll();
        return true;
    }

    /// <summary>Shows <paramref name="text"/> in the search box and searches for it at once, as Enter does.</summary>
    internal async Task FindNowAsync(string text)
    {
        Query.Text = text;
        _ = Work.ObserveAsync(Model.FindAsync(text));
        await Model.SubmitAsync();
    }

    internal void SetShown(bool shown)
    {
        if (!shown)
            _rowMenu.Hide();
        Model.SetShown(shown);
    }

    public static string NoticeGlyph(string notice, bool isError) =>
        notice.Length == 0 ? string.Empty : isError ? Segoe.CircleX : Segoe.TriangleAlert;

    public static Tone NoticeTone(bool isError) => isError ? Tone.Critical : Tone.Caution;

    public static string NoticeName(bool isError) => isError ? "Error" : "Warning";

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
        if (args.PropertyName != nameof(Search.Rows))
            return;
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
        var picker = new FileSavePicker { SuggestedFileName = "Search results", DefaultFileExtension = ".csv" };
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

    /// <summary>Enter acts on the current result, or the first, as soon as the typed text's
    /// results are listed, so a person types a name and presses Enter to reach it.</summary>
    private async Task SubmitAsync(bool locate)
    {
        if (!await Model.SubmitAsync())
            return;
        var row = Results.Selection.Current is ResultRow current && Model.Holds(current) ? current : Model.Rows[0];
        Act(row, locate);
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
                _ = Work.ObserveAsync(SubmitAsync(locate: IsDown(VirtualKey.Control)));
                break;
            case VirtualKey.Escape when Query.Text.Length > 0:
                args.Handled = true;
                Query.Text = string.Empty;
                break;
        }
    }

    // The page's own keys, which work in the search box too: Refresh, Export, and Total Commander's
    // F5 Copy, F6 Move and F8 Delete of the selected results, as on the Commander page.
    private void OnPageKeyDown(object sender, KeyRoutedEventArgs args)
    {
        var control = IsDown(VirtualKey.Control);
        if (IsDown(VirtualKey.Menu) || IsDown(VirtualKey.Shift))
            return;
        switch (args.Key)
        {
            case VirtualKey.R when control:
                args.Handled = true;
                _ = Work.ObserveAsync(Model.RefreshAsync());
                break;
            case VirtualKey.F5 when !control:
                args.Handled = true;
                _ = Work.ObserveAsync(Model.CopyToFolderAsync());
                break;
            case VirtualKey.F6 when !control:
                args.Handled = true;
                _ = Work.ObserveAsync(Model.MoveToFolderAsync());
                break;
            case VirtualKey.F8 when !control:
                args.Handled = true;
                _ = Work.ObserveAsync(Model.DeleteAsync());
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
            case VirtualKey.Enter when alt:
                args.Handled = true;
                _ = Work.ObserveAsync(Model.ShowPropertiesAsync());
                break;
            case VirtualKey.C when control && shift:
                args.Handled = true;
                _ = Work.ObserveAsync(Model.CopyPathsAsync());
                break;
            // A list key, so the search box keeps Delete for its text.
            case VirtualKey.Delete when !control && !alt:
                args.Handled = true;
                _ = Work.ObserveAsync(Model.DeleteAsync());
                break;
            case VirtualKey.Escape:
                args.Handled = Query.Focus(FocusState.Keyboard);
                break;
        }
    }

    private void AddMenuItem(string text, string glyph, string key, Func<bool> canRun, Action run)
    {
        var item = new MenuFlyoutItem
        {
            Text = text,
            Icon = new FontIcon { Glyph = glyph },
            KeyboardAcceleratorTextOverride = key,
        };
        item.Click += (_, _) => run();
        // The menu shows the acts the selection allows when it opens, as a disabled item rather than a gap.
        _rowMenu.Opening += (_, _) => item.IsEnabled = canRun();
        _rowMenu.Items.Add(item);
    }

    private static bool IsDown(VirtualKey key) =>
        (InputKeyboardSource.GetKeyStateForCurrentThread(key) & CoreVirtualKeyStates.Down) != 0;

    /// <summary>What a column needs from the index and gives to an export: its sort key, the
    /// facts its cells show and its export column. Name and Path are parts of the full path,
    /// which every export writes.</summary>
    private readonly record struct ColumnFacts(Column Column, SearchSortKey? Key, SearchFields Fields, SearchExportColumn? Export);
}
