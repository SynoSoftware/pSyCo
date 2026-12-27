using Kit.Controls;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Syno.Files;
using Syno.SyCo.ViewModels;
using Syno.TableView;
using Windows.System;
using Windows.UI.Core;
using Windows.UI.ViewManagement;

namespace Syno.SyCo.Views;

/// <summary>
/// The File operations page: the queue of every operation, Mirror's questions and the files that were not done. The page
/// renders <see cref="OperationLanes"/> and owns only focus, the row menu and what has room.
/// </summary>
public sealed partial class OperationsPage : UserControl
{
    // A lane is 48 narrower than the window. From and To show from a window of 1084 on: the seven columns then have
    // room above their least widths, which add up to 902. Speed and Time left show from a window of 662 on, where # at
    // 52, Operation at the 150 that the table's fill leaves a column, and 400 for Status, Speed and Time left fit.
    private const double PathsWidth = 1036;
    private const double SpeedWidth = 614;
    // The lines' columns at their least widths, with their gaps.
    private const double LinesWidth = 858;
    // A table's heading and one row. With less room above an open Mirror question, the question takes the table's place.
    private const double LeastTableHeight = 80;
    // Below this height the page gives the space around its parts to the parts.
    private const double RoomyHeight = 440;
    // From this height on the facts have room also beside a Mirror question.
    private const double TallHeight = 640;
    // Below this height a drive card shows one line.
    private const double WholeCardsHeight = 600;
    private readonly MenuFlyout _rowMenu = new();
    // Below this width the Not done tab's first line leaves out what is settled, and Find is narrow.
    private const double NotDoneNamesWidth = 852;
    // The Transfers tab's icon while a Mirror question waits, so the question shows from the Deletes tab too.
    private readonly FontIcon _questionIcon;
    // The icon of the Not done by reason tab while files were not done.
    private readonly FontIcon _notDoneIcon;
    private bool _notDoneIsWide = true;
    // The tab that was open when the page last left the view; null before that.
    private object? _tabWhenLeft;
    private readonly UISettings _system = new();
    // When the Mirror question that shows took its place, in milliseconds of Environment.TickCount64.
    private long? _mirrorShownAt;
    private bool _isRoomy = true;
    // The columns that the page's width shows; the tables start with all of them.
    private bool _showsPaths = true;
    private bool _showsSpeed = true;
    private bool _linesAreWide = true;
    private readonly MenuFlyoutItem _pauseItem;
    private readonly MenuFlyoutItem _resumeItem;
    private readonly MenuFlyoutItem _stopItem;
    private readonly MenuFlyoutItem _moveUpItem;
    private readonly MenuFlyoutItem _moveDownItem;
    private readonly MenuFlyoutItem _runNowItem;
    private readonly MenuFlyoutSubItem _atOnceItem = new() { Icon = new FontIcon { Glyph = Segoe.Files } };
    private readonly MenuFlyoutItem _clearItem;
    private readonly MenuFlyoutItem _showFilesItem;
    private readonly MenuFlyoutItem _editItem;
    private readonly MenuFlyoutItem _retryItem;
    private readonly MenuFlyoutItem _unlockItem;

    /// <param name="confirmReplace">Asks before several files are overwritten: how many, and their folder when it is one.</param>
    /// <param name="compare">Compares both files of one name.</param>
    /// <param name="show">Shows the file in Commander.</param>
    /// <param name="copyPath">Puts the file's path on the clipboard.</param>
    internal OperationsPage(Operations operations, Problems problems, MainViewModel shell,
        Func<InterruptedOperation, Task<bool>> confirmDelete, Func<LaneQuestion, Task<bool>> ask,
        Func<int, string?, Task<bool>> confirmReplace, Action<Problem> compare, Action<Problem> show, Action<Problem> copyPath)
    {
        Model = new OperationLanes(operations, problems, shell, confirmDelete, ask);
        NotDone = new NotDonePane(problems, operations, Model, confirmReplace, compare, show, copyPath);
        InitializeComponent();
        _questionIcon = new FontIcon
        {
            FontFamily = Segoe.Font, Glyph = Segoe.CircleQuestionMark, Style = (Style)Resources["QuestionTabIconStyle"]
        };
        _notDoneIcon = new FontIcon
        {
            FontFamily = Segoe.Font, Glyph = Segoe.TriangleAlert, Style = (Style)Resources["QuestionTabIconStyle"]
        };

        foreach (var (table, lane, position, operation, from, status, left, speed, timeLeft) in new[]
        {
            (TransfersTable, OperationLane.Transfers, TransfersPositionColumn, TransfersOperationColumn, TransfersFromColumn,
                TransfersStatusColumn, TransfersLeftColumn, TransfersSpeedColumn, TransfersTimeLeftColumn),
            (DeletesTable, OperationLane.Deletes, DeletesPositionColumn, DeletesOperationColumn, DeletesFromColumn,
                DeletesStatusColumn, DeletesLeftColumn, DeletesSpeedColumn, DeletesTimeLeftColumn)
        })
        {
            // A click on # brings the queue's order back after another sort. Rows without a place, and values that
            // are not known, come last.
            table.Schema<LaneRow>().Key(static row => row.Key)
                .SortKey(position, static row => row.Place, emptyLast: true)
                .SortKey(operation, static row => row.Title, StringComparer.CurrentCultureIgnoreCase)
                .SortKey(from, static row => row.From, StringComparer.CurrentCultureIgnoreCase)
                .SortKey(status, static row => row.StatusOrder)
                .SortKey(left, static row => row.AmountLeft, emptyLast: true)
                .SortKey(speed, static row => row.SpeedNow, emptyLast: true)
                .SortKey(timeLeft, static row => row.SecondsLeft, emptyLast: true)
                // A drag moves the operations that the engine can order, among themselves. A row that works, an
                // interrupted one and an ended one keep their place.
                .Order(position, static row => row.CanOrder ? row.Place : null,
                    () => lane == OperationLane.Deletes ? Model.Deletes : Model.Transfers);
            table.ReorderRequested += (_, request) => Model.Reorder(request.Items, request.Before);
            table.SelectionChanged += (_, selection) => Model.Select(lane, selection.Items);
            table.ItemContextRequested += (_, request) =>
            {
                Model.Select(lane, request.SelectedItems);
                _editItem!.Visibility = lane == OperationLane.Transfers ? Visibility.Visible : Visibility.Collapsed;
                _unlockItem!.Visibility = lane == OperationLane.Deletes ? Visibility.Visible : Visibility.Collapsed;
                SetMenuText(_unlockItem, Model.Unlock.Word, string.Empty);
                _atOnceItem.Visibility = _editItem.Visibility;
                FilesAtOnceMenu.Fill(_atOnceItem, Model.SelectedDrives);
                if (request.Position is { } point)
                    _rowMenu.ShowAt(request.Target, point);
                else
                    _rowMenu.ShowAt(request.Target);
            };
            // Enter and a double-click act on their row, also while it has the focus and is not selected.
            table.ItemInvoked += (_, invoked) =>
            {
                if (!invoked.SelectedItems.Contains(invoked.Item))
                {
                    table.Selection = new Selection([invoked.Item], invoked.Item);
                    Model.Select(lane, [invoked.Item]);
                }
                Model.Open.Execute(null);
            };
            table.PreviewKeyDown += OnLaneKey;
        }
        TransfersTable.Schema<LaneRow>()
            .SortKey(TransfersToColumn, static row => row.To, StringComparer.CurrentCultureIgnoreCase);
        DeletesTable.Schema<LaneRow>().SortKey(DeletesItemsColumn, static row => row.ItemsDone, emptyLast: true);
        Tabs.SelectionChanged += (_, _) => OpenSelectedTab();
        GroupBy.SelectedIndex = NotDone.ShowsFolders ? 1 : 0;
        GroupBy.SelectionChanged += (_, _) => GroupNotDone(GroupBy.SelectedIndex == 1);
        FindBox.TextChanged += (_, _) => NotDone.Model.Find = FindBox.Text;
        NotDone.Model.PropertyChanged += (_, change) =>
        {
            switch (change.PropertyName)
            {
                case nameof(ProblemReview.Find) when FindBox.Text.Trim() != NotDone.Model.Find:
                    FindBox.Text = NotDone.Model.Find;
                    break;
                case nameof(ProblemReview.CountText):
                    ShowNotDoneTab();
                    break;
            }
        };
        foreach (var answer in new[] { UndoButton, RetryButton, KeepBothButton, ReplaceButton, SkipButton })
        {
            // A pressed answer is off while its files are copied, and a button that is off can't keep the focus. The
            // list takes it, and the tabs when the answer took the last file.
            answer.IsEnabledChanged += (_, _) =>
            {
                if (!answer.IsEnabled && answer.FocusState != FocusState.Unfocused && !NotDone.FocusList(FocusState.Programmatic))
                    Tabs.Focus(FocusState.Programmatic);
            };
        }
        PreviewKeyDown += OnPageKey;
        Model.FilesRequested += ShowFilesOf;
        Model.Clearing += rows =>
        {
            TransfersTable.Release(rows);
            DeletesTable.Release(rows);
            // The focused row goes with the clear. The model removes the rows before this handler's caller returns,
            // so the queued call then moves the focus to the row that the table holds current.
            if (FocusIn(OpenTable) is { } state)
                DispatcherQueue.TryEnqueue(() => OpenTable.FocusRows(state));
        };
        Model.Replacing += (old, row) =>
        {
            if (TransfersTable.Selection.Items is not [var only] || !ReferenceEquals(only, old))
                return;
            TransfersTable.Selection = new Selection([row], row);
            if (FocusIn(TransfersTable) is { } state)
                DispatcherQueue.TryEnqueue(() => TransfersTable.FocusRows(state));
        };
        // Edit is off once its operation ended, and a button that is off can't keep the focus.
        EditButton.IsEnabledChanged += (_, _) =>
        {
            if (!EditButton.IsEnabled && EditButton.FocusState != FocusState.Unfocused)
                OpenTable.FocusRows(FocusState.Programmatic);
        };
        Model.SortKeysChanged += (lane, rows) =>
        {
            var table = lane == OperationLane.Deletes ? DeletesTable : TransfersTable;
            if (table.Sort is not null)
                table.RefreshView(rows);
        };
        TransfersTab.Loaded += (_, _) => HoldTabWidth(TransfersTab, OperationLane.Transfers);
        DeletesTab.Loaded += (_, _) => HoldTabWidth(DeletesTab, OperationLane.Deletes);
        // The menu is ready before the model's first change, because that change words its items.
        _showFilesItem = AddMenuItem(Segoe.ListX, Model.ShowFiles);
        _editItem = AddMenuItem(Segoe.Pencil, Model.Edit);
        _retryItem = AddMenuItem(Segoe.RotateCw, Model.Retry);
        _unlockItem = AddMenuItem(UnlockGlyph, Model.Unlock.Accept);
        _rowMenu.Items.Add(new MenuFlyoutSeparator());
        _pauseItem = AddMenuItem(Segoe.Pause, Model.Pause);
        _resumeItem = AddMenuItem(Segoe.Play, Model.Resume);
        _stopItem = AddMenuItem(StopGlyph, Model.Stop);
        _rowMenu.Items.Add(new MenuFlyoutSeparator());
        _moveUpItem = AddMenuItem(Segoe.ArrowUp, Model.MoveUp);
        _moveDownItem = AddMenuItem(Segoe.ArrowDown, Model.MoveDown);
        _runNowItem = AddMenuItem(Segoe.ArrowUpToLine, Model.RunNow);
        _rowMenu.Items.Add(_atOnceItem);
        _rowMenu.Items.Add(new MenuFlyoutSeparator());
        _clearItem = AddMenuItem(Segoe.Eraser, Model.Clear);
        Lanes.SizeChanged += (_, size) =>
        {
            FitLanes(size.NewSize.Width);
            ShowTables();
        };
        // The question's height changes with its text and the lines' height with what works, and the table's room with both.
        MirrorPanel.SizeChanged += (_, _) => ShowTables();
        NowLines.SizeChanged += (_, _) => ShowTables();
        Drives.Cards = Model.Drives;
        Model.Drives.PropertyChanged += (_, _) => ShowDrives();
        SizeChanged += (_, _) =>
        {
            FitHeight();
            ShowDrives();
            ShowFacts();
        };
        Model.PropertyChanged += (_, change) =>
        {
            switch (change.PropertyName)
            {
                case nameof(OperationLanes.IsAttached) when !Model.IsAttached:
                    _rowMenu.Hide();
                    _tabWhenLeft = Tabs.SelectedItem;
                    break;
                case nameof(OperationLanes.IsAttached):
                    // The page came into view and the model opened another tab than the one the person left. The
                    // window asks for the focus only when it changes the page, not when it comes back from the
                    // notification area, so the page gives the focus to what the new tab shows first.
                    if (!ReferenceEquals(_tabWhenLeft, Tabs.SelectedItem))
                        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, FocusNewTab);
                    break;
                case nameof(OperationLanes.OpenLane):
                    ShowOpenLane();
                    break;
                case nameof(OperationLanes.ShowsTransfers):
                    ShowFacts();
                    break;
                case nameof(OperationLanes.PauseAct) or nameof(OperationLanes.StopDismisses):
                    ShowActs();
                    break;
                case nameof(OperationLanes.Mirror):
                    FollowMirror();
                    break;
                case nameof(OperationLanes.HasMirrorQuestions):
                    TransfersTab.Icon = Model.HasMirrorQuestions ? _questionIcon : null;
                    break;
                case nameof(OperationLanes.ShowsMirror):
                    ShowFacts();
                    if (!Model.ShowsMirror)
                    {
                        ShowTables();
                        // The last question is answered and its buttons go, so the focus goes back to the rows.
                        if (FocusIn(MirrorPanel) is { } state)
                            OpenTable.FocusRows(state);
                    }
                    // A question that comes changes the heights. Whether it takes the table's place is decided from
                    // the new layout, never from the heights of the layout before it.
                    DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, ShowTables);
                    break;
            }
        };
        TransfersTab.Icon = Model.HasMirrorQuestions ? _questionIcon : null;
        ShowOpenLane();

        Loaded += (sender, args) =>
        {
            Strings.Changed += ApplyText;
            ApplyText();
        };
        Unloaded += (sender, args) => Strings.Changed -= ApplyText;
        ApplyText();
    }

    public OperationLanes Model { get; }

    /// <summary>The Not done tab: the files that were not done, and the answers' model.</summary>
    public NotDonePane NotDone { get; }

    /// <summary>The root of the XAML's text bindings.</summary>
    internal Catalogue Catalogue => Catalogue.Shared;

    public static Visibility ShownOnLanes(bool isShown, bool showsNotDone) =>
        isShown && !showsNotDone ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>Opens Not done, with the focus on its first row. The files stay grouped as the person last chose.</summary>
    /// <param name="firstQuestion">Groups the files by reason, selects the first file that waits for an answer, and
    /// the focus goes to it.</param>
    internal void ShowNotDone(bool firstQuestion = false)
    {
        if (firstQuestion)
            GroupNotDone(byFolder: false);
        Model.OpenNotDone();
        ShowOpenLane();
        if (firstQuestion)
            NotDone.Model.ChooseFirstQuestion();
        FocusContent();
    }

    /// <summary>Opens the tab of one queue, with the focus on what it shows first.</summary>
    internal void ShowLane(OperationLane lane)
    {
        Model.OpenTab(lane);
        FocusContent();
    }

    /// <summary>Opens Not done, grouped by reason, on the files that one operation did not do.</summary>
    private void ShowFilesOf(OperationActivity operation)
    {
        GroupNotDone(byFolder: false);
        Model.OpenNotDone();
        ShowOpenLane();
        NotDone.Model.ChooseFilesOf(operation);
        FocusContent();
    }

    public static string StopGlyph => CommandIcons.Stop;

    public static string UnlockGlyph => CommandIcons.Unlock;

    public static string KindGlyph(FileOperationKind kind) => CommandIcons.For(kind);

    // Unlock and Retry are off once their run starts, and a button that is off can't keep the focus.
    private void OnTurnsOff(object sender, RoutedEventArgs args)
    {
        if (((Control)sender).FocusState is not FocusState.Unfocused and var state)
            OpenTable.FocusRows(state);
    }

    private Table OpenTable => Model.OpenLane == OperationLane.Deletes ? DeletesTable : TransfersTable;

    // The model opens a lane when the page comes into view, and the person opens one with its tab. Either way the tab
    // shows it, and the commands and the facts follow the selection of that lane's table.
    private void ShowOpenLane()
    {
        // The Not done tab shows before it is selected, and goes when the person left it with no file listed.
        ShowNotDoneTab();
        Tabs.SelectedItem = Model.ShowsNotDone ? NotDoneTab : Model.OpenLane == OperationLane.Deletes ? DeletesTab : TransfersTab;
        ShowTables();
        Model.Select(Model.OpenLane, OpenTable.Selection.Items);
    }

    // The person opens a tab. The Not done tab takes the place of the lanes.
    private void OpenSelectedTab()
    {
        var tab = Tabs.SelectedItem;
        if (ReferenceEquals(tab, NotDoneTab))
            Model.OpenNotDone();
        else
            Model.OpenTab(ReferenceEquals(tab, DeletesTab) ? OperationLane.Deletes : OperationLane.Transfers);
    }

    // The Not done tab says how many files were not done, with the warning icon. It stands in the row only while files
    // are listed, and while it is open: an answer to the last file does not take the tab from under the person.
    private void ShowNotDoneTab()
    {
        var name = Strings.Get("problems", "not_done");
        var count = NotDone.Model.CountText;
        NotDoneTab.Text = count.Length == 0 ? name : OperationText.Join(name, count);
        NotDoneTab.Icon = count.Length == 0 ? null : _notDoneIcon;
        NotDoneTab.Visibility = count.Length != 0 || Model.ShowsNotDone ? Visibility.Visible : Visibility.Collapsed;
    }

    // Groups the files of the Not done tab by reason or by folder. The pane keeps the choice while the app runs.
    private void GroupNotDone(bool byFolder)
    {
        if (NotDone.ShowsFolders != byFolder)
            NotDone.ShowsFolders = byFolder;
        GroupBy.SelectedIndex = byFolder ? 1 : 0;
    }

    // Ctrl+F goes to Find on a Not done tab, Enter or Down in Find goes to the list, and Esc empties Find first.
    private void OnPageKey(object sender, KeyRoutedEventArgs args)
    {
        if (!Model.ShowsNotDone)
            return;
        if (IsDown(VirtualKey.Shift) || IsDown(VirtualKey.Menu))
            return;
        var control = IsDown(VirtualKey.Control);
        var isFinding = FindBox.FocusState != FocusState.Unfocused;
        switch (args.Key)
        {
            case VirtualKey.F when control:
                FindBox.Focus(FocusState.Keyboard);
                FindBox.SelectAll();
                break;
            case VirtualKey.Escape when !control && FindBox.Text.Length != 0:
                FindBox.Text = string.Empty;
                break;
            case VirtualKey.Enter or VirtualKey.Down when isFinding && !control:
                NotDone.FocusList(FocusState.Keyboard);
                break;
            default:
                return;
        }
        args.Handled = true;
    }

    // The Transfers table shows with its tab. In a low window an open Mirror question takes its place until it is
    // answered, because less than a heading and one row would stay above the question. The row keeps its height
    // while the table is hidden, so the table comes back when the window grows. The question gets at most what the
    // tabs, the lines and the facts leave of the page; with less it scrolls, so its text and its answers are never cut off.
    private void ShowTables()
    {
        var isLaidOut = Lanes.ActualHeight > 0;
        MirrorPanel.MaxHeight = isLaidOut
            ? Math.Max(0, Lanes.ActualHeight - TabsRow.ActualHeight - LinesRow.ActualHeight - 3 * Lanes.RowSpacing -
                (FactsArea.Visibility == Visibility.Visible ? FactsArea.ActualHeight + Lanes.RowSpacing : 0))
            : double.PositiveInfinity;
        var questionTakesPlace = Model.ShowsMirror && isLaidOut && TablesRow.ActualHeight < LeastTableHeight;
        // Windows gives the focus of a hidden table to the next control, which is Delete them. So the focus goes to
        // Keep them first, and the table stays until it has: a key that was meant for a row then deletes nothing.
        if (questionTakesPlace && TransfersTable.Visibility == Visibility.Visible && FocusIn(TransfersTable) is { } state)
        {
            _mirrorShownAt = Environment.TickCount64;
            if (!KeepButton.Focus(state))
                return;
        }
        TransfersTable.Visibility = Model.ShowsTransfers && !questionTakesPlace ? Visibility.Visible : Visibility.Collapsed;
    }

    private void FitHeight()
    {
        var isRoomy = ActualHeight >= RoomyHeight;
        if (isRoomy == _isRoomy)
            return;
        _isRoomy = isRoomy;
        Body.Padding = new Thickness(isRoomy ? 24 : 16);
        Body.RowSpacing = isRoomy ? 24 : 8;
        ShowSettled();
    }

    // A narrow or a low page has no room for the facts; the tooltip of a row says where its operation works.
    private void ShowFacts() => FactsArea.Visibility = Model.ShowsTransfers && _linesAreWide &&
        ActualHeight >= (Model.ShowsMirror ? TallHeight : RoomyHeight) ? Visibility.Visible : Visibility.Collapsed;

    // A low page gives the room of the drive cards to the rows.
    private void ShowDrives()
    {
        Drives.IsLow = ActualHeight < WholeCardsHeight;
        Drives.Visibility = ActualHeight >= RoomyHeight && !Model.Drives.Cards.IsEmpty ? Visibility.Visible : Visibility.Collapsed;
    }

    // What the answers settled stands before Find where the line of the tabs has room: not in a narrow or a low page.
    private void ShowSettled() =>
        SettledText.Visibility = _notDoneIsWide && _isRoomy ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>
    /// Focuses what the person acts on first: Keep them of a Mirror question, so Enter keeps the files; otherwise the
    /// row of the open tab's first interrupted operation; otherwise the transfer whose files wait for an answer;
    /// otherwise the open tab's rows. The row gets the focus and is not selected, so the buttons of the title line
    /// still take every operation of the tab, and Enter opens the row. Returns false while that control is not laid
    /// out yet, so the caller can try again after layout.
    /// </summary>
    /// <param name="keepsSelection">The focus comes back to a page that is open already, so the rows that the person
    /// selected stay selected.</param>
    internal bool FocusContent(bool keepsSelection = false)
    {
        // The model chooses the tab when the page comes into view, and the window asks for the focus just before
        // that. The window asks again after it.
        if (!Model.IsAttached)
            return false;
        // A Not done tab opens on its first row. Without a row the tabs take the focus, so the keys still act here.
        if (Model.ShowsNotDone)
            return NotDone.FocusContent() || Tabs.Focus(FocusState.Programmatic);
        // The model opens Transfers for a Mirror question when the page comes into view. A tab that the person asked
        // for stays, so only the open question takes the focus.
        if (Model.ShowsMirror)
            return KeepButton.Focus(FocusState.Keyboard);
        // The tab that the model opened stays: file questions are of transfers, so only the Transfers tab looks for them.
        if (keepsSelection)
            return OpenTable.FocusRows(FocusState.Keyboard);
        LaneRow? first = Model.FirstInterrupted(Model.OpenLane);
        if (first is null && Model.OpenLane == OperationLane.Transfers)
            first = Model.FirstAsking;
        if (first is not null)
            OpenTable.Selection = new Selection(OpenTable.Selection.Items, first);
        return OpenTable.FocusRows(FocusState.Keyboard);
    }

    // Focuses the page's content, unless a dialog or a menu is open over the page.
    private void FocusNewTab()
    {
        if (Model.IsAttached && XamlRoot is { } root &&
            VisualTreeHelper.GetOpenPopupsForXamlRoot(root).All(static popup => popup.Child is ToolTip))
            FocusContent();
    }

    // The first button and Stop say what they do for the rows that they take: a paused operation resumes, and an
    // interrupted one continues or is dismissed. The row menu says the same words. The model words the tooltips.
    private void ShowActs()
    {
        var (word, glyph) = Model.PauseAct switch
        {
            PauseAct.Resume => (Strings.Get("operations", "resume"), Segoe.Play),
            PauseAct.Continue => (Strings.Get("operations", "continue"), Segoe.Play),
            _ => (Strings.Get("operations", "pause"), Segoe.Pause)
        };
        PauseButton.Text = word;
        PauseButton.Glyph = glyph;
        SetMenuText(_resumeItem, Model.PauseAct == PauseAct.Continue ? word : Strings.Get("operations", "resume"),
            Strings.ShortcutText(VirtualKey.S, VirtualKeyModifiers.Control));

        var dismisses = Model.StopDismisses;
        var stop = dismisses ? Strings.Get("operations", "dismiss") : Strings.Get("operations", "stop");
        StopButton.Text = stop;
        StopButton.Glyph = dismisses ? Segoe.X : StopGlyph;
        SetMenuText(_stopItem, stop, string.Empty);
        ((FontIcon)_stopItem.Icon).Glyph = StopButton.Glyph;
    }

    // Another question took the place of the one that showed, because that one was answered or its operation ended.
    // The focus goes to Keep them, so a held Enter keeps the files of a question that the person has not read, and
    // AnswerMirror drops the presses that were meant for the question before.
    private void FollowMirror()
    {
        if (Model.Mirror is null)
            return;
        _mirrorShownAt = Environment.TickCount64;
        if (FocusIn(MirrorPanel) is { } state)
            KeepButton.Focus(state);
    }

    // The focus state of the focused control while it stands in a part of the page; otherwise null.
    private FocusState? FocusIn(DependencyObject part)
    {
        if (XamlRoot is null)
            return null;
        var focused = FocusManager.GetFocusedElement(XamlRoot) as DependencyObject;
        for (var element = focused; element is not null; element = VisualTreeHelper.GetParent(element))
        {
            if (ReferenceEquals(element, part))
                return focused is Control { FocusState: not FocusState.Unfocused and var state } ? state : FocusState.Programmatic;
        }
        return null;
    }

    public static string MirrorText(MirrorPrompt? prompt)
    {
        if (prompt is null)
            return string.Empty;
        var question = prompt.Question;
        var tally = question.Tally;
        var counts = tally.Files != 0 && tally.Folders != 0
            ? Strings.Format("operations", "files_and_folders", Strings.FormatCount("operations", "files", tally.Files),
                Strings.FormatCount("operations", "folders", tally.Folders))
            : tally.Folders != 0 ? Strings.FormatCount("operations", "folders", tally.Folders)
            : Strings.FormatCount("operations", "files", tally.Files);
        var size = ByteSize.Format(tally.Bytes);
        return Dialogs.ProtectedKinds(tally.ProtectedAttributes) is { } kinds
            ? Strings.Format("operations", "mirror_text_protected", counts, size, question.Destination, question.Source, kinds)
            : Strings.Format("operations", "mirror_text", counts, size, question.Destination, question.Source);
    }

    /// <param name="hasFailures">Items failed while the operation runs, so its row warns.</param>
    public static string StatusGlyph(OperationState state, bool hasFailures) => state switch
    {
        OperationState.Preparing => Segoe.Hourglass,
        OperationState.Queued => Segoe.ListOrdered,
        OperationState.Running when hasFailures => Segoe.TriangleAlert,
        OperationState.Running => Segoe.Activity,
        OperationState.Paused => Segoe.Pause,
        OperationState.Question => Segoe.CircleQuestionMark,
        OperationState.Waiting => Segoe.Clock,
        OperationState.Stopping or OperationState.Stopped => CommandIcons.Stop,
        OperationState.Interrupted => Segoe.History,
        OperationState.Finished => Segoe.CircleCheck,
        OperationState.Issues => Segoe.TriangleAlert,
        _ => Segoe.CircleX
    };

    public static Tone StatusTone(OperationState state, bool hasFailures) => state switch
    {
        OperationState.Running when hasFailures => Tone.Caution,
        OperationState.Running => Tone.Info,
        OperationState.Question or OperationState.Interrupted or OperationState.Issues => Tone.Caution,
        OperationState.Finished => Tone.Success,
        OperationState.Failed => Tone.Critical,
        _ => Tone.Neutral
    };

    /// <summary>
    /// Sets the text that code builds: the row menu, the column names and the tables' own words, and announces the
    /// rows' and the facts' text again. Selection, focus and scroll stay.
    /// </summary>
    private void ApplyText()
    {
        SetMenuText(_pauseItem, Strings.Get("operations", "pause"), Strings.ShortcutText(VirtualKey.P, VirtualKeyModifiers.Control));
        SetMenuText(_showFilesItem, Strings.Get("operations", "show_files"), string.Empty);
        SetMenuText(_editItem, Strings.Get("commands", "edit"), string.Empty);
        SetMenuText(_retryItem, Strings.Get("buttons", "retry"), string.Empty);
        ShowActs();
        HoldFactsLabelWidth();
        SetMenuText(_moveUpItem, Strings.Get("operations", "move_up"), Strings.ShortcutText(VirtualKey.Up, VirtualKeyModifiers.Menu));
        SetMenuText(_moveDownItem, Strings.Get("operations", "move_down"), Strings.ShortcutText(VirtualKey.Down, VirtualKeyModifiers.Menu));
        SetMenuText(_runNowItem, Strings.Get("operations", "run_now"), Strings.ShortcutText(VirtualKey.Enter, VirtualKeyModifiers.Control));
        _atOnceItem.Text = Strings.Get("drive_cards", "files_at_once");
        SetMenuText(_clearItem, Strings.Get("operations", "clear"), Strings.ShortcutText(VirtualKey.Delete, VirtualKeyModifiers.Control));

        foreach (var table in new[] { TransfersTable, DeletesTable })
            table.Strings = Strings.Table;
        foreach (var column in new[] { TransfersPositionColumn, DeletesPositionColumn })
            column.DisplayName = "#";
        foreach (var column in new[] { TransfersOperationColumn, DeletesOperationColumn })
            column.DisplayName = Strings.Get("operations", "operation");
        foreach (var column in new[] { TransfersFromColumn, DeletesFromColumn })
            column.DisplayName = Strings.Get("operations", "from");
        TransfersToColumn.DisplayName = Strings.Get("operations", "to");
        DeletesItemsColumn.DisplayName = Strings.Get("operations", "items");
        foreach (var column in new[] { TransfersStatusColumn, DeletesStatusColumn })
            column.DisplayName = Strings.Get("operations", "status");
        foreach (var column in new[] { TransfersLeftColumn, DeletesLeftColumn })
            column.DisplayName = Strings.Get("operations", "amount_left");
        foreach (var column in new[] { TransfersSpeedColumn, DeletesSpeedColumn })
            column.DisplayName = Strings.Get("operations", "speed");
        foreach (var column in new[] { TransfersTimeLeftColumn, DeletesTimeLeftColumn })
            column.DisplayName = Strings.Get("operations", "time_left");

        Model.RefreshText();
        Drives.ApplyText();
        // The rows' names are worded again, so a table that is sorted by them reads its keys again.
        foreach (var table in new[] { TransfersTable, DeletesTable })
        {
            if (table.Sort is not null)
                table.RefreshView();
        }
        HoldTabWidth(TransfersTab, OperationLane.Transfers);
        HoldTabWidth(DeletesTab, OperationLane.Deletes);
        ShowNotDoneTab();
    }

    // The label before the first fact changes with what the facts are of. It keeps the width of its widest word, so
    // the values beside it stay in their place when it changes.
    private void HoldFactsLabelWidth()
    {
        var probe = new TextBlock { Style = FactsLabel.Style };
        double width = 0;
        foreach (var word in OperationFacts.Labels)
        {
            probe.Text = word;
            probe.Measure(new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
            width = Math.Max(width, probe.DesiredSize.Width);
        }
        FactsLabel.MinWidth = Math.Ceiling(width);
    }

    // A tab is as wide as its widest words, its name with "100%". So the percent has its place while nothing runs, and
    // the other tab does not move when the percent comes, goes or gains a digit. The tab measures itself with those
    // words, because its template owns the font and the padding.
    // The Transfers tab is measured with its question icon too, so the Deletes tab keeps its place when a Mirror asks.
    private void HoldTabWidth(SelectorBarItem tab, OperationLane lane)
    {
        if (!tab.IsLoaded)
            return;
        var shown = tab.Text;
        var icon = tab.Icon;
        tab.MinWidth = 0;
        tab.Text = OperationLanes.WidestLabel(lane);
        if (lane == OperationLane.Transfers)
            tab.Icon = _questionIcon;
        tab.Measure(new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
        tab.MinWidth = Math.Max(0, tab.DesiredSize.Width - tab.Margin.Left - tab.Margin.Right);
        tab.Icon = icon;
        tab.Text = shown;
    }

    /// <summary>
    /// Fits the lanes to the width they have. Below <see cref="PathsWidth"/> the paths go, and on the Deletes tab From
    /// and Items; below <see cref="SpeedWidth"/> Speed and Time left go too. Below
    /// <see cref="LinesWidth"/> the lines under the tabs leave the queue's line alone.
    /// </summary>
    private void FitLanes(double width)
    {
        // Only the columns whose limit the width crossed change, so a column that the person hid or showed with the
        // heading's menu stays so while the width moves on the same side of that limit.
        var paths = width >= PathsWidth;
        if (paths != _showsPaths)
        {
            _showsPaths = paths;
            ShowColumns(TransfersTable, paths, TransfersFromColumn, TransfersToColumn);
            ShowColumns(DeletesTable, paths, DeletesFromColumn, DeletesItemsColumn);
        }
        var speed = width >= SpeedWidth;
        if (speed != _showsSpeed)
        {
            _showsSpeed = speed;
            ShowColumns(TransfersTable, speed, TransfersSpeedColumn, TransfersTimeLeftColumn);
            ShowColumns(DeletesTable, speed, DeletesSpeedColumn, DeletesTimeLeftColumn);
        }

        var notDoneIsWide = width >= NotDoneNamesWidth;
        if (notDoneIsWide != _notDoneIsWide)
        {
            _notDoneIsWide = notDoneIsWide;
            ShowSettled();
            FindArea.Width = notDoneIsWide ? 320 : 140;
        }

        var wide = width >= LinesWidth;
        if (wide == _linesAreWide)
            return;
        _linesAreWide = wide;
        ShowFacts();
        var whole = wide ? Visibility.Visible : Visibility.Collapsed;
        WorkLines.Visibility = whole;
        QueueAmount.Visibility = whole;
        QueueEnd.Visibility = whole;
        QueueBrief.Visibility = wide ? Visibility.Collapsed : Visibility.Visible;
        QueueNameColumn.MinWidth = wide ? 320 : 0;
        QueueNameColumn.MaxWidth = wide ? 350 : double.PositiveInfinity;
        QueueBarColumn.MinWidth = wide ? 80 : 96;
        QueueBarColumn.MaxWidth = wide ? 480 : 96;
        QueueAmountColumn.Width = new GridLength(wide ? 150 : 0);
        QueueEndColumn.Width = wide ? new GridLength(200) : GridLength.Auto;
        // The Mirror question's answers stand beside its text, and under it where the text would get too little width.
        // The move takes the buttons out of the page for a moment, and the focus with them; it goes back to Keep
        // them once they are laid out, so Enter still keeps the files.
        var focus = FocusIn(MirrorButtons);
        MirrorRow.Content = null;
        MirrorRow.Detail = null;
        MirrorButtons.HorizontalAlignment = wide ? HorizontalAlignment.Stretch : HorizontalAlignment.Right;
        if (wide)
            MirrorRow.Content = MirrorButtons;
        else
            MirrorRow.Detail = MirrorButtons;
        if (focus is { } state)
            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => KeepButton.Focus(state));
    }

    // Shows or hides columns and leaves every other choice of the person in the table's layout as it is. A table
    // cannot stay sorted by a column that goes, so that sort goes with it.
    private static void ShowColumns(Table table, bool show, params Column[] columns)
    {
        var layout = table.Layout;
        var shown = new Dictionary<string, bool>(layout.VisibilityOverrides);
        foreach (var column in columns)
            shown[column.Id!] = show;
        var sortGoes = !show && columns.Any(column => column.Id == layout.SortColumnId);
        table.Layout = layout with { VisibilityOverrides = shown, SortColumnId = sortGoes ? null : layout.SortColumnId };
    }

    private static void SetMenuText(MenuFlyoutItem item, string text, string shortcut)
    {
        item.Text = text;
        item.KeyboardAcceleratorTextOverride = shortcut;
    }

    private MenuFlyoutItem AddMenuItem(string glyph, OperationCommand command)
    {
        var item = new MenuFlyoutItem { Icon = new FontIcon { Glyph = glyph }, Command = command };
        _rowMenu.Items.Add(item);
        return item;
    }

    // The lanes' keys. The table ignores Alt, so Alt+Up and Alt+Down reach the page; a handled key never reaches the
    // window's own shortcuts, such as Delete for deleting files.
    private void OnLaneKey(object sender, KeyRoutedEventArgs args)
    {
        if (IsDown(VirtualKey.Shift))
            return;
        var control = IsDown(VirtualKey.Control);
        var alt = IsDown(VirtualKey.Menu);
        // Delete never stops an operation that runs: it stops what has not started and clears what ended.
        var command = (args.Key, control, alt) switch
        {
            (VirtualKey.P, true, false) => Model.Pause,
            (VirtualKey.S, true, false) => Model.Resume,
            (VirtualKey.Enter, true, false) => Model.RunNow,
            (VirtualKey.Delete, false, false) => Model.Remove,
            (VirtualKey.Delete, true, false) => Model.Clear,
            (VirtualKey.Up, false, true) => Model.MoveUp,
            (VirtualKey.Down, false, true) => Model.MoveDown,
            _ => null
        };
        if (command is null)
            return;

        args.Handled = true;
        command.Execute(null);
    }

    private void OnMirrorDelete(object sender, RoutedEventArgs args) => AnswerMirror(MirrorDecision.DeleteThem);

    private void OnMirrorCancel(object sender, RoutedEventArgs args) => AnswerMirror(MirrorDecision.CancelMirror);

    private void OnMirrorKeep(object sender, RoutedEventArgs args) => AnswerMirror(MirrorDecision.KeepThem);

    // A question shows in the place of the one before it, with its buttons under the pointer, and Delete them deletes
    // for good. So a press within the system's double-click time after a question took its place is not an answer
    // to it: the second press of a double click, or a press that was on its way to the question before.
    private void AnswerMirror(MirrorDecision decision)
    {
        if (_mirrorShownAt is { } shown && Environment.TickCount64 - shown < _system.DoubleClickTime)
            return;
        Model.Answer(decision);
    }

    private static bool IsDown(VirtualKey key) =>
        (InputKeyboardSource.GetKeyStateForCurrentThread(key) & CoreVirtualKeyStates.Down) != 0;
}
