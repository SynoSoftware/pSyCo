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
    // A lane needs about 440 to show a status, an operation and its percentage; the details take 400 and the gap 24.
    private const double SideBySideWidth = 864;
    private readonly MenuFlyout _rowMenu = new();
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

        foreach (var (table, lane) in new[] { (TransfersTable, OperationLane.Transfers), (DeletesTable, OperationLane.Deletes) })
        {
            table.Schema<OperationRow>().Key(static row => row.Activity.Id);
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
        ReportTable.Schema<ReportLine>();
        Tabs.SelectionChanged += (_, _) =>
            Model.Open(ReferenceEquals(Tabs.SelectedItem, DeletesTab) ? OperationLane.Deletes : OperationLane.Transfers);
        Model.Clearing += rows =>
        {
            TransfersTable.Release(rows);
            DeletesTable.Release(rows);
        };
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

    public static string StatusGlyph(OperationState state) => state switch
    {
        OperationState.Preparing => Segoe.Hourglass,
        OperationState.Queued => Segoe.ListOrdered,
        OperationState.Running => Segoe.Activity,
        OperationState.Paused => Segoe.Pause,
        OperationState.Question => Segoe.CircleQuestionMark,
        OperationState.Waiting => Segoe.Clock,
        OperationState.Stopping or OperationState.Stopped => CommandIcons.Stop,
        OperationState.Finished => Segoe.CircleCheck,
        OperationState.Issues => Segoe.TriangleAlert,
        _ => Segoe.CircleX
    };

    public static Tone StatusTone(OperationState state) => state switch
    {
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
        foreach (var column in new[] { TransfersStatusColumn, DeletesStatusColumn })
            column.DisplayName = Strings.Get("operations", "status");
        foreach (var column in new[] { TransfersOperationColumn, DeletesOperationColumn })
            column.DisplayName = Strings.Get("operations", "operation");
        foreach (var column in new[] { TransfersProgressColumn, DeletesProgressColumn })
            column.DisplayName = Strings.Get("operations", "progress");
        ReportItemColumn.DisplayName = Strings.Get("operations", "item");
        ReportReasonColumn.DisplayName = Strings.Get("operations", "reason");

        Model.RefreshText();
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
