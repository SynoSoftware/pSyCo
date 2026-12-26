using System.Collections.Immutable;

namespace Syno.Files;

public enum OperationLane { Transfers, Deletes }

public enum TurnMode
{
    Waiting, Running, Yielding, Yielded, SetAside, Stopping, Ended, WaitingForTransfer
}

internal static class TurnModes
{
    internal static bool CanOrder(this TurnMode mode) => mode is TurnMode.Waiting or TurnMode.Running or TurnMode.Yielding
        or TurnMode.Yielded or TurnMode.SetAside or TurnMode.WaitingForTransfer;
}

internal enum WorkerUpdate { Quiet, Finished }

public readonly record struct OperationId
{
    private static long _next;
    private readonly long _value;

    private OperationId(long value) => _value = value;

    internal static OperationId Create() => new(Interlocked.Increment(ref _next));
}

internal readonly record struct TurnGrant(OperationId Turn, long Generation);
public readonly record struct TransferLocations(string Source, string Destination);
internal readonly record struct TurnStatus(OperationId Turn, OperationLane Lane, TurnMode Mode, bool IsPaused, TurnGrant? Grant,
    TransferLocations? StalledTransfer, TransferBlocker? Blocker)
{
    internal OperationId? BlockingTransfer => Blocker?.Active;

    /// <summary>The operation that this one waits for: it holds a drive that this one needs, or uses the same files.</summary>
    internal OperationId? WaitsFor { get; init; }
    internal ImmutableArray<DriveUse> Drives { get; init; }
    /// <summary>Grows with each start of a turn in the queue; 0 before the first one.</summary>
    internal long LastStart { get; init; }
}
internal sealed record QueueSnapshot(long Sequence, ImmutableArray<TurnStatus> Turns);
internal readonly record struct TurnObservation(TurnStatus Status, Task Changed);
internal readonly record struct OperationWork(OperationQueue Queue, OperationId Turn);

internal readonly record struct TransferBlocker(OperationId? Active, Guid? Interrupted)
{
    internal TransferBlocker(OperationId active) : this(active, null) { }
    internal TransferBlocker(Guid interrupted) : this(null, interrupted) { }
}

/// <summary>Owns admission for prepared volume pairs in both operation lanes.</summary>
internal sealed class OperationQueue
{
    private readonly Lock _gate = new();
    private readonly Lane _transfers = new();
    private readonly Lane _deletes = new();
    private readonly Dictionary<OperationId, Turn> _turns = [];
    private long _sequence;
    private long _starts;
    private TaskCompletionSource? _changed;

    /// <param name="devices">The devices that the turn holds while it runs, which <see cref="OperationVolume.HeldBy"/> chooses.</param>
    /// <param name="files">The files that the operation uses. It waits for an earlier one that changes them, or uses what this one
    /// changes; null waits for none.</param>
    /// <param name="replaces">A turn of the lane that <see cref="Hold"/> holds. The new one takes its place and its pause, and it ends.
    /// The new one goes last when that turn is no longer held.</param>
    /// <param name="drives">Every drive that the operation works on, for the person to see; null for the devices that it holds.</param>
    internal OperationId Enqueue(OperationLane lane, IEnumerable<DeviceId> devices, OperationId? operation = null, UsedFiles? files = null,
        ImmutableArray<DriveUse>? drives = null, OperationId? replaces = null)
    {
        var distinct = devices.Distinct().ToImmutableArray();
        if (distinct.IsEmpty)
            throw new ArgumentException("A scheduled turn requires a device.", nameof(devices));

        lock (_gate)
        {
            var queue = GetLane(lane);
            var turn = new Turn(operation ?? OperationId.Create(), lane, distinct)
            {
                Files = files, Drives = drives ?? [.. distinct.Select(static device => new DriveUse(device, Reads: false, Writes: false))]
            };
            if (files is not null)
            {
                foreach (var other in queue.Order)
                {
                    if (other.Files?.Meets(files) != true)
                        continue;
                    // Either of the two can stand first once the person moves one.
                    other.SharesFiles.Add(turn);
                    turn.SharesFiles.Add(other);
                }
            }
            _turns.Add(turn.Id, turn);
            if (replaces is { } id && _turns.TryGetValue(id, out var former) && former.IsHeld)
            {
                (turn.IsPaused, turn.PutBefore) = (former.IsPaused, former.PutBefore);
                queue.Order.Insert(queue.Order.IndexOf(former), turn);
                Stop(former);
            }
            else
                queue.Order.Add(turn);
            Commit(lane);
            return turn.Id;
        }
    }

    /// <summary>Keeps a turn that has not started from starting, so that another one can replace it. It keeps its place.</summary>
    /// <returns>False when it has started, ended, or is held already.</returns>
    internal bool Hold(OperationId id)
    {
        lock (_gate)
            return _turns.TryGetValue(id, out var turn) && turn is { Mode: TurnMode.Waiting, LastStart: 0, IsHeld: false } && (turn.IsHeld = true);
    }

    /// <summary>Lets a held turn go on that nothing replaced.</summary>
    internal void Release(OperationId id)
    {
        lock (_gate)
        {
            if (!_turns.TryGetValue(id, out var turn) || !turn.IsHeld)
                return;
            turn.IsHeld = false;
            Commit(turn.Lane);
        }
    }

    /// <returns>The transfer that a new one with these devices and files would wait for; null when it would start at once.</returns>
    /// <param name="replaced">The waiting turn whose place the new one takes; null for a new last turn.</param>
    internal OperationId? FindBlocker(IEnumerable<DeviceId> devices, UsedFiles files, OperationId? replaced = null)
    {
        var needed = devices.ToHashSet();
        lock (_gate)
        {
            // The same order as in Admit: a waiting turn holds no device, so it stops only one that needs its files.
            var isBefore = true;
            var blocker = _transfers.Order.Find(turn =>
                {
                    if (turn.Id == replaced)
                        return isBefore = false;
                    return (isBefore || turn.LastStart != 0) && turn.GoesOn && turn.Files?.Meets(files) == true;
                }) ??
                _transfers.Order.Find(turn => turn.Grant is not null && turn.Devices.Any(needed.Contains));
            return blocker?.Id;
        }
    }

    internal QueueSnapshot Snapshot()
    {
        lock (_gate)
            return new QueueSnapshot(_sequence, _transfers.Order.Concat(_deletes.Order).Select(turn => turn.Status).ToImmutableArray());
    }

    internal TurnObservation? Observe(OperationId id)
    {
        lock (_gate)
            return _turns.TryGetValue(id, out var turn) ? new TurnObservation(turn.Status, ChangeTask()) : null;
    }

    internal async Task<T> RunAsync<T>(OperationId id, Func<OperationWork, CancellationToken, Task<T>> worker,
        CancellationToken cancellationToken)
    {
        try
        {
            using var cancel = cancellationToken.Register(() => Stop(id));
            using var stop = new CancellationTokenSource();
            var result = Task.Run(() => worker(new(this, id), stop.Token));
            while (!result.IsCompleted)
            {
                if (Observe(id) is not { } turn ||
                    turn.Status.Mode is TurnMode.Stopping or TurnMode.Ended)
                {
                    await stop.CancelAsync().ConfigureAwait(false);
                    break;
                }
                await Task.WhenAny(result, turn.Changed).ConfigureAwait(false);
            }
            return await result.ConfigureAwait(false);
        }
        finally
        {
            CompleteWork(id);
        }
    }

    internal Task WaitForChangeAsync(long sequence, CancellationToken cancellationToken)
    {
        lock (_gate)
            return sequence == _sequence ? ChangeTask().WaitAsync(cancellationToken) : Task.CompletedTask;
    }

    private Task ChangeTask() => (_changed ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;

    internal ValueTask<bool> EnterWorkAsync(OperationId id, CancellationToken cancellationToken) =>
        WaitForGrantAsync(id, countWorker: true, cancellationToken);

    /// <remarks>One read-only step may finish after the turn yields, as with directory read-ahead.</remarks>
    internal ValueTask<bool> WaitForReadAsync(OperationId id, CancellationToken cancellationToken) =>
        WaitForGrantAsync(id, countWorker: false, cancellationToken);

    private async ValueTask<bool> WaitForGrantAsync(OperationId id, bool countWorker, CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Task changed;
            lock (_gate)
            {
                if (!_turns.TryGetValue(id, out var turn))
                    return false;
                switch (turn.Mode)
                {
                    case TurnMode.Running:
                        if (countWorker)
                            turn.Workers++;
                        return true;
                    case TurnMode.Yielding when turn.Workers == 0:
                        Yield(turn);
                        continue;
                    case TurnMode.Stopping or TurnMode.Ended:
                        return false;
                }
                changed = ChangeTask();
            }

            await changed.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Lets a worker in the middle of a file give the disks away while its turn yields, and waits until the turn
    /// runs again or stops. The worker stays inside its work, also when <paramref name="cancellationToken"/> ends the wait.</summary>
    internal async ValueTask RestAsync(OperationId id, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            if (_turns[id].Mode != TurnMode.Yielding)
                return;
            LeaveWork(id);
        }
        while (true)
        {
            Task changed;
            lock (_gate)
            {
                var turn = _turns[id];
                if (turn.Mode is TurnMode.Running or TurnMode.Stopping)
                {
                    turn.Workers++;
                    return;
                }
                if (turn.Mode == TurnMode.Yielding && turn.Workers == 0)
                {
                    Yield(turn);
                    continue;
                }
                changed = ChangeTask();
            }
            try
            {
                await changed.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                lock (_gate)
                    _turns[id].Workers++;
                throw;
            }
        }
    }

    internal void LeaveWork(OperationId id)
    {
        lock (_gate)
        {
            var turn = _turns[id];
            if (--turn.Workers != 0)
                return;
            if (turn.Mode is TurnMode.Yielding or TurnMode.SetAside)
                Yield(turn);
        }
    }

    /// <remarks>Every worker inside the turn's work has stopped making progress; each one leaves when its call
    /// returns, and the last one to leave yields the turn.</remarks>
    internal bool SetAside(OperationId id, TransferLocations locations)
    {
        lock (_gate)
        {
            var turn = _turns[id];
            if (turn.Lane != OperationLane.Transfers || turn.Workers == 0 ||
                turn.Grant is null || turn.Mode is not (TurnMode.Running or TurnMode.Yielding or TurnMode.Stopping))
                return false;

            turn.SetAside(locations);
            MoveAside(turn);
            return true;
        }
    }

    internal bool WaitForAnswer(OperationId id)
    {
        lock (_gate)
        {
            if (!_turns.TryGetValue(id, out var turn) || turn.Lane != OperationLane.Transfers || turn.Workers != 0)
                return false;
            if (turn.IsAwaitingAnswer)
                return true;
            if (turn.Mode is not (TurnMode.Running or TurnMode.Yielding or TurnMode.Yielded))
                return false;
            turn.SetMode(TurnMode.SetAside);
            MoveAside(turn);
            return true;
        }
    }

    internal void ResumeAnswered(OperationId id)
    {
        lock (_gate)
        {
            if (!_turns.TryGetValue(id, out var turn) || !turn.IsAwaitingAnswer)
                return;
            turn.SetMode(TurnMode.Yielded);
            Commit(turn.Lane);
        }
    }

    /// <remarks>Call with the worker token between Delete phases. The next phase must enter work again.</remarks>
    internal async ValueTask<bool> WaitForTransferAsync(OperationId id, TransferBlocker blocker, Task completion,
        CancellationToken token)
    {
        if (token.IsCancellationRequested)
            return false;
        lock (_gate)
        {
            if (!_turns.TryGetValue(id, out var turn) || !turn.CanOrder)
                return false;
            if (turn.Lane != OperationLane.Deletes || turn.Workers != 0 || turn.Mode == TurnMode.WaitingForTransfer)
                throw new InvalidOperationException("A Delete can wait for a transfer only between phases.");
            if (completion.IsCompleted)
                return true;

            turn.WaitForTransfer(blocker);
            Commit(turn.Lane);
        }

        await completion.WaitAsync(token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        lock (_gate)
        {
            if (!_turns.TryGetValue(id, out var turn) || turn.Mode != TurnMode.WaitingForTransfer)
                return false;
            var stopped = token.IsCancellationRequested;
            if (stopped)
                Stop(turn);
            else
                turn.SetMode(TurnMode.Yielded);
            Commit(turn.Lane);
            return !stopped;
        }
    }

    private void MoveAside(Turn turn)
    {
        var order = GetLane(turn.Lane).Order;
        order.Remove(turn);
        order.Add(turn);
        foreach (var item in order)
        {
            if (item.ReturnAfter == turn)
                item.ReturnAfter = null;
        }
        Commit(turn.Lane);
    }

    internal void CompleteWork(OperationId id)
    {
        lock (_gate)
        {
            if (!_turns.TryGetValue(id, out var turn))
                return;
            if (turn.Workers != 0)
                throw new InvalidOperationException("An operation cannot finish with active workers.");
            Retire(turn);
        }
    }

    private void Yield(Turn turn)
    {
        turn.SetMode(TurnMode.Yielded);
        Commit(turn.Lane);
    }

    private void Retire(Turn turn)
    {
        turn.SetMode(TurnMode.Ended);
        GetLane(turn.Lane).Order.Remove(turn);
        _turns.Remove(turn.Id);
        foreach (var other in turn.SharesFiles)
            other.SharesFiles.Remove(turn);
        Commit(turn.Lane);
    }

    internal bool SetPaused(OperationId id, bool paused)
    {
        lock (_gate)
        {
            if (!_turns.TryGetValue(id, out var turn) || !turn.CanOrder || turn.IsPaused == paused)
                return false;
            turn.IsPaused = paused;
            if (paused && turn.Mode == TurnMode.Running)
                turn.SetMode(TurnMode.Yielding);
            Commit(turn.Lane);
            return true;
        }
    }

    internal bool MoveBefore(OperationId id, OperationId? before)
    {
        lock (_gate)
        {
            if (!_turns.TryGetValue(id, out var turn) || !turn.CanOrder || before == id)
                return false;
            var order = GetLane(turn.Lane).Order;
            var from = order.IndexOf(turn);
            var to = order.Count;
            if (before is OperationId next)
            {
                if (!_turns.TryGetValue(next, out var target) || target.Lane != turn.Lane || !target.CanOrder)
                    return false;
                to = order.IndexOf(target);
            }

            if (to == from || to == from + 1)
                return false;
            if (to < from)
            {
                turn.PutBefore = turn.CanStart ? [.. turn.PutBefore ?? [], .. order[to..from]] : null;
            }
            else
            {
                turn.PutBefore = null;
                if (turn.Mode is TurnMode.Running or TurnMode.Yielding)
                {
                    for (var index = from + 1; index < to; index++)
                    {
                        var candidate = order[index];
                        if (candidate.CanStart && candidate.Devices.Any(device => turn.Devices.Contains(device)))
                            (candidate.PutBefore ??= []).Add(turn);
                    }
                }
                to--;
            }

            order.RemoveAt(from);
            order.Insert(to, turn);
            var earlier = new HashSet<Turn>();
            foreach (var item in order)
            {
                if (item.ReturnAfter is { } blocker && !earlier.Contains(blocker))
                    item.ReturnAfter = null;
                earlier.Add(item);
            }
            Commit(turn.Lane);
            return true;
        }
    }

    internal bool Stop(OperationId id)
    {
        lock (_gate)
        {
            if (!_turns.TryGetValue(id, out var turn) || !Stop(turn))
                return false;
            Commit(turn.Lane);
            return true;
        }
    }

    internal void StopLane(OperationLane lane)
    {
        lock (_gate)
        {
            var changed = false;
            foreach (var turn in GetLane(lane).Order)
                changed |= Stop(turn);
            if (changed)
                Commit(lane);
        }
    }

    /// <remarks>Workers report Quiet after finishing in-flight writes. Only their current grant can change the turn.</remarks>
    internal bool Report(TurnGrant grant, WorkerUpdate update)
    {
        lock (_gate)
        {
            if (!_turns.TryGetValue(grant.Turn, out var turn) || turn.Grant != grant || turn.Workers != 0)
                return false;
            switch (update, turn.Mode)
            {
                case (WorkerUpdate.Quiet, TurnMode.Yielding):
                    Yield(turn);
                    return true;
                case (WorkerUpdate.Finished, _):
                    Retire(turn);
                    return true;
                default:
                    return false;
            }
        }
    }

    private static bool Stop(Turn turn)
    {
        if (!turn.CanOrder)
            return false;
        turn.IsPaused = turn.IsHeld = false;
        turn.PutBefore = null;
        turn.ReturnAfter = null;
        turn.SetMode(turn.Mode switch
        {
            // A turn that gave its disks away ends without them: what is left to clean up is a file or two.
            TurnMode.Running or TurnMode.Yielding or TurnMode.Yielded or TurnMode.SetAside or TurnMode.WaitingForTransfer =>
                TurnMode.Stopping,
            _ => TurnMode.Ended
        });
        return true;
    }

    private Lane GetLane(OperationLane lane) => lane switch
    {
        OperationLane.Transfers => _transfers,
        OperationLane.Deletes => _deletes,
        _ => throw new ArgumentOutOfRangeException(nameof(lane))
    };

    private void Commit(OperationLane lane)
    {
        Admit(GetLane(lane).Order);
        _sequence++;
        _changed?.SetResult();
        _changed = null;
    }

    /// <summary>Starts every turn that can start. One turn at a time holds a device, because two on one drive only share its
    /// speed.</summary>
    private void Admit(List<Turn> order)
    {
        var holders = new Dictionary<DeviceId, Turn>();
        foreach (var turn in order)
        {
            if (turn.Grant is not null)
                Hold(turn);
        }

        for (var index = 0; index < order.Count; index++)
        {
            var turn = order[index];
            turn.WaitsFor = null;
            // The turn that it made room for can wait for the files of this one, also through others. Then this one goes first.
            if (turn.ReturnAfter is { } favoured && WaitsFor(order, favoured, turn, []))
                turn.ReturnAfter = null;
            if (!turn.CanStart)
            {
                turn.WaitsFor = turn.ReturnAfter;
                continue;
            }
            turn.WaitsFor = UsersOfFiles(order, turn).FirstOrDefault() ??
                turn.Devices.Select(device => holders.GetValueOrDefault(device)).FirstOrDefault(static holder => holder is not null);
            if (turn.WaitsFor is null)
            {
                turn.PutBefore = null;
                turn.ReturnAfter = null;
                turn.Start(++_starts);
                // From now on its files are half done, so also a turn that the person put before it waits, unless they do that again.
                foreach (var other in order)
                    other.PutBefore?.Remove(turn);
                Hold(turn);
            }
            else if (turn.PutBefore is not null)
                RequestYield(order, index, holders);
        }

        void Hold(Turn turn)
        {
            foreach (var device in turn.Devices)
                holders[device] = turn;
        }
    }

    /// <returns>The turns that use the same files and go first: those that work, those that started, and for a turn that did not start
    /// also those that stand before it. The person can put a turn before one that started; it then waits only until that one is quiet.</returns>
    /// <remarks>Of two that both started and stand still, the one that ran last goes first, because its files are half done. So the
    /// turns never wait for each other in a circle.</remarks>
    private static IEnumerable<Turn> UsersOfFiles(List<Turn> order, Turn turn)
    {
        if (turn.Grant is not null || turn.SharesFiles.Count == 0)
            yield break;
        var isBefore = true;
        foreach (var other in order)
        {
            if (other == turn)
                isBefore = false;
            else if (other.GoesOn && turn.SharesFiles.Contains(other) && (other.Grant is not null || isBefore && turn.LastStart == 0 ||
                other.LastStart > turn.LastStart && turn.PutBefore?.Contains(other) != true))
                yield return other;
        }
    }

    /// <summary>Whether <paramref name="turn"/> starts only after <paramref name="other"/>, directly or through turns between them.</summary>
    private static bool WaitsFor(List<Turn> order, Turn turn, Turn other, HashSet<Turn> seen)
    {
        if (!seen.Add(turn))
            return false;
        foreach (var next in UsersOfFiles(order, turn))
        {
            // One that works makes room for a turn that the person put before it.
            if (turn.PutBefore?.Contains(next) == true)
                continue;
            if (next == other || WaitsFor(order, next, other, seen))
                return true;
        }
        return turn.ReturnAfter is { } favoured && favoured != other && WaitsFor(order, favoured, other, seen);
    }

    private static void RequestYield(List<Turn> order, int index, Dictionary<DeviceId, Turn> holders)
    {
        var turn = order[index];
        Turn[] users = [.. UsersOfFiles(order, turn)];
        // One that the person did not put this turn before keeps its files also while it makes room.
        if (users.Any(user => turn.PutBefore?.Contains(user) != true))
            return;
        HashSet<Turn> needed = [.. turn.Devices.Where(holders.ContainsKey).Select(device => holders[device]), .. users];
        // A priority move can interrupt others only if it can start once they are quiet.
        if (needed.Any(holder => holder.Mode is not (TurnMode.Running or TurnMode.Yielding) || order.IndexOf(holder) < index))
            return;
        foreach (var victim in needed.Where(static holder => holder.Mode == TurnMode.Running))
        {
            victim.ReturnAfter = turn;
            victim.SetMode(TurnMode.Yielding);
        }
    }

    private sealed class Lane
    {
        internal List<Turn> Order { get; } = [];
    }

    private sealed class Turn(OperationId id, OperationLane lane, ImmutableArray<DeviceId> devices)
    {
        internal OperationId Id { get; } = id;
        internal OperationLane Lane { get; } = lane;
        internal ImmutableArray<DeviceId> Devices { get; } = devices;
        internal int Workers { get; set; }
        internal TurnMode Mode { get; private set; } = TurnMode.Waiting;
        internal bool IsPaused { get; set; }
        /// <summary>Another turn is about to replace this one.</summary>
        internal bool IsHeld { get; set; }
        /// <summary>The turns that the person put this one before, until it starts; null for a turn that keeps its place.</summary>
        internal HashSet<Turn>? PutBefore { get; set; }
        internal Turn? ReturnAfter { get; set; }
        internal bool CanOrder => Mode.CanOrder();
        internal bool IsAwaitingAnswer => Mode == TurnMode.SetAside && StalledTransfer is null;
        internal UsedFiles? Files { get; init; }
        internal ImmutableArray<DriveUse> Drives { get; init; }
        /// <summary>The other turns of the lane that change files which this one uses, or the other way round.</summary>
        internal HashSet<Turn> SharesFiles { get; } = [];
        /// <summary>Grows with each start of a turn in the queue; 0 before the first one.</summary>
        internal long LastStart { get; private set; }
        /// <summary>Whether a turn that needs the same files waits for this one. A paused one holds up nobody once its workers are
        /// quiet, and one whose drive or person does not answer never does.</summary>
        internal bool GoesOn => Grant is not null || !IsPaused && !IsHeld && Mode is TurnMode.Waiting or TurnMode.Yielded;
        internal Turn? WaitsFor { get; set; }
        internal bool CanStart => !IsPaused && !IsHeld && (ReturnAfter is null or { Mode: TurnMode.Ended or TurnMode.WaitingForTransfer }
            or { IsPaused: true }) &&
            Mode is TurnMode.Waiting or TurnMode.Yielded;
        internal TurnGrant? Grant { get; private set; }
        private TransferLocations? StalledTransfer { get; set; }
        private TransferBlocker? Blocker { get; set; }
        internal TurnStatus Status => new(Id, Lane, Mode, IsPaused, Grant, StalledTransfer, Blocker)
        {
            WaitsFor = WaitsFor?.Id, Drives = Drives, LastStart = LastStart
        };

        internal void WaitForTransfer(TransferBlocker blocker)
        {
            SetMode(TurnMode.WaitingForTransfer);
            Blocker = blocker;
        }

        internal void SetAside(TransferLocations locations)
        {
            Grant = null;
            StalledTransfer = locations;
            SetMode(Mode == TurnMode.Stopping ? TurnMode.Stopping : TurnMode.SetAside);
        }

        internal void Start(long start)
        {
            LastStart = start;
            SetMode(TurnMode.Running);
        }

        internal void SetMode(TurnMode mode)
        {
            Mode = mode;
            Grant = mode switch
            {
                TurnMode.Running => new TurnGrant(Id, LastStart),
                TurnMode.Yielding or TurnMode.Stopping => Grant,
                _ => null
            };
            if (mode is not (TurnMode.SetAside or TurnMode.Stopping))
                StalledTransfer = null;
            if (mode != TurnMode.WaitingForTransfer)
                Blocker = null;
        }
    }
}
