using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json;

namespace Syno.Files;

/// <summary>How a program lets go of the items, from the way that asks the person to the one that loses work.</summary>
public enum ReleaseWay
{
    /// <summary>Closes the program's windows, and the program asks whether to save.</summary>
    Close,

    /// <summary>Closes only the items in the program, which keeps running.</summary>
    Unlock,

    /// <summary>Stops the services that the program runs.</summary>
    Stop,

    /// <summary>Ends the program at once. What is not saved is lost.</summary>
    End
}

public sealed record ReleaseOrder(ProgramProcess Process, ReleaseWay Way, ImmutableArray<HeldFile> Files, ImmutableArray<string> Services)
{
    public static ReleaseOrder For(Holder holder, ReleaseWay way) =>
        new(holder.Process, way, [.. holder.Holds.Select(static hold => hold.File)], holder.Services);
}

public abstract record ReleaseOutcome
{
    private ReleaseOutcome() { }

    public sealed record Released : ReleaseOutcome;

    /// <summary>The person kept the program open when it asked, or refused Windows' question.</summary>
    public sealed record Declined : ReleaseOutcome;
    public sealed record Failed(int WindowsError) : ReleaseOutcome;
}

/// <summary>Makes programs let go of the files that <see cref="FileOperations.FindHoldersAsync"/> found.</summary>
/// <remarks>A program that ended since is released already, and a file that a program closed itself is too.</remarks>
public static class HolderRelease
{
    private const int AccessDenied = 5;
    private const int InvalidData = 13;
    private const int SharingViolation = 32;
    private const int Cancelled = 1223;
    private const int MostOrderBytes = 16 << 20;
    private const int GeneralFailure = 31;
    // An exit code holds a Windows error in its low 16 bits and one bit for each of the first orders above them. A process
    // that ends with an exception has a negative code.
    private const int ExitErrorBits = 16;
    private const int ExitOrderBits = 15;
    private static readonly TimeSpan EndWait = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan StopWait = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan Poll = TimeSpan.FromMilliseconds(100);
    // A window that asks nothing for this long is brought forward, because its question can be somewhere else.
    private const long Quiet = 1_000;
    // A window that is still open and answers this long after its question was kept open by the person.
    private const long KeptOpen = 3_000;
    // How long a program can take to close its files after its last window.
    private const long AfterWindows = 5_000;

    /// <remarks>Closing a program waits without a limit for the person to answer it; cancel to stop waiting.</remarks>
    public static Task<ReleaseOutcome> ReleaseAsync(ReleaseOrder order, CancellationToken cancellationToken = default) => Task.Run(async () =>
    {
        if (!RunningProcess.IsRunning(order.Process))
            return new ReleaseOutcome.Released();
        return order.Way switch
        {
            ReleaseWay.Close => await CloseAsync(order, cancellationToken).ConfigureAwait(false),
            ReleaseWay.Unlock => Outcome(Unlock(order, cancellationToken)),
            ReleaseWay.Stop => Outcome(await StopAsync(order, cancellationToken).ConfigureAwait(false)),
            _ => Outcome(RunningProcess.End(order.Process, EndWait))
        };
    }, cancellationToken);

    private static ReleaseOutcome Outcome(int error) => error == 0 ? new ReleaseOutcome.Released() : new ReleaseOutcome.Failed(error);

    private static async Task<int> StopAsync(ReleaseOrder order, CancellationToken token)
    {
        foreach (var service in order.Services)
        {
            if (await RunningServices.StopAsync(service, StopWait, token).ConfigureAwait(false) is var error and not 0)
                return error;
        }
        return 0;
    }

    private static int Unlock(ReleaseOrder order, CancellationToken token)
    {
        var result = 0;
        foreach (var file in order.Files)
        {
            var handles = file.Handles;
            if (handles.IsEmpty)
            {
                handles = [.. OpenFiles.Find(path => path.Equals(file.DevicePath, StringComparison.OrdinalIgnoreCase), shares: true, token,
                    order.Process.Id).Open.Select(static open => new HeldHandle(open.Value, open.Access))];
                // The program uses the file without a handle, as a loaded library, and only its end frees that.
                if (handles.IsEmpty)
                    result = SharingViolation;
            }
            foreach (var handle in handles)
            {
                if (OpenFiles.Close(order.Process.Id, handle, file.DevicePath) is var error and not 0)
                    result = error;
            }
        }
        return RunningProcess.IsRunning(order.Process) ? result : 0;
    }

    private static async Task<ReleaseOutcome> CloseAsync(ReleaseOrder order, CancellationToken token)
    {
        var asked = ProgramWindows.ReadWindows(order.Process.Id);
        if (asked.Count == 0)
            return new ReleaseOutcome.Failed(SharingViolation);
        foreach (var window in asked)
        {
            if (!ProgramWindows.AskToClose(window))
                return new ReleaseOutcome.Failed(AccessDenied);
        }

        var started = Environment.TickCount64;
        var broughtForward = false;
        var questioned = false;
        // Since when a window is open and answers without a question, and since when none is open.
        long? answers = null;
        long? closed = null;
        // Windows tells nobody when another program closes a file, so this asks until it has.
        while (HoldsAny(order))
        {
            var now = Environment.TickCount64;
            var open = ProgramWindows.ReadWindows(order.Process.Id).FindAll(asked.Contains);
            var question = open.Find(static window => !ProgramWindows.TakesInput(window));
            if (question != 0)
            {
                questioned = true;
                answers = null;
                if (!broughtForward)
                    ProgramWindows.BringForward(question);
                broughtForward = true;
            }
            else if (open.Count != 0)
            {
                // A program that saves on the thread of its window answers nothing meanwhile.
                if (!ProgramWindows.Answers(open[0]))
                    answers = null;
                else if (questioned && now - (answers ??= now) >= KeptOpen)
                    return new ReleaseOutcome.Declined();
                if (!broughtForward && now - started >= Quiet)
                {
                    broughtForward = true;
                    ProgramWindows.BringForward(open[0]);
                }
            }
            else if (now - (closed ??= now) >= AfterWindows)
                return new ReleaseOutcome.Failed(SharingViolation);
            await Task.Delay(Poll, token).ConfigureAwait(false);
        }
        return new ReleaseOutcome.Released();
    }

    /// <summary>Whether the program still has one of the files, as far as its handles tell. A file without a known handle is
    /// in use until the program ends.</summary>
    private static bool HoldsAny(ReleaseOrder order) => RunningProcess.IsRunning(order.Process) && order.Files.Any(file =>
        file.Handles.IsEmpty || file.Handles.Any(handle => OpenFiles.IsStillOpen(order.Process.Id, handle, file.DevicePath)));

    /// <summary>Saves orders for a copy of this program that runs as administrator.</summary>
    /// <returns>A key that the administrator's copy needs, so it carries out these orders and no others.</returns>
    public static async Task<string> SaveAsync(string file, ImmutableArray<ReleaseOrder> orders, CancellationToken cancellationToken = default)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(orders);
        await File.WriteAllBytesAsync(file, bytes, cancellationToken).ConfigureAwait(false);
        return Convert.ToHexString(SHA256.HashData(bytes));
    }

    /// <summary>Carries out saved orders as administrator. It stops when the person keeps a program open, and when
    /// <paramref name="file"/> is deleted, which is how the program that saved it cancels.</summary>
    /// <returns>The process's exit code for <see cref="ReadExitCode"/>.</returns>
    public static async Task<int> RunSavedAsync(string file, string key)
    {
        if (!File.Exists(file))
            return Cancelled;
        ImmutableArray<ReleaseOrder> orders;
        try
        {
            if (new FileInfo(file).Length > MostOrderBytes)
                return InvalidData;
            var bytes = await File.ReadAllBytesAsync(file).ConfigureAwait(false);
            // Another program of this person could change the file while Windows asks for permission.
            if (Convert.ToHexString(SHA256.HashData(bytes)) != key)
                return InvalidData;
            orders = JsonSerializer.Deserialize<ImmutableArray<ReleaseOrder>>(bytes);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            return InvalidData;
        }

        RunningProcess.EnableDebugPrivilege();
        using var stop = new CancellationTokenSource();
        await using var watch = new Timer(_ =>
        {
            if (!File.Exists(file))
                stop.Cancel();
        }, null, Poll, Poll);
        var firstError = 0;
        var released = 0;
        try
        {
            for (var index = 0; index < orders.Length; index++)
            {
                switch (await ReleaseAsync(orders[index], stop.Token).ConfigureAwait(false))
                {
                    case ReleaseOutcome.Released when index < ExitOrderBits:
                        released |= 1 << ExitErrorBits + index;
                        break;
                    case ReleaseOutcome.Declined:
                        return released | Cancelled;
                    case ReleaseOutcome.Failed failed when firstError == 0:
                        firstError = failed.WindowsError is > 0 and < 1 << ExitErrorBits ? failed.WindowsError : GeneralFailure;
                        break;
                }
            }
        }
        catch (OperationCanceledException)
        {
            return released | Cancelled;
        }
        return released | firstError;
    }

    /// <summary>What the exit code of an administrator's copy says about each of the orders it had.</summary>
    /// <remarks>The orders that did not succeed share the first failure. When one failed, an order after the first 15 counts
    /// as failed too, because the code has no place for it.</remarks>
    public static ImmutableArray<ReleaseOutcome> ReadExitCode(int code, int orders)
    {
        var error = code < 0 ? code : code & (1 << ExitErrorBits) - 1;
        ReleaseOutcome rest = error == Cancelled ? new ReleaseOutcome.Declined() : Outcome(error);
        return [.. Enumerable.Range(0, orders).Select(index =>
            code >= 0 && index < ExitOrderBits && (code >> ExitErrorBits + index & 1) != 0 ? new ReleaseOutcome.Released() : rest)];
    }
}
