using System.Collections.Immutable;
using Syno.Files;
using Syno.SyCo;
using Syno.SyCo.ViewModels;

/// <summary>The one status word of an operation, which the lanes, the status line, the status bar and the taskbar share.</summary>
static class OperationStateChecks
{
    internal static void Check()
    {
        CheckPrecedence();
        CheckEndedStates();
        CheckSummary();
    }

    private static void CheckPrecedence()
    {
        (OperationTurn? Turn, bool CanAct, bool HasProgress, int Questions, OperationState Expected, string Case)[] rows =
        [
            (null, true, false, 0, OperationState.Preparing, "no turn, no progress"),
            (null, true, true, 0, OperationState.Running, "no turn, progress"),
            (Turn(TurnMode.Waiting), true, false, 0, OperationState.Queued, "Waiting"),
            (Turn(TurnMode.Yielding), true, true, 0, OperationState.Queued, "Yielding"),
            (Turn(TurnMode.Yielded), true, true, 0, OperationState.Queued, "Yielded"),
            (Turn(TurnMode.Running), true, false, 0, OperationState.Running, "Running"),
            (Turn(TurnMode.SetAside), true, false, 0, OperationState.Question, "SetAside"),
            (Turn(TurnMode.SetAside, stalled: true), true, false, 0, OperationState.Waiting, "SetAside, stalled"),
            (Turn(TurnMode.Stopping), true, true, 0, OperationState.Stopping, "Stopping"),
            (Turn(TurnMode.WaitingForCleanup), true, true, 0, OperationState.Stopping, "WaitingForCleanup"),
            (Turn(TurnMode.Cleaning), true, true, 0, OperationState.Stopping, "Cleaning"),
            (Turn(TurnMode.Ended), true, true, 0, OperationState.Running, "Ended, before the report"),
            (Turn(TurnMode.WaitingForTransfer), true, false, 0, OperationState.Waiting, "WaitingForTransfer"),
            (Turn(TurnMode.WaitingForTransfer), false, false, 0, OperationState.Waiting, "WaitingForTransfer, Stop requested"),
            (Turn(TurnMode.Running, paused: true), true, true, 0, OperationState.Paused, "Running, paused"),
            (Turn(TurnMode.Waiting, paused: true), true, false, 0, OperationState.Paused, "Waiting, paused"),
            (Turn(TurnMode.Running), false, true, 0, OperationState.Stopping, "Running, Stop requested"),
            (Turn(TurnMode.Running, paused: true), false, true, 0, OperationState.Stopping, "paused, Stop requested"),
            (null, false, false, 0, OperationState.Stopping, "no turn, Stop requested"),
            (Turn(TurnMode.Running), true, true, 2, OperationState.Question, "questions while running"),
            (Turn(TurnMode.Waiting), true, false, 1, OperationState.Question, "questions while queued"),
            (Turn(TurnMode.Running, paused: true), true, true, 1, OperationState.Paused, "questions while paused"),
            (Turn(TurnMode.Running), false, true, 1, OperationState.Stopping, "questions after Stop"),
        ];

        foreach (var row in rows)
        {
            var state = OperationActivity.ReadState(row.Turn, row.CanAct, row.HasProgress, row.Questions);
            Require(state == row.Expected, $"An operation with {row.Case} showed {state}, not {row.Expected}.");
        }
    }

    private static void CheckEndedStates()
    {
        var failed = new ExtractReport([], Stopped: false, new IOException("The archive is damaged."));
        var failedAfterStop = new ExtractReport([], Stopped: true, new IOException("The archive is damaged."));
        var unpacked = new ExtractReport([], Stopped: false, Failure: null);
        Require(ExtractActivity.ReadEndedState(ImmutableArray.Create(Part(failed), Part(failedAfterStop))) == OperationState.Failed,
            "An Unpack whose every archive failed did not show Failed.");
        Require(ExtractActivity.ReadEndedState(ImmutableArray.Create(Part(failed), Part(unpacked))) == OperationState.Finished,
            "An Unpack failed although one of its archives unpacked.");

        var notWritten = Archive(new ArchiveWrite.Failed(@"D:\a.txt", 5));
        Require(PackActivity.ReadEndedState(ImmutableArray.Create(Archive(new ArchiveWrite.Stopped()), notWritten)) ==
                OperationState.Stopped,
            "A Pack with a stopped archive did not show Stopped.");
        Require(PackActivity.ReadEndedState(ImmutableArray.Create(Archive(new ArchiveWrite.NameInUse()), notWritten)) ==
                OperationState.Failed,
            "A Pack that wrote no archive did not show Failed.");

        var noRecord = new RenameReport([], Stopped: false) { RecoveryFailure = new EntryEditOutcome.RecoveryFailed(@"D:\record", 5) };
        Require(RenameActivity.ReadEndedState(noRecord) == OperationState.Failed,
            "A Rename that could not write its recovery record showed Finished.");
        Require(RenameActivity.ReadEndedState(noRecord with { Outcomes = [new RenameOutcome.Renamed("a.txt")] }) ==
                OperationState.Finished,
            "A Rename that renamed its entries showed Failed because its record stayed.");
    }

    private static void CheckSummary()
    {
        Require(OperationText.Summary(new(0, Stopping: 1, 0, 0, 0, 0)).Contains('1'),
            "A lane whose only operation stops showed an empty line.");
    }

    private static OperationTurn Turn(TurnMode mode, bool paused = false, bool stalled = false) =>
        new(default, OperationLane.Transfers, mode, paused, stalled ? new TransferLocations(@"D:\From", @"E:\To") : null);

    private static ExtractedArchive Part(ExtractReport report) => new(@"D:\a.zip", @"D:\a", report);

    private static ArchiveCreateReport Archive(ArchiveWrite result) => new(@"D:\a.zip", 0, 0, [], result);

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
