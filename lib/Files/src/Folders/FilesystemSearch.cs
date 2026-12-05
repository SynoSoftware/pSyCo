using System.ComponentModel;
using System.Runtime.Versioning;
using Syno.Index;

namespace Syno.Files;

public sealed record FilesystemSearchPage(
    ulong Offset, IReadOnlyList<SearchRow> Rows, ulong Visited, bool HasMore,
    bool ScopeReadable, FolderReadFailure? FirstFailure, ulong UnfollowedLinks);

/// <summary>Owns a forward search of one chosen folder in filesystem enumeration order.</summary>
[SupportedOSPlatform("windows")]
public sealed class FilesystemSearch : IAsyncDisposable
{
    private const int EntriesPerPage = 4096;
    private readonly string _scope;
    private readonly bool _directChildren;
    private readonly FilesystemQuery _query;
    private readonly int _pageSize;
    private readonly SearchFields _fields;
    private readonly Stack<Frame> _open = [];
    private readonly List<SearchRow> _pending = [];
    private readonly SemaphoreSlim _reads = new(1, 1);
    private readonly CancellationTokenSource _close = new();
    private readonly object _lifetime = new();
    private Task? _disposal;
    private bool _started;
    private bool _scopeReadable;
    private ulong _visited;
    private ulong _delivered;
    private ulong _unfollowedLinks;
    private FolderReadFailure? _firstFailure;
    private string? _nextFolder;
    private Guid? _volume;

    internal FilesystemSearch(string scope, bool directChildren, FilesystemQuery query, int pageSize, SearchFields fields)
    {
        _scope = scope;
        _directChildren = directChildren;
        _query = query;
        _pageSize = pageSize;
        _fields = fields;
    }

    /// <summary>Requested metadata that the disk walk cannot provide.</summary>
    public SearchFields UnavailableFields => _fields & (SearchFields.Counts | SearchFields.Writes);

    /// <summary>Continues the walk until a batch of results or progress is available.</summary>
    public Task<FilesystemSearchPage> ReadNextAsync(CancellationToken cancellationToken = default) => Task.Run(async () =>
    {
        await _reads.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            CancellationTokenSource request;
            lock (_lifetime)
            {
                ObjectDisposedException.ThrowIf(_disposal is not null, this);
                request = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _close.Token);
            }
            using (request)
                return ReadNext(request.Token);
        }
        finally
        {
            _reads.Release();
        }
    }, cancellationToken);

    private FilesystemSearchPage ReadNext(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!_started)
        {
            _started = true;
            var root = EntryHandle.OpenParent(_scope, EntryAccess.List);
            if (root is EntryOpen.Opened opened)
            {
                _volume = opened.Entry.ReadVolumeGuid();
                _open.Push(new Frame(_scope, opened.Entry, _volume));
            }
            else
            {
                _firstFailure = new(_scope, new Win32Exception(((EntryOpen.Failed)root).WindowsError));
            }
        }

        var startedAt = _visited;
        var includeSize = (_fields & SearchFields.Size) != 0;
        var includeModified = (_fields & SearchFields.DateModified) != 0;
        var includeCreated = (_fields & SearchFields.DateCreated) != 0;
        var includeAttributes = (_fields & SearchFields.Attributes) != 0;
        while (_pending.Count < _pageSize && _visited - startedAt < EntriesPerPage && _open.TryPeek(out var parent))
        {
            token.ThrowIfCancellationRequested();
            if (_nextFolder is { } name)
            {
                _nextFolder = null;
                OpenChild(parent, name);
                continue;
            }

            if (!ReadEntry(parent))
            {
                _open.Pop().Dispose();
                continue;
            }
            _visited++;
            var entry = parent.Scan.Current;
            if (entry.IsDirectory && !_directChildren)
            {
                if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
                    _unfollowedLinks++;
                else
                    _nextFolder = entry.Name;
            }

            var size = !entry.IsDirectory && entry.Size is >= 0 ? (ulong?)entry.Size : null;
            var modified = _query.ReadsModified ? entry.Modified?.ToFileTime() : null;
            var created = _query.ReadsCreated ? EntryHandle.LastWriteTime(parent.Scan.CreatedFileTime) : null;
            if (!_query.Matches(parent.Path, entry.Name, entry.Attributes, size, modified, created?.ToFileTime()))
                continue;

            IndexedIdentity? identity = entry.Identity is { } id ? new(id.Volume, id.FileId) : null;
            if (includeCreated && !_query.ReadsCreated)
                created = EntryHandle.LastWriteTime(parent.Scan.CreatedFileTime);
            _pending.Add(new SearchRow(Path.Join(parent.Path, entry.Name), entry.IsDirectory, includeSize ? size : null,
                includeModified ? entry.Modified : null, includeAttributes ? entry.Attributes : null, identity)
            {
                Details = includeCreated && created.HasValue ? new(created, null, null, null) : null
            });
        }

        token.ThrowIfCancellationRequested();
        var page = new FilesystemSearchPage(_delivered, Array.AsReadOnly(_pending.ToArray()), _visited, _open.Count != 0,
            _scopeReadable, _firstFailure, _unfollowedLinks);
        _delivered += (ulong)_pending.Count;
        _pending.Clear();
        return page;
    }

    private bool ReadEntry(Frame parent)
    {
        try
        {
            var hasEntry = parent.Scan.MoveNext();
            if (_open.Count == 1)
                _scopeReadable = true;
            return hasEntry;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or Win32Exception)
        {
            _firstFailure ??= new(parent.Path, error);
            return false;
        }
    }

    private void OpenChild(Frame parent, string name)
    {
        var path = Path.Join(parent.Path, name);
        var result = parent.Handle.OpenChild(name, EntryAccess.List);
        if (result is EntryOpen.Failed failed)
        {
            _firstFailure ??= new(path, new Win32Exception(failed.WindowsError));
            return;
        }
        var handle = ((EntryOpen.Opened)result).Entry;
        var error = handle.ReadAttributes(out var attributes);
        if (error == 0 && (attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == FileAttributes.Directory)
        {
            _open.Push(new Frame(path, handle, _volume));
            return;
        }

        handle.Dispose();
        if (error == 0 && (attributes & FileAttributes.ReparsePoint) != 0)
            _unfollowedLinks++;
        else
            _firstFailure ??= new(path, error != 0 ? new Win32Exception(error) :
                new IOException("The folder changed while search was reading it."));
    }

    public ValueTask DisposeAsync()
    {
        lock (_lifetime)
            return new ValueTask(_disposal ??= CloseAsync());
    }

    private async Task CloseAsync()
    {
        await _close.CancelAsync().ConfigureAwait(false);
        await _reads.WaitAsync().ConfigureAwait(false);
        try
        {
            while (_open.TryPop(out var frame))
                frame.Dispose();
            _pending.Clear();
            _close.Dispose();
        }
        finally
        {
            _reads.Release();
        }
    }

    private sealed class Frame(string path, EntryHandle handle, Guid? volume) : IDisposable
    {
        internal string Path { get; } = path;
        internal EntryHandle Handle { get; } = handle;
        internal DirectoryScan Scan { get; } = new(handle, volume);

        public void Dispose()
        {
            Scan.Dispose();
            Handle.Dispose();
        }
    }
}
