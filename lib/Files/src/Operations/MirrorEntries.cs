using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

namespace Syno.Files;

/// <summary>Retains the entries from one Mirror walk for sequential recheck.</summary>
internal sealed class MirrorEntries : IDisposable
{
    private const int FileNotFound = 2;
    private const int MaxPathLength = 32_767;
    private readonly FileStream _stream;
    private readonly BinaryWriter _writer;
    private readonly BinaryReader _reader;

    private MirrorEntries(FileStream stream)
    {
        _stream = stream;
        _writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);
        _reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);
    }

    internal static MirrorEntries Create()
    {
        var folder = Path.GetTempPath();
        using var parent = Open(EntryHandle.OpenParent(folder));
        var name = Path.GetRandomFileName();
        var stream = new FileStream(Path.Join(folder, name), FileMode.CreateNew, FileAccess.ReadWrite,
            FileShare.Delete, bufferSize: 64 * 1024, options: FileOptions.DeleteOnClose | FileOptions.SequentialScan);
        try
        {
            Unlink(parent, name, stream);
            return new MirrorEntries(stream);
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    private static void Unlink(EntryHandle parent, string name, FileStream stream)
    {
        // Close the delete handle before either tree can include the scratch file in its review.
        using (var unlink = Open(parent.OpenChild(name, EntryAccess.Delete)))
        {
            ThrowIfFailed(EntryHandle.ReadBorrowedIdentity(stream.SafeFileHandle.DangerousGetHandle(), out var created));
            ThrowIfFailed(unlink.ReadIdentity(out var actual));
            if (actual != created)
                throw new IOException("The Mirror review scratch file changed before it could be unlinked.");
            ThrowIfFailed(unlink.SetPosixDisposition());
        }

        var reopened = parent.OpenChild(name, EntryAccess.Inspect);
        if (reopened is EntryOpen.Failed { WindowsError: FileNotFound })
            return;
        if (reopened is EntryOpen.Opened stillNamed)
            stillNamed.Entry.Dispose();
        throw new IOException("The Mirror review scratch name is still accessible.");
    }

    internal void Append(MirrorEntry entry)
    {
        if (entry.RelativePath.Length is 0 or > MaxPathLength)
            throw new InvalidDataException("The reviewed path is too long.");
        _writer.Write(entry.RelativePath.Length);
        _writer.Write(MemoryMarshal.AsBytes(entry.RelativePath.AsSpan()));
        _writer.Write(entry.Identity.HasValue);
        if (entry.Identity is { } identity)
        {
            _writer.Write(identity.Volume);
            _writer.Write(identity.Low);
            _writer.Write(identity.High);
        }
        _writer.Write((int)entry.Tag.Attributes);
        _writer.Write(entry.Tag.Tag);
        if (!entry.Tag.IsDirectory)
        {
            _writer.Write(entry.Size!.Value);
            _writer.Write(entry.Modified!.Value.UtcTicks);
        }
    }

    internal void Complete() => _stream.Flush();

    internal IEnumerable<MirrorEntry> Read()
    {
        _stream.Position = 0;
        var end = _stream.Length;
        while (_stream.Position < end)
        {
            var length = _reader.ReadInt32();
            if (length is <= 0 or > MaxPathLength)
                throw new InvalidDataException("Invalid path length in the Mirror review.");
            var path = string.Create(length, _stream, static (characters, stream) =>
                stream.ReadExactly(MemoryMarshal.AsBytes(characters)));
            var identity = _reader.ReadBoolean()
                ? new EntryIdentity(_reader.ReadUInt64(), _reader.ReadUInt64(), _reader.ReadUInt64()) : (EntryIdentity?)null;
            var tag = new EntryTag((FileAttributes)_reader.ReadInt32(), _reader.ReadUInt32());
            yield return tag.IsDirectory ? new(path, identity, tag, null, null)
                : new(path, identity, tag, _reader.ReadInt64(), new DateTimeOffset(_reader.ReadInt64(), TimeSpan.Zero));
        }
    }

    private static EntryHandle Open(EntryOpen opened) => opened is EntryOpen.Opened entry ? entry.Entry
        : throw StorageError(((EntryOpen.Failed)opened).WindowsError);

    private static void ThrowIfFailed(int windowsError)
    {
        if (windowsError != 0)
            throw StorageError(windowsError);
    }

    private static IOException StorageError(int windowsError)
    {
        var error = new Win32Exception(windowsError);
        return new IOException(error.Message, error);
    }

    public void Dispose() => _stream.Dispose();
}
