using System.Windows.Input;
using Kit.Controls;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Syno.Files;
using Syno.SyCo.ViewModels;
using Syno.TableView;
using Windows.System;
using Windows.UI.Core;

namespace Syno.SyCo.Views;

/// <summary>
/// The File operations page: the queue of every operation, Mirror's questions and the reports. The page renders
/// <see cref="OperationLanes"/> and owns only focus, the row menu and where the details stand.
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
    // The details stand beside the lanes only while a lane then still holds all its columns; they take 400 and the gap 24.
    private const double SideBySideWidth = PathsWidth + 424;
    private readonly MenuFlyout _rowMenu = new();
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
    private readonly MenuFlyoutItem _clearItem;

    internal OperationsPage(Operations operations, MainViewModel shell, Func<InterruptedOperation, Task<bool>> confirmDelete,
        ICommand showProblems)
    {
        Model = new OperationLanes(operations, shell, confirmDelete);
        InitializeComponent();
        ProblemsButton.Command = showProblems;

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
            table.Schema<OperationRow>().Key(static row => row.Activity.Id)
                .SortKey(position, static row => row.Place, emptyLast: true)
                .SortKey(operation, static row => row.Title, StringComparer.CurrentCultureIgnoreCase)
                .SortKey(from, static row => row.From, StringComparer.CurrentCultureIgnoreCase)
                .SortKey(status, static row => row.StatusOrder)
                .SortKey(left, static row => row.AmountLeft, emptyLast: true)
                .SortKey(speed, static row => row.SpeedNow, emptyLast: true)
                .SortKey(timeLeft, static row => row.SecondsLeft, emptyLast: true);
            table.SelectionChanged += (_, selection) => Model.Select(lane, selection.Items);
            table.ItemContextRequested += (_, request) =>
            {
                Model.Select(lane, request.SelectedItems);
                if (request.Position is { } point)
                    _rowMenu.ShowAt(request.Target, point);
                else
                    _rowMenu.ShowAt(request.Target);
            };
            table.PreviewKeyDown += OnLaneKey;
        }
        TransfersTable.Schema<OperationRow>()
            .SortKey(TransfersToColumn, static row => row.To, StringComparer.CurrentCultureIgnoreCase);
        DeletesTable.Schema<OperationRow>().SortKey(DeletesItemsColumn, static row => row.ItemsDone, emptyLast: true);
        ReportTable.Schema<ReportLine>();
        Tabs.SelectionChanged += (_, _) =>
            Model.Open(ReferenceEquals(Tabs.SelectedItem, DeletesTab) ? OperationLane.Deletes : OperationLane.Transfers);
        Model.Clearing += rows =>
        {
            TransfersTable.Release(rows);
            DeletesTable.Release(rows);
        };
        Model.SortKeysChanged += (lane, rows) =>
        {
            var table = lane == OperationLane.Deletes ? DeletesTable : TransfersTable;
            if (table.Sort is not null)
                table.RefreshView(rows);
        };
        TransfersTab.Loaded += (_, _) => HoldTabWidth(TransfersTab, OperationLane.Transfers);
        DeletesTab.Loaded += (_, _) => HoldTabWidth(DeletesTab, OperationLane.Deletes);
        Lanes.SizeChanged += (_, size) => FitLanes(size.NewSize.Width);
        Model.PropertyChanged += (_, change) =>
        {
            if (change.PropertyName == nameof(OperationLanes.IsAttached) && !Model.IsAttached)
                _rowMenu.Hide();
            else if (change.PropertyName == nameof(OperationLanes.OpenLane))
                ShowOpenLane();
        };
        ShowOpenLane();
        Main.SizeChanged += (_, size) => PlaceDetails(size.NewSize.Width >= SideBySideWidth);
        _pauseItem = AddMenuItem(Segoe.Pause, Model.Pause);
        _resumeItem = AddMenuItem(Segoe.Play, Model.Resume);
        _stopItem = AddMenuItem(StopGlyph, Model.Stop);
        _rowMenu.Items.Add(new MenuFlyoutSeparator());
        _moveUpItem = AddMenuItem(Segoe.ArrowUp, Model.MoveUp);
        _moveDownItem = AddMenuItem(Segoe.ArrowDown, Model.MoveDown);
        _runNowItem = AddMenuItem(Segoe.ArrowUpToLine, Model.RunNow);
        _rowMenu.Items.Add(new MenuFlyoutSeparator());
        _clearItem = AddMenuItem(Segoe.Eraser, Model.Clear);

        Loaded += (sender, args) =>
        {
            Strings.Changed += ApplyText;
            ApplyText();
        };
        Unloaded += (sender, args) => Strings.Changed -= ApplyText;
        ApplyText();
    }

    public OperationLanes Model { get; }

    /// <summary>The root of the XAML's text bindings.</summary>
    internal Catalogue Catalogue => Catalogue.Shared;

    public static string StopGlyph => CommandIcons.Stop;

    public static string KindGlyph(FileOperationKind kind) => CommandIcons.For(kind);

    // The button goes once the finishing run starts, and the report beside it stays.
    private void OnUnlock(object sender, RoutedEventArgs args)
    {
        if (UnlockButton.FocusState is not FocusState.Unfocused and var state)
            ReportTable.FocusRows(state);
    }

    private Table OpenTable => Model.OpenLane == OperationLane.Deletes ? DeletesTable : TransfersTable;

    // The model opens a lane when the page comes into view, and the person opens one with its tab. Either way the tab
    // shows it, and the commands and the details follow the selection of that lane's table.
    private void ShowOpenLane()
    {
        Tabs.SelectedItem = Model.OpenLane == OperationLane.Deletes ? DeletesTab : TransfersTab;
        Model.Select(Model.OpenLane, OpenTable.Selection.Items);
    }

    /// <summary>
    /// Focuses what the person acts on first: a Mirror question on its Keep them, an interrupted operation on its
    /// Continue, the transfer whose files wait for an answer, or else the open lane. Returns false while the first
    /// question's row is not laid out yet, so the caller can try again after layout.
    /// </summary>
    internal bool FocusContent()
    {
        if (Model.HasMirrorQuestions)
            return MirrorList.ContainerFromIndex(0) is DependencyObject mirror &&
                FocusManager.FindLastFocusableElement(mirror) is Control keep && keep.Focus(FocusState.Keyboard);
        if (Model.HasInterrupted)
            return InterruptedList.ContainerFromIndex(0) is DependencyObject interrupted &&
                FocusManager.FindFirstFocusableElement(interrupted) is Control resume && resume.Focus(FocusState.Keyboard);
        if (Model.FirstAsking is { } asking)
        {
            Model.Open(OperationLane.Transfers);
            TransfersTable.Selection = new Selection([asking], asking);
        }
        return OpenTable.FocusRows(FocusState.Keyboard);
    }

    public static string MirrorText(MirrorQuestion question)
    {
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
        OperationState.Finished => Segoe.CircleCheck,
        OperationState.Issues => Segoe.TriangleAlert,
        _ => Segoe.CircleX
    };

    public static Tone StatusTone(OperationState state, bool hasFailures) => state switch
    {
        OperationState.Running when hasFailures => Tone.Caution,
        OperationState.Running => Tone.Info,
        OperationState.Question or OperationState.Issues => Tone.Caution,
        OperationState.Finished => Tone.Success,
        OperationState.Failed => Tone.Critical,
        _ => Tone.Neutral
    };

    /// <summary>
    /// Sets the text that code builds: the row menu, the column names and the tables' own words, and announces the
    /// rows' and details' text again. Selection, focus and scroll stay.
    /// </summary>
    private void ApplyText()
    {
        SetMenuText(_pauseItem, Strings.Get("operations", "pause"), Strings.ShortcutText(VirtualKey.P, VirtualKeyModifiers.Control));
        SetMenuText(_resumeItem, Strings.Get("operations", "resume"), Strings.ShortcutText(VirtualKey.S, VirtualKeyModifiers.Control));
        SetMenuText(_stopItem, Strings.Get("operations", "stop"), Strings.ShortcutText(VirtualKey.Delete));
        SetMenuText(_moveUpItem, Strings.Get("operations", "move_up"), Strings.ShortcutText(VirtualKey.Up, VirtualKeyModifiers.Menu));
        SetMenuText(_moveDownItem, Strings.Get("operations", "move_down"), Strings.ShortcutText(VirtualKey.Down, VirtualKeyModifiers.Menu));
        SetMenuText(_runNowItem, Strings.Get("operations", "run_now"), string.Empty);
        SetMenuText(_clearItem, Strings.Get("operations", "clear"), Strings.ShortcutText(VirtualKey.Delete, VirtualKeyModifiers.Control));

        foreach (var table in new[] { TransfersTable, DeletesTable, ReportTable })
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
        ReportItemColumn.DisplayName = Strings.Get("operations", "item");
        ReportReasonColumn.DisplayName = Strings.Get("operations", "reason");

        Model.RefreshText();
        // The rows' names are worded again, so a table that is sorted by them reads its keys again.
        foreach (var table in new[] { TransfersTable, DeletesTable })
        {
            if (table.Sort is not null)
                table.RefreshView();
        }
        HoldTabWidth(TransfersTab, OperationLane.Transfers);
        HoldTabWidth(DeletesTab, OperationLane.Deletes);
    }

    // A tab is as wide as its widest words, its name with "100%". So the percent has its place while nothing runs, and
    // the other tab does not move when the percent comes, goes or gains a digit. The tab measures itself with those
    // words, because its template owns the font and the padding.
    private static void HoldTabWidth(SelectorBarItem tab, OperationLane lane)
    {
        if (!tab.IsLoaded)
            return;
        var shown = tab.Text;
        tab.MinWidth = 0;
        tab.Text = OperationLanes.WidestLabel(lane);
        tab.Measure(new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
        tab.MinWidth = Math.Max(0, tab.DesiredSize.Width - tab.Margin.Left - tab.Margin.Right);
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

        var wide = width >= LinesWidth;
        if (wide == _linesAreWide)
            return;
        _linesAreWide = wide;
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
        var command = (args.Key, control, alt) switch
        {
            (VirtualKey.P, true, false) => Model.Pause,
            (VirtualKey.S, true, false) => Model.Resume,
            (VirtualKey.Delete, false, false) => Model.Stop,
            (VirtualKey.Delete, true, false) => Model.Clear,
            (VirtualKey.Up, false, true) => Model.MoveUp,
            (VirtualKey.Down, false, true) => Model.MoveDown,
            _ => null
        };
        if (command is null)
            return;

        args.Handled = true;
        command.Execute(null);
        // Clear removed the focused row, so the focus moves to the row the table now holds current.
        if (ReferenceEquals(command, Model.Clear))
            ((Table)sender).FocusRows(FocusState.Keyboard);
    }

    private void PlaceDetails(bool beside)
    {
        if (beside == (Grid.GetColumn(DetailPane) == 1))
            return;
        DetailColumn.Width = beside ? new GridLength(400) : new GridLength(0);
        DetailRow.Height = beside ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
        Main.ColumnSpacing = beside ? 24 : 0;
        Main.RowSpacing = beside ? 0 : 24;
        Grid.SetColumn(DetailPane, beside ? 1 : 0);
        Grid.SetRow(DetailPane, beside ? 0 : 1);
    }

    private void OnContinue(object sender, RoutedEventArgs args)
    {
        if (((FrameworkElement)sender).DataContext is InterruptedRow row)
            Model.Continue(row);
    }

    private void OnDismiss(object sender, RoutedEventArgs args)
    {
        if (((FrameworkElement)sender).DataContext is InterruptedRow row)
            Model.Dismiss(row);
    }

    private void OnMirrorDelete(object sender, RoutedEventArgs args) => AnswerMirror(sender, MirrorDecision.DeleteThem);

    private void OnMirrorCancel(object sender, RoutedEventArgs args) => AnswerMirror(sender, MirrorDecision.CancelMirror);

    private void OnMirrorKeep(object sender, RoutedEventArgs args) => AnswerMirror(sender, MirrorDecision.KeepThem);

    private void AnswerMirror(object sender, MirrorDecision decision)
    {
        if (((FrameworkElement)sender).DataContext is MirrorPrompt prompt)
            Model.Answer(prompt, decision);
    }

    private static bool IsDown(VirtualKey key) =>
        (InputKeyboardSource.GetKeyStateForCurrentThread(key) & CoreVirtualKeyStates.Down) != 0;
}
