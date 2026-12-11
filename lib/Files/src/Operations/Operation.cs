using System.Collections.Immutable;

namespace Syno.Files;

public readonly record struct OperationSnapshot<TProgress>(TProgress Progress, bool Ended);

/// <summary>The selected entries of one folder.</summary>
public sealed record SourceFolder(FolderReference Folder, ImmutableArray<FolderEntry> Entries)
{
    /// <summary>The deepest folder that holds every one of <paramref name="folders"/>: the folder itself when there is
    /// one, and the first of them when they share no folder, as folders on two drives do.</summary>
    public static string CommonFolder(IEnumerable<string> folders)
    {
        string[] paths = [.. folders];
        if (paths.Length < 2)
            return paths.Length == 1 ? paths[0] : string.Empty;

        string? common = Path.TrimEndingDirectorySeparator(paths[0]);
        foreach (var folder in paths.AsSpan(1))
        {
            var path = Path.TrimEndingDirectorySeparator(folder);
            while (common is not null && !IsAtOrBelow(common, path))
                common = Path.GetDirectoryName(common);
            if (common is null)
                return paths[0];
        }
        return common;
    }

    /// <summary>True when <paramref name="path"/> is <paramref name="folder"/> or lies below it, by the text alone.</summary>
    internal static bool IsAtOrBelow(string folder, string path) => path.StartsWith(folder, StringComparison.OrdinalIgnoreCase) &&
        (path.Length == folder.Length || path[folder.Length] == '\\' || folder.EndsWith('\\'));
}

/// <summary>The source entries reserved for removal by an accepted Move or Delete, by the folder that holds them.</summary>
public sealed record TakenEntries(ImmutableArray<SourceFolder> Folders);

/// <summary>Observes and stops one accepted file operation.</summary>
public class Operation<TProgress, TReport> where TProgress : struct
{
    private readonly Lock _gate = new();
    private readonly CancellationTokenSource _stop;
    private OperationSnapshot<TProgress> _snapshot;
    private TaskCompletionSource? _changed;
    private TaskCompletionSource? _ended;
    private Task? _stopRequest;
    private Task<TakenEntries?>? _taken;
    private volatile bool _hasRecoveryRecord;

    internal Operation(Func<Operation<TProgress, TReport>, CancellationToken, Task<TReport>> run,
        CancellationToken cancellationToken = default, CancellationToken laneToken = default)
    {
        _stop = laneToken.CanBeCanceled ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, laneToken)
            : CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Completion = Task.Run(async () =>
        {
            try
            {
                return await run(this, _stop.Token).ConfigureAwait(false);
            }
            finally
            {
                Task? stopping;
                lock (_gate)
                {
                    _snapshot = _snapshot with { Ended = true };
                    _ended?.TrySetResult();
                    _ended = null;
                    Signal();
                    stopping = _stopRequest;
                }
                try
                {
                    if (stopping is not null)
                        await stopping.ConfigureAwait(false);
                }
                finally
                {
                    _stop.Dispose();
                }
            }
        });
    }

    public OperationId Id { get; } = OperationId.Create();
    public Task<TReport> Completion { get; }

    internal Task<TakenEntries?>? Taken { init => _taken = value; }

    /// <summary>Transfers the captured entries to the single observer that publishes them.</summary>
    /// <remarks>For a continued operation, the entries become available as the saved scope is restored.</remarks>
    public Task<TakenEntries?> DetachTakenAsync() =>
        Interlocked.Exchange(ref _taken, null) ?? Task.FromResult<TakenEntries?>(null);

    internal bool IsStopping => _stop.IsCancellationRequested;
    internal bool HasRecoveryRecord => _hasRecoveryRecord;

    internal void SetRecoveryRecord(bool exists) => _hasRecoveryRecord = exists;

    /// <remarks>Returns after issuing Stop. Observe <see cref="Completion"/> for the final report.</remarks>
    public Task StopAsync() => Task.Run(() =>
    {
        lock (_gate)
        {
            if (_snapshot.Ended)
                return Task.CompletedTask;
            return _stopRequest ??= _stop.CancelAsync();
        }
    });

    public OperationSnapshot<TProgress> ReadProgress()
    {
        lock (_gate)
            return _snapshot;
    }

    /// <remarks>Cancel the wait to stop observing. Call <see cref="StopAsync"/> to stop work.</remarks>
    public Task WaitForProgressAsync(OperationSnapshot<TProgress> observed, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            if (_snapshot.Ended || _snapshot != observed)
                return Task.CompletedTask;

            _changed ??= new(TaskCreationOptions.RunContinuationsAsynchronously);
            return _changed.Task.WaitAsync(cancellationToken);
        }
    }

    internal void Update<TChange>(TChange change, Func<TProgress, TChange, TProgress> apply)
    {
        lock (_gate)
        {
            if (_snapshot.Ended)
                return;
            _snapshot = _snapshot with { Progress = apply(_snapshot.Progress, change) };
            Signal();
        }
    }

    internal void UpdateInBackground<TChange>(Func<CancellationToken, Task<TChange?>> read,
        Func<TProgress, TChange, TProgress> apply, CancellationToken cancellationToken) where TChange : struct
    {
        var ended = WhenEnded();
        _ = Task.Run(async () =>
        {
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            try
            {
                if (ended.IsCompleted)
                    return;
                var pending = read(stop.Token);
                if (await Task.WhenAny(pending, ended).ConfigureAwait(false) == ended)
                    await stop.CancelAsync().ConfigureAwait(false);
                if (await pending.ConfigureAwait(false) is { } change && !stop.IsCancellationRequested)
                    Update(change, apply);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
            }
        });
    }

    private Task WhenEnded()
    {
        lock (_gate)
            return _snapshot.Ended ? Task.CompletedTask : (_ended ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
    }

    private void Signal()
    {
        _changed?.TrySetResult();
        _changed = null;
    }
}
