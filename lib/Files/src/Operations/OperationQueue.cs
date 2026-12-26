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

internal readonly record struct DeviceId(string Value);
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
    private TaskCompletionSource? _changed;

    /// <remarks>The preparer supplies canonical device IDs. Each volume pair receives one turn.</remarks>
    internal OperationId Enqueue(OperationLane lane, IEnumerable<DeviceId> devices, OperationId? operation = null)
    {
        var distinct = devices.Distinct().ToImmutableArray();
        if (distinct.IsEmpty)
            throw new ArgumentException("A scheduled turn requires a device.", nameof(devices));

        lock (_gate)
        {
            var queue = GetLane(lane);
            var turn = new Turn(operation ?? OperationId.Create(), lane, distinct);
            _turns.Add(turn.Id, turn);
            queue.Order.Add(turn);
            Commit(lane);
            return turn.Id;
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
        Commit(turn.Lane);
    }

    internal const int MaximumLimit = 3;

    internal void SetLimit(OperationLane lane, int limit)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(limit, MaximumLimit);
        lock (_gate)
        {
            var queue = GetLane(lane);
            if (queue.Limit == limit)
                return;
            var increasing = limit > queue.Limit;
            queue.Limit = limit;
            Commit(lane, allowYield: increasing);
        }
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
                turn.Priority = turn.CanStart;
            }
            else
            {
                turn.Priority = false;
                if (turn.Mode is TurnMode.Running or TurnMode.Yielding)
                {
                    for (var index = from + 1; index < to; index++)
                    {
                        var candidate = order[index];
                        if (candidate.CanStart && candidate.Devices.Any(device => turn.Devices.Contains(device)))
                            candidate.Priority = true;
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
        turn.IsPaused = false;
        turn.Priority = false;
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

    private void Commit(OperationLane lane, bool allowYield = true)
    {
        Admit(GetLane(lane), allowYield);
        _sequence++;
        _changed?.SetResult();
        _changed = null;
    }

    private static void Admit(Lane lane, bool allowYield)
    {
        var occupancy = new Dictionary<DeviceId, int>();
        foreach (var turn in lane.Order)
        {
            if (turn.Grant is not null)
                Count(turn);
        }

        for (var index = 0; index < lane.Order.Count; index++)
        {
            var turn = lane.Order[index];
            if (!turn.CanStart)
                continue;
            if (turn.Devices.All(device => occupancy.GetValueOrDefault(device) < lane.Limit))
            {
                turn.Priority = false;
                turn.ReturnAfter = null;
                turn.SetMode(TurnMode.Running);
                Count(turn);
            }
            else if (allowYield && turn.Priority)
            {
                RequestYield(lane, index, occupancy);
            }
        }

        void Count(Turn turn)
        {
            foreach (var device in turn.Devices)
                occupancy[device] = occupancy.GetValueOrDefault(device) + 1;
        }
    }

    private static void RequestYield(Lane lane, int index, Dictionary<DeviceId, int> occupancy)
    {
        var turn = lane.Order[index];
        var needed = new Dictionary<DeviceId, int>();
        foreach (var device in turn.Devices)
        {
            var shortfall = occupancy.GetValueOrDefault(device) - lane.Limit + 1;
            if (shortfall > 0)
                needed.Add(device, shortfall);
        }

        var victims = new List<Turn>();
        for (var later = lane.Order.Count - 1; later > index && needed.Count != 0; later--)
        {
            var holder = lane.Order[later];
            if (holder.Mode is not (TurnMode.Running or TurnMode.Yielding))
                continue;

            var contributes = false;
            foreach (var device in holder.Devices)
            {
                if (!needed.TryGetValue(device, out var count))
                    continue;
                contributes = true;
                if (count == 1)
                    needed.Remove(device);
                else
                    needed[device] = count - 1;
            }
            if (contributes && holder.Mode == TurnMode.Running)
                victims.Add(holder);
        }

        // A priority move can interrupt holders only if it can obtain every device once they are quiet.
        if (needed.Count == 0)
        {
            foreach (var victim in victims)
            {
                victim.ReturnAfter = turn;
                victim.SetMode(TurnMode.Yielding);
            }
        }
    }

    private sealed class Lane
    {
        internal List<Turn> Order { get; } = [];
        internal int Limit { get; set; } = 1;
    }

    private sealed class Turn(OperationId id, OperationLane lane, ImmutableArray<DeviceId> devices)
    {
        private long _generation;

        internal OperationId Id { get; } = id;
        internal OperationLane Lane { get; } = lane;
        internal ImmutableArray<DeviceId> Devices { get; } = devices;
        internal int Workers { get; set; }
        internal TurnMode Mode { get; private set; } = TurnMode.Waiting;
        internal bool IsPaused { get; set; }
        internal bool Priority { get; set; }
        internal Turn? ReturnAfter { get; set; }
        internal bool CanOrder => Mode.CanOrder();
        internal bool IsAwaitingAnswer => Mode == TurnMode.SetAside && StalledTransfer is null;
        internal bool CanStart => !IsPaused && (ReturnAfter is null or { Mode: TurnMode.Ended or TurnMode.WaitingForTransfer }
            or { IsPaused: true }) &&
            Mode is TurnMode.Waiting or TurnMode.Yielded;
        internal TurnGrant? Grant { get; private set; }
        private TransferLocations? StalledTransfer { get; set; }
        private TransferBlocker? Blocker { get; set; }
        internal TurnStatus Status => new(Id, Lane, Mode, IsPaused, Grant, StalledTransfer, Blocker);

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

        internal void SetMode(TurnMode mode)
        {
            Mode = mode;
            Grant = mode switch
            {
                TurnMode.Running => new TurnGrant(Id, ++_generation),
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
