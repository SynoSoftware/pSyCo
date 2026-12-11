using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace Syno.Files;

/// <summary>Owns the open file and byte cache for one Viewer document.</summary>
[SupportedOSPlatform("windows")]
public sealed partial class ViewerFile : IAsyncDisposable
{
    public const int BlockSize = 64 * 1024;
    public const int MaxReadSize = 1024 * 1024;
    private const int CacheBlocks = 16;

    private readonly SafeFileHandle _handle;
    private readonly LinkedList<Block> _cache = [];
    private readonly SemaphoreSlim _reads = new(1, 1);
    private readonly CancellationTokenSource _close = new();
    private readonly object _lifetime = new();
    private Task? _disposal;
    private long _length;

    private ViewerFile(string path, SafeFileHandle handle, long length)
    {
        Path = path;
        _handle = handle;
        _length = length;
    }

    public string Path { get; }

    /// <summary>The length at open, reduced if a later read finds an earlier end.</summary>
    public long Length => Volatile.Read(ref _length);

    public ViewerFormat Format { get; private set; }

    internal EntryIdentity? ReadIdentity() => EntryHandle.ReadIdentity(_handle, out var identity) == 0 ? identity : null;

    /// <summary>Opens a file by its absolute Windows path and shares writes, renames, and deletion.</summary>
    /// <remarks>Returns after reading the first block. The caller owns the new file on success.</remarks>
    public static Task<ViewerFile> OpenAsync(string path, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(path);
        return Task.Run(() => OpenCoreAsync(path, cancellationToken), cancellationToken);
    }

    private static async Task<ViewerFile> OpenCoreAsync(string path, CancellationToken token)
    {
        var native = WindowsPath.Extend(path) ?? throw new ArgumentException("A Viewer requires an absolute file path.", nameof(path));
        var handle = File.OpenHandle(native, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete, FileOptions.Asynchronous | FileOptions.RandomAccess);
        try
        {
            token.ThrowIfCancellationRequested();
            var file = new ViewerFile(path, handle, RandomAccess.GetLength(handle));
            if (file._length != 0)
            {
                var first = await file.GetBlockAsync(0, token).ConfigureAwait(false);
                file.Format = ViewerFormat.Detect(first.Bytes.AsSpan(0, first.Count));
            }
            else
                file.Format = ViewerFormat.Detect([]);
            token.ThrowIfCancellationRequested();
            return file;
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    /// <summary>Reads up to one MiB into caller-owned memory at a byte offset.</summary>
    /// <remarks>Only the returned prefix is valid. The caller keeps the memory until the read completes.</remarks>
    public Task<int> ReadAsync(long offset, Memory<byte> destination, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        if (destination.Length > MaxReadSize)
            throw new ArgumentOutOfRangeException(nameof(destination));
        return Task.Run(() => ReadCoreAsync(offset, destination, cancellationToken), cancellationToken);
    }

    private CancellationTokenSource BeginRead(CancellationToken token)
    {
        lock (_lifetime)
        {
            ObjectDisposedException.ThrowIf(_disposal is not null, this);
            return CancellationTokenSource.CreateLinkedTokenSource(token, _close.Token);
        }
    }

    private async Task<int> ReadCoreAsync(long offset, Memory<byte> destination, CancellationToken token)
    {
        using var request = BeginRead(token);
        return await ReadBlocksAsync(offset, destination, request.Token).ConfigureAwait(false);
    }

    internal async Task<int> ReadScanAsync(long offset, Memory<byte> destination, CancellationToken token)
    {
        using var request = BeginRead(token);
        await _reads.WaitAsync(request.Token).ConfigureAwait(false);
        try
        {
            var count = (int)Math.Clamp(_length - offset, 0, destination.Length);
            var read = await ReadHandleAsync(offset, destination[..count], request.Token).ConfigureAwait(false);
            request.Token.ThrowIfCancellationRequested();
            return read;
        }
        finally
        {
            _reads.Release();
        }
    }

    private async Task<int> ReadBlocksAsync(long offset, Memory<byte> destination, CancellationToken token)
    {
        await _reads.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var copied = 0;
            while (copied < destination.Length && offset < _length)
            {
                var withinBlock = (int)(offset % BlockSize);
                var block = await GetBlockAsync(offset - withinBlock, token).ConfigureAwait(false);
                var count = (int)Math.Min(_length - offset, Math.Min(block.Count - withinBlock, destination.Length - copied));
                if (count <= 0)
                    break;
                block.Bytes.AsMemory(withinBlock, count).CopyTo(destination[copied..]);
                offset += count;
                copied += count;
            }
            token.ThrowIfCancellationRequested();
            return copied;
        }
        finally
        {
            _reads.Release();
        }
    }

    private async ValueTask<Block> GetBlockAsync(long offset, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        for (var entry = _cache.First; entry is not null; entry = entry.Next)
        {
            if (entry.Value.Offset != offset)
                continue;
            _cache.Remove(entry);
            _cache.AddFirst(entry);
            return entry.Value;
        }

        var expected = (int)Math.Min(BlockSize, _length - offset);
        var slot = _cache.Count == CacheBlocks ? _cache.Last : null;
        var bytes = slot?.Value.Bytes;
        if (slot is not null)
            _cache.Remove(slot);
        if (bytes is null || bytes.Length < expected)
            bytes = new byte[expected];
        var read = await ReadHandleAsync(offset, bytes.AsMemory(0, expected), token).ConfigureAwait(false);
        var block = new Block(offset, bytes, read);
        slot ??= new(block);
        slot.Value = block;
        _cache.AddFirst(slot);
        return block;
    }

    private async ValueTask<int> ReadHandleAsync(long offset, Memory<byte> bytes, CancellationToken token)
    {
        var read = 0;
        while (read < bytes.Length)
        {
            var count = await RandomAccess.ReadAsync(_handle, bytes[read..], offset + read, token)
                .ConfigureAwait(false);
            if (count == 0)
            {
                // A seek past a truncated end does not reveal the new length.
                var end = read == 0 && offset != 0 ? Math.Min(offset, RandomAccess.GetLength(_handle)) : offset + read;
                Volatile.Write(ref _length, end);
                break;
            }
            read += count;
        }
        return read;
    }

    /// <summary>Cancels all reads and completes when the file handle has closed.</summary>
    public ValueTask DisposeAsync()
    {
        lock (_lifetime)
            return new(_disposal ??= Task.Run(CloseAsync));
    }

    private async Task CloseAsync()
    {
        await _close.CancelAsync().ConfigureAwait(false);
        await _reads.WaitAsync().ConfigureAwait(false);
        try
        {
            _handle.Dispose();
            _cache.Clear();
        }
        finally
        {
            _reads.Release();
            _close.Dispose();
        }
    }

    private readonly record struct Block(long Offset, byte[] Bytes, int Count);
}
