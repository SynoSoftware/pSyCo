using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Syno.Index;

internal readonly record struct ResultParent(uint Id, string Name, Guid? Volume);

internal sealed class ResultParents(bool streaming) : IDisposable
{
    internal const int MemoryLimit = 32_768;
    private const int CharacterLimit = 2 * 1024 * 1024;
    private readonly List<ResultParent> _first = [];
    private int _characters;
    private Spool? _spool;

    internal void Add(ResultParent parent)
    {
        if (_spool is null && _first.Count < MemoryLimit && (!streaming || parent.Name.Length <= CharacterLimit - _characters))
        {
            _first.Add(parent);
            _characters += parent.Name.Length;
        }
        else if (streaming)
            (_spool ??= new Spool()).Add(parent);
        else
            throw new InvalidDataException("An index reply describes too many folders.");
    }

    internal ResultParent this[uint id] => id < (uint)_first.Count ? _first[(int)id] :
        (_spool ?? throw new InvalidDataException("The index referred to an unsent folder.")).Read(id - (uint)_first.Count);

    public void Dispose() => _spool?.Dispose();

    // The daemon can refer back to any folder it sent, even across millions of rows.
    private sealed class Spool : IDisposable
    {
        private const int RecentCount = 4096;
        private const int HeaderLength = sizeof(uint) + sizeof(int) + 16;
        private readonly FileStream _offsets;
        private readonly FileStream _names;
        private readonly SafeFileHandle _offsetHandle;
        private readonly SafeFileHandle _nameHandle;
        private readonly ResultParent[] _recent = new ResultParent[RecentCount];
        private uint _count;
        private uint _flushed;
        private long _end;

        internal Spool()
        {
            _offsets = OpenTemporary();
            try
            {
                _names = OpenTemporary();
            }
            catch
            {
                _offsets.Dispose();
                throw;
            }
            _offsetHandle = _offsets.SafeFileHandle;
            _nameHandle = _names.SafeFileHandle;
        }

        internal void Add(ResultParent parent)
        {
            var name = MemoryMarshal.AsBytes(parent.Name.AsSpan());
            Span<byte> offset = stackalloc byte[sizeof(long)];
            BinaryPrimitives.WriteInt64LittleEndian(offset, _end);
            _offsets.Write(offset);
            Span<byte> header = stackalloc byte[HeaderLength];
            BinaryPrimitives.WriteUInt32LittleEndian(header, parent.Id);
            BinaryPrimitives.WriteInt32LittleEndian(header[sizeof(uint)..], name.Length);
            (parent.Volume ?? Guid.Empty).TryWriteBytes(header[^16..]);
            _names.Write(header);
            _names.Write(name);
            _end += header.Length + name.Length;
            _recent[_count % RecentCount] = parent;
            _count++;
        }

        internal ResultParent Read(uint id)
        {
            if (id >= _count)
                throw new InvalidDataException("The index referred to an unsent folder.");
            if (_count - id <= RecentCount)
                return _recent[id % RecentCount];
            if (id >= _flushed)
            {
                _offsets.Flush();
                _names.Flush();
                _flushed = _count;
            }

            Span<byte> offset = stackalloc byte[sizeof(long)];
            ReadExactly(_offsetHandle, offset, (long)id * sizeof(long));
            var at = BinaryPrimitives.ReadInt64LittleEndian(offset);
            Span<byte> header = stackalloc byte[HeaderLength];
            ReadExactly(_nameHandle, header, at);
            var parent = BinaryPrimitives.ReadUInt32LittleEndian(header);
            var length = BinaryPrimitives.ReadInt32LittleEndian(header[sizeof(uint)..]);
            var volume = new Guid(header[^16..]);
            if (length < 0 || length > 65_536 || (length & 1) != 0)
                throw new IOException("The export's folder table contains a damaged record.");
            var buffer = ArrayPool<byte>.Shared.Rent(length);
            try
            {
                var bytes = buffer.AsSpan(0, length);
                ReadExactly(_nameHandle, bytes, at + HeaderLength);
                return new ResultParent(parent, new string(MemoryMarshal.Cast<byte, char>(bytes)), volume == Guid.Empty ? null : volume);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }

        private static void ReadExactly(SafeFileHandle handle, Span<byte> target, long offset)
        {
            while (!target.IsEmpty)
            {
                var read = RandomAccess.Read(handle, target, offset);
                if (read == 0)
                    throw new IOException("The export's folder table ended inside a record.");
                target = target[read..];
                offset += read;
            }
        }

        private static FileStream OpenTemporary() => new(Path.Join(Path.GetTempPath(), Path.GetRandomFileName()),
            FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read, 65_536,
            FileOptions.SequentialScan | FileOptions.DeleteOnClose);

        public void Dispose()
        {
            try { _names.Dispose(); }
            finally { _offsets.Dispose(); }
        }
    }
}
