using System.Diagnostics;

namespace Syno.Files;

internal enum CopyLane { Small, Large }

/// <summary>Files that one thread of a <see cref="CopyCrew"/> copies one after the other.</summary>
internal abstract class CopyWork
{
    private readonly TaskCompletionSource _done = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal required CopyLane Lane { get; init; }

    /// <summary>The bytes of the files; the large lane takes the largest work first.</summary>
    internal long Bytes { get; set; }

    internal Task Done => _done.Task;

    protected abstract void Run(CopyTurn turn);

    internal void Do(CopyTurn turn)
    {
        try
        {
            Run(turn);
            _done.SetResult();
        }
        catch (Exception failure)
        {
            _done.SetException(failure);
        }
    }
}

/// <summary>The threads that copy the files of one transfer, in two lanes: many small files at once, and few large ones.
/// They end when they have had nothing to do for a second.</summary>
internal sealed class CopyCrew(CopyNumbers numbers, CopyPace? pace = null) : IDisposable
{
    // Enough that no thread runs out while the walk reads the next folder.
    private const int WaitingForEach = 4;
    // Threads that only wait for the disk, so that the next large file is copied meanwhile.
    private const int MostHandedOn = 8;
    private const int LingerMilliseconds = 1000;
    private readonly object _gate = new();
    private readonly Queue<CopyWork> _smallFiles = new();
    private readonly PriorityQueue<CopyWork, long> _largeFiles = new();
    private readonly Threads _small = new(CopyLane.Small, pace?.First(CopyLane.Small) ?? numbers.Small);
    private readonly Threads _large = new(CopyLane.Large, pace?.First(CopyLane.Large) ?? numbers.Large);
    private readonly SemaphoreSlim _flushes = new(numbers.Flushes);
    private readonly SemaphoreSlim _largeFlush = new(1);
    private TaskCompletionSource? _room;
    private bool _isClosed;

    internal CopyNumbers Numbers => numbers;

    internal void Add(CopyWork work)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_isClosed, this);
            if (work.Lane == CopyLane.Large)
                _largeFiles.Enqueue(work, -work.Bytes);
            else
                _smallFiles.Enqueue(work);
            Wake();
        }
    }

    /// <summary>Completes when the small lane takes more work without a pile that grows with the folder.</summary>
    internal Task WaitForRoomAsync()
    {
        lock (_gate)
            return HasRoom ? Task.CompletedTask : (_room ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
    }

    private bool HasRoom => _smallFiles.Count < _small.Limit * WaitingForEach;

    private int Waiting(Threads lane) => lane.Lane == CopyLane.Large ? _largeFiles.Count : _smallFiles.Count;

    private bool HasTurn(Threads lane) => lane.Busy < lane.Limit && (!numbers.LargeAlone ||
        (lane.Lane == CopyLane.Large ? _small.Busy == 0 : _large.Busy == 0 && _largeFiles.Count == 0));

    // Runs inside the gate, after a change that can give a lane something to do.
    private void Wake()
    {
        Monitor.PulseAll(_gate);
        Start(_small);
        Start(_large);
        if (HasRoom)
        {
            _room?.SetResult();
            _room = null;
        }

        void Start(Threads lane)
        {
            for (var wanted = Waiting(lane) - lane.Idle; wanted > 0 && lane.Count - lane.HandedOn < lane.Limit && HasTurn(lane); wanted--)
            {
                lane.Count++;
                new Thread(() => Work(lane)) { IsBackground = true, Name = "Copy" }.Start();
            }
        }
    }

    private void Work(Threads lane)
    {
        while (Take(lane) is { } work)
        {
            var turn = new CopyTurn(this, lane);
            try
            {
                work.Do(turn);
            }
            finally
            {
                End(turn);
            }
        }
    }

    /// <returns>Null when the thread has nothing more to do.</returns>
    private CopyWork? Take(Threads lane)
    {
        lock (_gate)
        {
            while (true)
            {
                if (HasTurn(lane) && Waiting(lane) != 0)
                {
                    var work = lane.Lane == CopyLane.Large ? _largeFiles.Dequeue() : _smallFiles.Dequeue();
                    lane.Busy++;
                    Wake();
                    return work;
                }
                lane.Idle++;
                var isWoken = !_isClosed && Monitor.Wait(_gate, LingerMilliseconds);
                lane.Idle--;
                if (!isWoken && Waiting(lane) == 0)
                {
                    lane.Count--;
                    return null;
                }
            }
        }
    }

    private void End(CopyTurn turn)
    {
        lock (_gate)
        {
            if (turn.IsHandedOn)
                turn.Lane.HandedOn--;
            else
                turn.Lane.Busy--;
            Wake();
        }
    }

    /// <summary>Counts a file for the search of the fastest number, and follows what it finds.</summary>
    internal void Copied(CopyTurn turn, long bytes)
    {
        if (pace is null)
            return;
        // Asked here and not when a large file begins or ends, so a large file between two small ones changes nothing.
        if (turn.Lane == _small)
            pace.RunsBesideLarge(_large.Busy != 0);
        Follow(turn, pace.Ended(turn.Lane.Lane, bytes, Stopwatch.GetTimestamp()));
    }

    /// <summary>Follows the number after a file that was not copied, which is no measurement.</summary>
    internal void Passed(CopyTurn turn)
    {
        if (pace is not null)
            Follow(turn, pace.Passed(turn.Lane.Lane));
    }

    private void Follow(CopyTurn turn, int number)
    {
        lock (_gate)
        {
            if (turn.Lane.Limit == number)
                return;
            turn.Lane.Limit = number;
            Wake();
        }
    }

    /// <summary>Waits until the disk has written a file. Meanwhile the next large file takes the turn.</summary>
    internal int Flush(CopyTurn turn, long size, Func<int> flush)
    {
        if (turn.Lane == _large)
        {
            lock (_gate)
            {
                if (!turn.IsHandedOn && _large.HandedOn < MostHandedOn)
                {
                    turn.IsHandedOn = true;
                    _large.HandedOn++;
                    _large.Busy--;
                    Wake();
                }
            }
        }
        var gate = numbers.FlushesAlone(size) ? _largeFlush : _flushes;
        gate.Wait();
        try
        {
            return flush();
        }
        finally
        {
            gate.Release();
        }
    }

    /// <remarks>The caller has waited for all work before.</remarks>
    public void Dispose()
    {
        lock (_gate)
        {
            _isClosed = true;
            Monitor.PulseAll(_gate);
        }
    }

    /// <summary>The threads of one lane. Guarded by the crew's gate.</summary>
    internal sealed class Threads(CopyLane lane, int limit)
    {
        internal CopyLane Lane { get; } = lane;

        /// <summary>How many threads may copy at once. It can fall below <see cref="Busy"/>; then none starts a file until
        /// enough of them are done.</summary>
        internal int Limit { get; set; } = limit;
        internal int Count { get; set; }
        internal int Idle { get; set; }
        internal int Busy { get; set; }
        /// <summary>The threads that gave their turn to the next file and wait for the disk.</summary>
        internal int HandedOn { get; set; }
    }
}

/// <summary>The turn of one thread to copy one <see cref="CopyWork"/>.</summary>
internal sealed class CopyTurn(CopyCrew crew, CopyCrew.Threads lane)
{
    internal CopyCrew.Threads Lane { get; } = lane;
    internal bool IsHandedOn { get; set; }

    internal void Copied(long bytes) => crew.Copied(this, bytes);

    internal void Passed() => crew.Passed(this);

    internal int Flush(long size, Func<int> flush) => crew.Flush(this, size, flush);
}
