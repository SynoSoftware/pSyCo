namespace Syno.Files;

/// <summary>Tracks progress during each admitted dispatch of a transfer turn.</summary>
internal sealed class TransferStallWatch : IDisposable
{
    private static readonly TimeSpan Inactivity = TimeSpan.FromSeconds(3);
    private readonly Lock _gate = new();
    private readonly OperationWork _work;
    private readonly TimeProvider _clock;
    private readonly ITimer _timer;
    private readonly Operation<TransferProgress, TransferReport>? _progress;
    private readonly Action<TransferLocations>? _onStalled;
    private TransferLocations? _locations;
    private long _lastProgress;
    private ulong _written;
    private TransferFileProgress? _file;
    private bool _armed;

    internal TransferStallWatch(OperationWork work, TimeProvider clock,
        Operation<TransferProgress, TransferReport>? progress = null, Action<TransferLocations>? onStalled = null)
    {
        _work = work;
        _clock = clock;
        _progress = progress;
        _onStalled = onStalled;
        _timer = clock.CreateTimer(static state => ((TransferStallWatch)state!).Check(), this,
            Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        Transferred = Report;
        Progressed = MarkProgress;
    }

    internal Action<CopyBytes> Transferred { get; }
    internal Action Progressed { get; }

    internal void BeginCopy(string source)
    {
        _written = 0;
        PublishFile(new TransferFileProgress(source));
    }

    // The caller publishes the outcome and clears CurrentFile in one update.
    internal TransferFileProgress? TakeFile()
    {
        var file = _file;
        _file = null;
        return file;
    }

    internal Scope Begin(TransferLocations locations)
    {
        lock (_gate)
        {
            _locations = locations;
            Volatile.Write(ref _lastProgress, _clock.GetTimestamp());
            if (!_armed)
                Arm(Inactivity);
        }
        return new Scope(this);
    }

    private void Report(CopyBytes bytes)
    {
        // The copy reports cumulative writes on the worker that owns this scope.
        if (_file is not { } file || bytes.Written < _written)
            return;
        var added = bytes.Written - _written;
        _written = bytes.Written;
        if (added != 0)
            MarkProgress();
        PublishFile(file with { BytesReady = bytes.Reused + bytes.Written, TotalBytes = bytes.Total }, added);
    }

    private void MarkProgress() => Volatile.Write(ref _lastProgress, _clock.GetTimestamp());

    private void Check()
    {
        lock (_gate)
        {
            _armed = false;
            if (_locations is not { } locations)
                return;
            var remaining = Inactivity - _clock.GetElapsedTime(Volatile.Read(ref _lastProgress));
            if (remaining > TimeSpan.Zero)
                Arm(remaining);
            else if (_onStalled is { } stalled)
                stalled(locations);
            else
                _work.Queue.SetAside(_work.Turn, locations);
        }
    }

    private void Arm(TimeSpan after)
    {
        _timer.Change(after, Timeout.InfiniteTimeSpan);
        _armed = true;
    }

    private void End()
    {
        lock (_gate)
            _locations = null;
        PublishFile(null);
    }

    private void PublishFile(TransferFileProgress? file, ulong written = 0)
    {
        if (_file == file && written == 0)
            return;
        _file = file;
        _progress?.Update(new CopyChange(file, written), static (progress, change) => progress with
        {
            CurrentFile = change.File,
            BytesTransferred = progress.BytesTransferred + change.Written
        });
    }

    public void Dispose()
    {
        End();
        lock (_gate)
            _timer.Dispose();
    }

    private readonly record struct CopyChange(TransferFileProgress? File, ulong Written);

    internal readonly struct Scope(TransferStallWatch watch) : IDisposable
    {
        public void Dispose() => watch.End();
    }
}
