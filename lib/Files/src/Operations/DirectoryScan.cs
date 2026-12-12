using System.Buffers;
using System.Buffers.Binary;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Syno.Files;

/// <summary>Streams children from one borrowed directory handle, with one enumeration cursor.</summary>
[SupportedOSPlatform("windows")]
internal sealed class DirectoryScan(EntryHandle directory, Guid? volume = null, DirectoryReadAhead? readAhead = null) : IDisposable
{
    internal const int BufferSize = 64 * 1024;
    private const int HeaderSize = 68;
    private const int IdentityHeaderSize = 88;
    private const int InvalidFunction = 1;
    private const int NoMoreFiles = 18;
    private const int NotSupported = 50;
    private const int InvalidParameter = 87;
    private const int InvalidLevel = 124;
    private byte[]? _buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
    private int _offset = -1;
    private int _currentOffset;
    private bool _finished;
    private bool _restart;
    private bool _readPage;
    private Guid? _volume = volume;

    internal EntryHandle Directory { get; } = directory;
    internal FolderEntry Current { get; private set; }
    internal EntryTag Tag { get; private set; }
    internal long CreatedFileTime =>
        BinaryPrimitives.ReadInt64LittleEndian(_buffer.AsSpan(_currentOffset + 8, sizeof(long)));

    internal bool MoveNext()
    {
        ObjectDisposedException.ThrowIf(_buffer is null, this);
        if (readAhead is not null)
            throw new InvalidOperationException("Use the asynchronous cursor when reading ahead.");
        while (!_finished)
        {
            if (ReadBuffered())
                return true;
            ReadPage();
        }
        return false;
    }

    internal async ValueTask<bool> MoveNextAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (readAhead is null)
            return MoveNext();

        var buffer = _buffer;
        ObjectDisposedException.ThrowIf(buffer is null, this);
        while (!_finished)
        {
            if (ReadBuffered())
                return true;
            if (readAhead.Pending(this) is { } pending)
            {
                var error = await pending.WaitAsync(token).ConfigureAwait(false);
                _buffer = buffer = readAhead.Take(buffer);
                AcceptPage(error);
            }
            else
                ReadPage();
        }
        return false;
    }

    internal void ReadAhead()
    {
        if (readAhead is not null && !_finished && !_restart && (_readPage || !_volume.HasValue))
            readAhead.Start(this, _volume.HasValue);
    }

    private void ReadPage()
    {
        // Windows does not report the byte count. Clear the unused tail before parsing the chain.
        var page = _buffer.AsSpan(0, BufferSize);
        page.Clear();
        var error = Directory.ReadDirectory(page, _restart, includeIdentity: _volume.HasValue);
        if (!_readPage && _volume.HasValue && error is InvalidFunction or NotSupported or InvalidParameter or InvalidLevel)
        {
            _volume = null;
            page.Clear();
            error = Directory.ReadDirectory(page, restart: true, includeIdentity: false);
        }
        AcceptPage(error);
    }

    private void AcceptPage(int error)
    {
        _restart = false;
        if (error == NoMoreFiles)
        {
            _finished = true;
            return;
        }
        if (error != 0)
            throw new Win32Exception(error);
        _readPage = true;
        _offset = 0;
    }

    private bool ReadBuffered()
    {
        var page = _buffer.AsSpan(0, BufferSize);
        while (_offset >= 0)
        {
            var offset = _offset;
            var row = page[_offset..];
            var header = _volume.HasValue ? IdentityHeaderSize : HeaderSize;
            var next = BinaryPrimitives.ReadUInt32LittleEndian(row);
            var nameBytes = BinaryPrimitives.ReadUInt32LittleEndian(row[60..]);
            if (nameBytes == 0 || (nameBytes & 1) != 0 || nameBytes > row.Length - header ||
                (next != 0 && ((next & 7) != 0 || next < header + nameBytes || next > row.Length - header)))
                throw new InvalidDataException("Windows returned an invalid directory record.");

            _offset = next == 0 ? -1 : _offset + (int)next;
            var name = MemoryMarshal.Cast<byte, char>(row.Slice(header, (int)nameBytes));
            if (name.SequenceEqual(".") || name.SequenceEqual(".."))
                continue;

            var attributes = (FileAttributes)BinaryPrimitives.ReadUInt32LittleEndian(row[56..]);
            var size = BinaryPrimitives.ReadInt64LittleEndian(row[40..]);
            var time = BinaryPrimitives.ReadInt64LittleEndian(row[24..]);
            // FileFullDirectoryInfo returns the reparse tag in EaSize.
            Tag = new EntryTag(attributes, (attributes & FileAttributes.ReparsePoint) == 0
                ? 0 : BinaryPrimitives.ReadUInt32LittleEndian(row[(_volume.HasValue ? 68 : 64)..]));
            FileIdentity? identity = null;
            if (_volume is Guid volumeId)
            {
                var fileId = BinaryPrimitives.ReadUInt128LittleEndian(row[72..]);
                if (fileId != 0)
                    identity = new FileIdentity(volumeId, fileId);
            }
            Current = new FolderEntry(new string(name), attributes, size >= 0 ? size : null,
                EntryHandle.LastWriteTime(time), identity, IsLink: Tag.IsNameSurrogate);
            _currentOffset = offset;
            return true;
        }

        return false;
    }

    internal void Restart()
    {
        if (readAhead?.Pending(this) is not null)
            throw new InvalidOperationException("A directory cannot restart while its next page is being read.");
        _offset = -1;
        _finished = false;
        _restart = true;
    }

    public void Dispose()
    {
        if (_buffer is not { } buffer)
            return;

        _buffer = null;
        readAhead?.Discard(this);
        ArrayPool<byte>.Shared.Return(buffer);
    }
}

/// <summary>Owns one extra directory page shared by all directory cursors in a transfer.</summary>
[SupportedOSPlatform("windows")]
internal sealed class DirectoryReadAhead : IDisposable
{
    private DirectoryScan? _owner;
    private Task<int>? _read;
    private byte[]? _buffer;

    internal void Start(DirectoryScan scan, bool includeIdentity)
    {
        if (_read is { } previous)
        {
            if (_owner is not null || !previous.IsCompleted)
                return;
            _ = previous.Exception;
        }

        var buffer = _buffer ??= ArrayPool<byte>.Shared.Rent(DirectoryScan.BufferSize);
        _read = scan.Directory.ReadDirectoryAheadAsync(buffer.AsMemory(0, DirectoryScan.BufferSize), includeIdentity);
        _owner = scan;
    }

    internal Task<int>? Pending(DirectoryScan scan) => ReferenceEquals(scan, _owner) ? _read : null;

    internal byte[] Take(byte[] previous)
    {
        var next = _buffer ?? throw new InvalidOperationException("No directory page is available.");
        _buffer = previous;
        _owner = null;
        _read = null;
        return next;
    }

    internal void Discard(DirectoryScan scan)
    {
        if (ReferenceEquals(scan, _owner))
            _owner = null;
    }

    public void Dispose()
    {
        var buffer = _buffer;
        var read = _read;
        _buffer = null;
        _owner = null;
        _read = null;
        if (buffer is null)
            return;
        if (read is null || read.IsCompleted)
        {
            _ = read?.Exception;
            ArrayPool<byte>.Shared.Return(buffer);
        }
        else
            _ = ReturnAsync(read, buffer);
    }

    private static async Task ReturnAsync(Task read, byte[] buffer)
    {
        try
        {
            await read.ConfigureAwait(false);
        }
        catch
        {
            // This page was discarded. It has no consumer left to receive the failure.
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }
}
