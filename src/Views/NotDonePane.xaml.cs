using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Syno.SyCo.ViewModels;
using Syno.TableView;

namespace Syno.SyCo.Views;

/// <summary>
/// The Not done tab of the File operations page: the files that were not done, grouped by reason or by folder, and the
/// line of facts under them. The pane renders <see cref="ProblemReview"/> and owns only focus, layout and the row menus.
/// </summary>
public sealed partial class NotDonePane : UserControl
{
    // Below this width the reason table keeps Name, Folder and Detail: the size of the chosen files is under the table.
    private const double RoomyWidth = 852;
    private const double FolderRowHeight = 36;

    private readonly OperationLanes _lanes;
    private readonly Action<Problem> _compare;
    private readonly Action<Problem> _show;
    private readonly Action<Problem> _copyPath;
    private readonly (Column Column, ProblemReason Reason)[] _reasonColumns;
    // What FitSize last showed of the reason table's columns: Operation and Size. Null before the first layout.
    private (bool Operation, bool Size)? _shownColumns;
    private bool _wantsFocus;

    /// <param name="lanes">The page's model, which tells whether a Not done tab is open.</param>
    /// <param name="confirmReplace">Asks before several files are overwritten: how many, and their folder when it is one.</param>
    /// <param name="compare">Compares both files of one name.</param>
    /// <param name="show">Shows the file in Commander.</param>
    /// <param name="copyPath">Puts the file's path on the clipboard, as the panel's Copy path does.</param>
    internal NotDonePane(Problems problems, Operations operations, OperationLanes lanes, Func<int, string?, Task<bool>> confirmReplace,
        Action<Problem> compare, Action<Problem> show, Action<Problem> copyPath)
    {
        _lanes = lanes;
        _compare = compare;
        _show = show;
        _copyPath = copyPath;
        Model = new ProblemReview(problems, operations, lanes, confirmReplace);
        InitializeComponent();

        _reasonColumns =
        [
            (InUseColumn, ProblemReason.InUse),
            (AccessDeniedColumn, ProblemReason.AccessDenied),
            (ExistsColumn, ProblemReason.Exists),
            (KeptNewerColumn, ProblemReason.KeptNewer),
            (KeptSameDateColumn, ProblemReason.KeptSameDate),
            (UnreadableColumn, ProblemReason.Unreadable),
            (TooLargeColumn, ProblemReason.TooLarge),
            (NotFoundColumn, ProblemReason.NotFound),
            (OtherColumn, ProblemReason.Other),
            (DamagedColumn, ProblemReason.Damaged)
        ];
        // The reasons give every sort the same key, so they keep their order and only the files of a reason are sorted.
        Reasons.Schema<ProblemRow>().Key(static row => row.RowKey)
            .Hierarchy(NameColumn, static row => row.Children, static row => row.IsExpanded, SetExpanded)
            .SortKey(NameColumn, static row => row.IsReason ? string.Empty : row.Name, StringComparer.CurrentCultureIgnoreCase)
            .SortKey(PlaceColumn, static row => row.IsReason ? string.Empty : row.Place, StringComparer.CurrentCultureIgnoreCase)
            .SortKey(SizeColumn, static row => row.SizeValue, emptyLast: true);
        Model.InShownOrder = InShownOrder;
        Reasons.Placeholder = Placeholder.Loading;
        Reasons.RealizedItemsChanged += (_, _) => FocusWhenWanted();
        Folders.RealizedItemsChanged += (_, _) => FocusWhenWanted();
        Reasons.SelectionChanged += (_, selection) => Model.Select(selection.Items);
        Reasons.ItemContextRequested += (_, request) =>
        {
            Model.Select(request.SelectedItems);
            ShowMenu(request);
        };
        Folders.Schema<ProblemFolder>().Key(static folder => folder.Key).Hierarchy(FolderColumn, static folder => folder.Children,
            static folder => folder.IsExpanded, (folder, isExpanded) => Model.SetExpanded(folder, isExpanded));
        Folders.Placeholder = Placeholder.Loading;
        Folders.SelectionChanged += (_, selection) => SelectFolders(selection.Items);
        Folders.ItemContextRequested += (_, request) =>
        {
            SelectFolders(request.SelectedItems);
            ShowMenu(request);
        };
        Folders.AddHandler(TappedEvent, new TappedEventHandler(OnFolderTapped), handledEventsToo: true);
        SizeChanged += (_, _) => FitSize();

        Model.PropertyChanged += (_, change) =>
        {
            switch (change.PropertyName)
            {
                case nameof(ProblemReview.Facts):
                    ShowFacts();
                    break;
                case nameof(ProblemReview.ShowsOperations):
                    FitSize();
                    break;
            }
        };
        Model.ReasonsChanged += ShowReasons;
        Model.FoldersChanged += ShowFolders;

        Loaded += (_, _) =>
        {
            Strings.Changed += ApplyText;
            ApplyText();
        };
        Unloaded += (_, _) => Strings.Changed -= ApplyText;
        ApplyText();
        ShowFacts();
    }

    public ProblemReview Model { get; }

    /// <summary>The root of the XAML's text bindings.</summary>
    internal Catalogue Catalogue => Catalogue.Shared;

    /// <summary>Whether the files are grouped by folder; otherwise by reason.</summary>
    internal bool ShowsFolders
    {
        get => Model.ShowsFolders;
        set
        {
            Reasons.Visibility = Shown(!value);
            Folders.Visibility = Shown(value);
            Model.ShowsFolders = value;
        }
    }

    /// <summary>Gives the focus to the first row of the open tab. The files are read after the tab opens, so the focus can
    /// come with them.</summary>
    /// <returns>False while the tab has no row.</returns>
    internal bool FocusContent()
    {
        _wantsFocus = !FocusList(FocusState.Keyboard);
        return !_wantsFocus;
    }

    internal bool FocusList(FocusState state) => Model.ShowsFolders
        ? !Model.Folders.IsEmpty && Folders.FocusRows(state)
        : Model.Rows.Count != 0 && Reasons.FocusRows(state);

    private void SetExpanded(ProblemRow row, bool isExpanded)
    {
        if (row is ReasonLine line)
            Model.SetExpanded(line, isExpanded);
    }

    /// <summary>Sets the text that code builds: the tables' words and column names, and what the model words.</summary>
    private void ApplyText()
    {
        Reasons.Strings = Strings.Table;
        Folders.Strings = Strings.Table;
        NameColumn.DisplayName = Strings.Get("operations", "name");
        PlaceColumn.DisplayName = Strings.Get("problems", "folder");
        OperationColumn.DisplayName = Strings.Get("operations", "operation");
        DetailColumn.DisplayName = Strings.Get("problems", "detail");
        SizeColumn.DisplayName = Strings.Get("search", "size");
        FolderColumn.DisplayName = Strings.Get("problems", "folder");
        CountColumn.DisplayName = Strings.Get("problems", "count");
        InUseColumn.DisplayName = Strings.Get("problems", "column_in_use");
        AccessDeniedColumn.DisplayName = Strings.Get("problems", "column_denied");
        ExistsColumn.DisplayName = Strings.Get("problems", "column_exists");
        KeptNewerColumn.DisplayName = Strings.Get("problems", "column_kept_newer");
        KeptSameDateColumn.DisplayName = Strings.Get("problems", "column_kept_same_date");
        UnreadableColumn.DisplayName = Strings.Get("problems", "column_unreadable");
        TooLargeColumn.DisplayName = Strings.Get("problems", "column_too_large");
        NotFoundColumn.DisplayName = Strings.Get("problems", "column_not_found");
        OtherColumn.DisplayName = Strings.Get("problems", "column_rest");
        DamagedColumn.DisplayName = Strings.Get("problems", "column_damaged");
        Model.RefreshText();
        // The rows are worded again, so a table that is sorted by their words reads its keys again.
        if (Reasons.Sort is not null)
            Reasons.RefreshView();
    }

    private IEnumerable<Problem> InShownOrder(IEnumerable<Problem> files)
    {
        if (Reasons.Sort is not { } sort)
            return files;
        var isDescending = sort.Direction == SortDirection.Descending;
        if (ReferenceEquals(sort.Column, SizeColumn))
        {
            // A file without a size stands last in both directions, as in the table.
            var known = files.OrderBy(static file => file.Size is null);
            return isDescending ? known.ThenByDescending(static file => file.Size) : known.ThenBy(static file => file.Size);
        }
        Func<Problem, string> key = ReferenceEquals(sort.Column, NameColumn) ? static file => file.Name : static file => file.Place;
        return isDescending ? files.OrderByDescending(key, StringComparer.CurrentCultureIgnoreCase)
            : files.OrderBy(key, StringComparer.CurrentCultureIgnoreCase);
    }

    private void ShowReasons(IReadOnlyList<ProblemRow>? selection)
    {
        var hadFocus = HasFocus(Reasons);
        // A new list, because the table reads a reason's files again only then.
        Reasons.ItemsSource = Model.Rows.ToArray();
        Reasons.Placeholder = Placeholder.Empty;
        if (selection is [var first, ..])
        {
            var current = Reasons.Selection.Current as ProblemRow;
            var target = selection.FirstOrDefault(row => Equals(row.RowKey, current?.RowKey)) ?? first;
            Reasons.Selection = new Selection(selection, target);
            // The buttons act on the selected rows, so the table shows them. The table reveals the row when it has
            // laid out the new list, and the focus that was in the table goes to that row with the reveal.
            Reasons.ScrollIntoView(target);
            if (hadFocus)
                Reasons.FocusRows(FocusState.Programmatic);
        }
        else if (selection is not null)
        {
            // An answer took a whole reason, so nothing stays selected. The row that had the focus keeps it.
            Reasons.Selection = new Selection([], Reasons.Selection.Current);
        }
    }

    private void ShowFolders(bool isChoiceNew)
    {
        var present = _reasonColumns.Select(static column => column.Reason)
            .Where(reason => Model.Folders.Any(folder => folder.CountOf(reason) != 0)).ToHashSet();
        var layout = Folders.Layout;
        if (_reasonColumns.Any(column => layout.VisibilityOverrides.GetValueOrDefault(column.Column.Id!, true) != present.Contains(column.Reason)))
        {
            Folders.Layout = layout with
            {
                VisibilityOverrides = _reasonColumns.ToDictionary(static column => column.Column.Id!, column => present.Contains(column.Reason))
            };
        }
        Folders.ItemsSource = Model.Folders.ToArray();
        Folders.Placeholder = Placeholder.Empty;
        if (isChoiceNew)
            Folders.Selection = new Selection(Model.Folders.Where(Model.IsChosen));
    }

    // The tab opened before its table showed a row, so the focus stayed on the tabs. The table has laid out its rows
    // now, and the first row takes the focus. When the person has moved the focus from the tabs meanwhile, it stays
    // where they put it.
    private void FocusWhenWanted()
    {
        if (!_wantsFocus)
            return;
        var focused = XamlRoot is { } root ? FocusManager.GetFocusedElement(root) as DependencyObject : null;
        // On the tabs, on the empty table, or nowhere.
        var isOnTabs = focused is null || VisualTree.Ancestor<SelectorBar>(focused, this) is not null ||
            VisualTree.IsWithin(focused, Reasons) || VisualTree.IsWithin(focused, Folders);
        _wantsFocus = _lanes.ShowsNotDone && isOnTabs && !FocusList(FocusState.Keyboard);
    }

    private void SelectFolders(IReadOnlyList<object> items) => Model.Select([.. items.OfType<ProblemFolder>()]);

    // A press on a count chooses that reason of the pressed row, and a press beside the counts the whole row.
    private void OnFolderTapped(object sender, TappedRoutedEventArgs args)
    {
        var source = args.OriginalSource as DependencyObject;
        if (VisualTree.Ancestor<ListViewItem>(source, Folders) is null || VisualTree.Ancestor<ButtonBase>(source, Folders) is not null)
            return;
        // The table can tell of the new selection after this event, and a new selection forgets the reason.
        SelectFolders(Folders.Selection.Items);
        Model.ChooseReason(VisualTree.Ancestor<ProblemCount>(source, Folders) is { IsBlank: false } count ? count.Reason : null);
    }

    private void FitSize()
    {
        // The column headings take the rest.
        Model.FolderRoom = Math.Max(4, (int)(ActualHeight / FolderRowHeight) - 3);
        var isRoomy = ActualWidth == 0 || ActualWidth >= RoomyWidth;
        var columns = (Operation: isRoomy && Model.ShowsOperations, Size: isRoomy);
        if (columns == _shownColumns)
            return;
        _shownColumns = columns;
        // Every other choice of the person in the table's layout stays. A table cannot stay sorted by a column that goes.
        var layout = Reasons.Layout;
        var shown = new Dictionary<string, bool>(layout.VisibilityOverrides)
        {
            [OperationColumn.Id!] = columns.Operation,
            [SizeColumn.Id!] = columns.Size
        };
        var sortGoes = layout.SortColumnId is { } sorted && shown.TryGetValue(sorted, out var isShown) && !isShown;
        Reasons.Layout = layout with { VisibilityOverrides = shown, SortColumnId = sortGoes ? null : layout.SortColumnId };
    }

    /// <summary>Shows the facts about the chosen files. The parts keep their elements while only their files change, so the
    /// focus stays on them.</summary>
    private void ShowFacts()
    {
        var facts = Model.Facts;
        // One file has its size among its facts.
        Total.Text = facts.Single is null ? facts.Total : string.Empty;
        CompareButton.IsEnabled = facts.Single?.CanCompare == true;
        ShowButton.IsEnabled = facts.Single is not null;

        List<(string Label, string Text, ProblemPart? Part)> items = [];
        for (var index = 0; index < facts.Parts.Length; index++)
            items.Add((index == 0 ? facts.Label : string.Empty, facts.Parts[index].Text, facts.Parts.Length > 1 ? facts.Parts[index] : null));
        foreach (var (label, text) in facts.Pairs)
            items.Add((label, text, null));

        var shown = FactsLine.Children.OfType<FactView>().ToArray();
        if (shown.Length != items.Count || shown.Where((view, index) => !view.Take(items[index].Label, items[index].Text, items[index].Part)).Any())
        {
            var hadFocus = HasFocus(FactsLine);
            FactsLine.Children.Clear();
            foreach (var (label, text, part) in items)
                FactsLine.Children.Add(new FactView(label, text, part, Model.Narrow));
            if (hadFocus)
                FocusList(FocusState.Programmatic);
        }
    }

    // The button goes once the finishing run starts, and the list stays.
    private void OnUnlock(object sender, RoutedEventArgs args)
    {
        if (UnlockButton.FocusState is not FocusState.Unfocused and var state)
            FocusList(state);
    }

    private void OnCompare(object sender, RoutedEventArgs args)
    {
        if (Model.Facts.Single is { } problem)
            _compare(problem);
    }

    private void OnShow(object sender, RoutedEventArgs args)
    {
        if (Model.Facts.Single is { } problem)
            _show(problem);
    }

    // The row menu has the commands of the title line and, for one file, Compare, Show and Copy path.
    private void ShowMenu(ItemContextRequestedEventArgs request)
    {
        var menu = new MenuFlyout();
        Add(Strings.Get("operations", "keep_both"), Segoe.FilePlus, Model.KeepBoth);
        Add(Strings.Get("operations", "replace"), Segoe.ArrowLeftRight, Model.Replace);
        Add(Strings.Get("buttons", "retry"), Segoe.RotateCw, Model.Retry);
        Add(Strings.Get("operations", "skip"), Segoe.Ban, Model.Skip);
        if (Model.Facts.Single is { } problem)
        {
            menu.Items.Add(new MenuFlyoutSeparator());
            if (problem.CanCompare)
                AddAction(Strings.Get("problems", "compare"), Segoe.Columns2, () => _compare(problem));
            AddAction(Strings.Get("problems", "show"), Segoe.LocateFixed, () => _show(problem));
            AddAction(Strings.Caption(CommandId.CopyPaths), Segoe.Link, () => _copyPath(problem));
        }
        if (request.Position is { } point)
            menu.ShowAt(request.Target, point);
        else
            menu.ShowAt(request.Target);

        void Add(string text, string glyph, ProblemCommand command) =>
            menu.Items.Add(new MenuFlyoutItem { Text = text, Icon = new FontIcon { Glyph = glyph }, Command = command.Command });

        void AddAction(string text, string glyph, Action run)
        {
            var item = new MenuFlyoutItem { Text = text, Icon = new FontIcon { Glyph = glyph } };
            item.Click += (_, _) => run();
            menu.Items.Add(item);
        }
    }

    private bool HasFocus(UIElement area) => XamlRoot is { } root &&
        VisualTree.IsWithin(FocusManager.GetFocusedElement(root) as DependencyObject, area);

    private static Visibility Shown(bool isShown) => isShown ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>One fact under the table: a label with its value, or a count that a press chooses alone.</summary>
    private sealed partial class FactView : StackPanel
    {
        private readonly string _label;
        private readonly string _text;
        private ProblemPart? _part;

        internal FactView(string label, string text, ProblemPart? part, Action<ProblemPart> choose)
        {
            _label = label;
            _text = text;
            _part = part;
            Orientation = Orientation.Horizontal;
            Spacing = 8;
            if (label.Length != 0)
                Children.Add(new TextBlock { Text = label, Style = (Style)Application.Current.Resources["SecondaryTextStyle"] });
            if (part is null)
            {
                Children.Add(new TextBlock { Text = text, Style = (Style)Application.Current.Resources["BodyTextStyle"] });
                return;
            }
            var link = new HyperlinkButton { Content = text, VerticalAlignment = VerticalAlignment.Center };
            ToolTipService.SetToolTip(link, Strings.Get("problems", "choose_tip"));
            link.Click += (_, _) => choose(_part!);
            Children.Add(link);
        }

        /// <summary>Takes the new files of the same fact.</summary>
        /// <returns>False when the fact reads differently, so it needs a new view.</returns>
        internal bool Take(string label, string text, ProblemPart? part)
        {
            if (label != _label || text != _text || (part is null) != (_part is null))
                return false;
            _part = part;
            return true;
        }
    }
}
