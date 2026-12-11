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
/// The File operations page: the queue of every operation, its questions and its reports. The page renders
/// <see cref="OperationLanes"/> and owns only focus, the row menu and where the details stand.
/// </summary>
public sealed partial class OperationsPage : UserControl
{
    // Both lanes need about 440 to show a status, an operation and its percentage; the details take 400 and the gap 24.
    private const double SideBySideWidth = 864;
    private readonly MenuFlyout _rowMenu = new();

    internal OperationsPage(Operations operations, Func<InterruptedOperation, Task<bool>> confirmDelete)
    {
        Model = new OperationLanes(operations, confirmDelete);
        InitializeComponent();

        foreach (var (table, lane) in new[] { (TransfersTable, OperationLane.Transfers), (DeletesTable, OperationLane.Deletes) })
        {
            table.Schema<OperationRow>().Key(static row => row.Activity.Id);
            table.SelectionChanged += (_, selection) => Model.Select(lane, selection.Items);
            // The commands act on the lane the person works in, so moving focus between the lanes moves them too.
            table.GotFocus += (_, _) => Model.Select(lane, table.Selection.Items);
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
        ConflictsTable.Schema<ConflictRow>().Key(static row => row.Question.QuestionId);
        ConflictsTable.SelectionChanged += (_, selection) => Model.SelectConflicts(selection.Items);
        ReportTable.Schema<ReportLine>();
        Model.Clearing += rows =>
        {
            TransfersTable.Release(rows);
            DeletesTable.Release(rows);
        };
        Main.SizeChanged += (_, size) => PlaceDetails(size.NewSize.Width >= SideBySideWidth);
        AddMenuItem("Pause", Segoe.Pause, "Ctrl+P", Model.Pause);
        AddMenuItem("Resume", Segoe.Play, "Ctrl+S", Model.Resume);
        AddMenuItem("Stop", StopGlyph, "Delete", Model.Stop);
        _rowMenu.Items.Add(new MenuFlyoutSeparator());
        AddMenuItem("Move up", Segoe.ArrowUp, "Alt+Up", Model.MoveUp);
        AddMenuItem("Move down", Segoe.ArrowDown, "Alt+Down", Model.MoveDown);
        AddMenuItem("Run now", Segoe.ArrowUpToLine, string.Empty, Model.RunNow);
        _rowMenu.Items.Add(new MenuFlyoutSeparator());
        AddMenuItem("Clear", Segoe.Eraser, "Ctrl+Delete", Model.Clear);
    }

    public OperationLanes Model { get; }

    public static string StopGlyph => CommandIcons.Stop;

    /// <summary>Observes the operations while the page shows; when it shows again it reads their current state.</summary>
    internal void SetShown(bool shown)
    {
        if (shown)
            Model.Attach();
        else
        {
            Model.Detach();
            _rowMenu.Hide();
        }
    }

    /// <summary>
    /// Focuses what the person acts on first: a Mirror question on its Keep them, an interrupted operation on its
    /// Continue, the transfer whose files wait for an answer, or else the lanes. Returns false while the first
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
            TransfersTable.Selection = new Selection([asking], asking);
            // The questions' table shows only once the selection reaches the details, which is after this layout.
            if (!ConflictsTable.FocusRows(FocusState.Keyboard))
                DispatcherQueue.TryEnqueue(() => ConflictsTable.FocusRows(FocusState.Keyboard));
            return true;
        }
        var lane = Model.Transfers.Count == 0 && Model.Deletes.Count != 0 ? DeletesTable : TransfersTable;
        return lane.FocusRows(FocusState.Keyboard);
    }

    public static string Describe(FileOperationKind kind, string source, string? destination) =>
        OperationText.Title(kind, source, destination);

    public static string MirrorTitle(MirrorQuestion question) => $"Mirror {question.Source} to {question.Destination}";

    public static string MirrorText(MirrorQuestion question)
    {
        var tally = question.Tally;
        List<string> counts = [];
        if (tally.Files != 0)
            counts.Add(tally.Files == 1 ? "1 file" : $"{tally.Files:N0} files");
        if (tally.Folders != 0)
            counts.Add(tally.Folders == 1 ? "1 folder" : $"{tally.Folders:N0} folders");
        var text = $"Mirror will permanently delete {string.Join(" and ", counts)} ({ByteSize.Format(tally.Bytes)}) " +
            $"from {question.Destination} because they aren't in {question.Source}.";
        return Dialogs.ProtectedKinds(tally.ProtectedAttributes) is { } kinds ? $"{text} Some of them are {kinds}." : text;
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

    public static string StatusText(OperationState state) => state switch
    {
        OperationState.Preparing => "Preparing",
        OperationState.Queued => "Queued",
        OperationState.Running => "Running",
        OperationState.Paused => "Paused",
        OperationState.Question => "Question",
        OperationState.Waiting => "Waiting",
        OperationState.Stopping => "Stopping",
        OperationState.Finished => "Done",
        OperationState.Stopped => "Stopped",
        OperationState.Issues => "Issues",
        _ => "Failed"
    };

    private void AddMenuItem(string text, string glyph, string key, OperationCommand command) =>
        _rowMenu.Items.Add(new MenuFlyoutItem
        {
            Text = text,
            Icon = new FontIcon { Glyph = glyph },
            KeyboardAcceleratorTextOverride = key,
            Command = command,
        });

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
        if (((FrameworkElement)sender).DataContext is InterruptedOperation operation)
            Model.Continue(operation);
    }

    private void OnDismiss(object sender, RoutedEventArgs args)
    {
        if (((FrameworkElement)sender).DataContext is InterruptedOperation operation)
            Model.Dismiss(operation);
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
