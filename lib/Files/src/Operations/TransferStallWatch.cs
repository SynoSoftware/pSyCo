namespace Syno.Files;

/// <summary>Tracks progress during each admitted dispatch of a transfer turn.</summary>
/// <remarks>The walk's steps and each worker's copy open their own scope. The watch stays armed while
/// any scope is open, and sets the turn aside when none of them has made progress for the inactivity time.</remarks>
internal sealed class TransferStallWatch : IDisposable
{
    private static readonly TimeSpan Inactivity = TimeSpan.FromSeconds(3);
    private readonly Lock _gate = new();
    private readonly OperationWork _work;
    private readonly TimeProvider _clock;
    private readonly ITimer _timer;
    private readonly Operation<TransferProgress, TransferReport>? _progress;
    private readonly Action<TransferLocations>? _onStalled;
    // The locations of the scope that began last; null when no scope is open.
    private TransferLocations? _locations;
    private int _scopes;
    private long _lastProgress;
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
        Progressed = MarkProgress;
    }

    internal Action Progressed { get; }

    /// <summary>Publishes the file as the current file. Its ready bytes count as in flight until the walk settles it.</summary>
    internal CopyFile BeginCopy(string source)
    {
        var file = new CopyFile(this, new TransferFileProgress(source));
        _progress?.Update(file, static (progress, file) => progress with { CurrentCopy = file, CurrentFile = file.Progress });
        return file;
    }

    internal Scope Begin(TransferLocations locations)
    {
        lock (_gate)
        {
            _scopes++;
            _locations = locations;
            Volatile.Write(ref _lastProgress, _clock.GetTimestamp());
            if (!_armed)
                Arm(Inactivity);
        }
        return new Scope(this);
    }

    /// <summary>Watches again after a pause in the middle of a file.</summary>
    internal void Resume()
    {
        lock (_gate)
        {
            MarkProgress();
            if (_locations is not null && !_armed)
                Arm(Inactivity);
        }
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
        {
            if (--_scopes == 0)
                _locations = null;
        }
    }

    public void Dispose()
    {
        lock (_gate)
            _timer.Dispose();
    }

    private readonly record struct CopyChange(CopyFile File, ulong Ready, ulong Taken, ulong Written);
    private readonly record struct VerifyChange(CopyFile File, ulong Added);

    /// <summary>The progress of one file's copy; several copies can run at once.</summary>
    internal sealed class CopyFile
    {
        private readonly TransferStallWatch _watch;
        private ulong _written;

        internal CopyFile(TransferStallWatch watch, TransferFileProgress progress)
        {
            _watch = watch;
            Progress = progress;
            Transferred = Report;
        }

        /// <remarks>Written by the thread that runs the copy; read by the walk once the copy has returned.</remarks>
        internal TransferFileProgress Progress { get; private set; }
        internal Action<CopyBytes> Transferred { get; }

        /// <summary>Publishes the bytes of the copy read back so far; the file then shows as verifying.</summary>
        internal void ReportVerified(ulong bytes)
        {
            _watch.MarkProgress();
            var previous = Progress;
            var before = previous.BytesVerified ?? 0;
            if (previous.BytesVerified is not null && bytes <= before)
                return;
            Progress = previous with { BytesVerified = bytes };
            _watch._progress?.Update(new VerifyChange(this, bytes - before), static (progress, change) => progress with
            {
                BytesVerified = progress.BytesVerified + change.Added,
                CurrentFile = ReferenceEquals(progress.CurrentCopy, change.File) ? change.File.Progress : progress.CurrentFile
            });
        }

        /// <summary>Clears the current file if it is this one. The walk settles its bytes later, in walk order.</summary>
        internal void End() => _watch._progress?.Update(this, static (progress, file) =>
            ReferenceEquals(progress.CurrentCopy, file) ? progress with { CurrentCopy = null, CurrentFile = null } : progress);

        /// <summary>Takes back the bytes that were ready, because another attempt does the file from its start.</summary>
        internal void Withdraw() => _watch._progress?.Update(this, static (progress, file) =>
        {
            var left = progress with
            {
                BytesInFlight = progress.BytesInFlight - Math.Min(progress.BytesInFlight, file.Progress.BytesReady),
                BytesTaken = progress.BytesTaken - Math.Min(progress.BytesTaken, file.Progress.BytesTaken)
            };
            return ReferenceEquals(progress.CurrentCopy, file) ? left with { CurrentCopy = null, CurrentFile = null } : left;
        });

        private void Report(CopyBytes bytes)
        {
            // The copy reports cumulative writes on the thread that runs it.
            if (bytes.Written < _written)
                return;
            var added = bytes.Written - _written;
            _written = bytes.Written;
            if (added != 0)
                _watch.MarkProgress();
            var previous = Progress;
            var ready = Math.Max(bytes.Reused + bytes.Written, previous.BytesReady);
            Progress = previous with { BytesReady = ready, TotalBytes = bytes.Total };
            if (Progress == previous && added == 0)
                return;
            _watch._progress?.Update(new CopyChange(this, ready - previous.BytesReady, Progress.BytesTaken - previous.BytesTaken, added), static (progress, change) =>
                progress with
                {
                    BytesTransferred = progress.BytesTransferred + change.Written,
                    BytesInFlight = progress.BytesInFlight + change.Ready,
                    BytesTaken = progress.BytesTaken + change.Taken,
                    CurrentFile = ReferenceEquals(progress.CurrentCopy, change.File) ? change.File.Progress : progress.CurrentFile
                });
        }
    }

    internal readonly struct Scope(TransferStallWatch watch) : IDisposable
    {
        public void Dispose() => watch.End();
    }
}
