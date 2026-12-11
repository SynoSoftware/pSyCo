namespace Syno.Files;

internal sealed class FolderWatch : IAsyncDisposable
{
    private const int RemovedLimit = 4096;
    private readonly Lock _gate = new();
    private readonly TaskCompletionSource<FolderChange> _change = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly HashSet<string> _removed = new(StringComparer.Ordinal);
    private FileSystemWatcher? _watcher;
    private Task? _closing;

    /// <param name="file">Watches only this file in the folder, such as an open archive. Its rows are not the folder's,
    /// so a change to it marks no row as gone.</param>
    public bool Start(string folder, string? file = null)
    {
        try
        {
            _watcher = new FileSystemWatcher(folder, file ?? "*")
            {
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName |
                    NotifyFilters.Attributes | NotifyFilters.Size | NotifyFilters.LastWrite
            };
            _watcher.Deleted += (_, args) => OnChange(file is null ? args.Name : null);
            _watcher.Renamed += (_, args) => OnChange(file is null ? args.OldName : null);
            _watcher.Created += (_, _) => OnChange();
            _watcher.Changed += (_, _) => OnChange();
            _watcher.Error += (_, args) => ReportFailure(args.GetException());
            _watcher.EnableRaisingEvents = true;
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            Interlocked.Exchange(ref _watcher, null)?.Dispose();
            ReportFailure(error);
            return false;
        }
    }

    public void BeginTrackingRows()
    {
        lock (_gate)
            _removed.Clear();
    }

    public void ReportFailure(Exception error) => _change.TrySetResult(new FolderChange(error));
    public void ReportChange() => _change.TrySetResult(default);

    public Task<FolderChange> WaitForChangeAsync(CancellationToken cancellationToken) =>
        _change.Task.WaitAsync(cancellationToken);

    public FolderRow[] ReadRows(List<FolderEntry> entries, int offset, int length)
    {
        var rows = new FolderRow[length];
        lock (_gate)
        {
            for (var index = 0; index < length; index++)
            {
                var entry = entries[offset + index];
                rows[index] = new FolderRow(entry, _removed.Contains(entry.Name));
            }
        }
        return rows;
    }

    private void OnChange(string? removed = null)
    {
        if (removed is not null)
        {
            lock (_gate)
            {
                if (_removed.Count < RemovedLimit)
                    _removed.Add(removed);
            }
        }
        ReportChange();
    }

    public ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            if (_closing is null)
            {
                _change.TrySetCanceled();
                _closing = _watcher is { } watcher ? Task.Run(watcher.Dispose) : Task.CompletedTask;
                _watcher = null;
            }
            return new ValueTask(_closing);
        }
    }
}
