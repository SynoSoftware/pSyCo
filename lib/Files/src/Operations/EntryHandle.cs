using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;

namespace Syno.Files;

internal enum EntryAccess : uint
{
    Inspect = 0x00000080,
    Traverse = Inspect | 0x00000020,
    ReadData = Inspect | 0x00000001,
    ReadSecurity = Inspect | 0x00020000,
    Synchronize = 0x00100000,
    List = ReadData | Synchronize,
    Delete = Inspect | 0x00010000,
    DeleteWithAttributes = Delete | 0x00000100,
    ChangeAttributes = Inspect | 0x00000100,
    GenericWrite = 0x40000000
}

internal readonly record struct EntryIdentity(ulong Volume, ulong Low, ulong High)
{
    internal UInt128 FileId => new(High, Low);
}

internal enum VolumePath : uint { Dos = 0, Guid = 1, Nt = 2 }
/// <param name="Unbuffered">Reads past the Windows file cache. Buffers, offsets and lengths must then be sector-aligned.</param>
/// <param name="WriteThrough">A rename through the handle is on the disk when it returns.</param>
internal readonly record struct EntryOpenOptions(bool Follow = false, FileShare? Share = null, bool IgnoreCase = false,
    bool Unbuffered = false, bool WriteThrough = false);
internal readonly record struct DirectoryViewAccess(EntryAccess Rights, bool IgnoreCase = false);

internal abstract record EntryOpen
{
    private EntryOpen() { }

    internal sealed record Opened(EntryHandle Entry) : EntryOpen;
    internal sealed record Failed(int WindowsError) : EntryOpen;
}

internal sealed partial class EntryHandle : IDisposable
{
    private const FileShare ShareAll = FileShare.ReadWrite | FileShare.Delete;
    private const uint OpenExisting = 3;
    private const uint BackupSemantics = 0x02000000;
    private const uint OpenReparsePoint = 0x00200000;
    private const uint SynchronousIo = 0x00000020;
    private const uint NoIntermediateBuffering = 0x00000008;
    private const uint CaseInsensitive = 0x00000040;
    private const uint DontReparse = 0x00001000;
    private const uint CreateNew = 2;
    private const uint DirectoryFile = 0x00000001;
    private const uint NonDirectoryFile = 0x00000040;
    private const uint WriteThrough = 0x00000002;
    private const uint Delete = 0x00000001;
    private const uint PosixSemantics = 0x00000002;
    private const uint IgnoreReadOnly = 0x00000010;
    private const int InvalidFunction = 1;
    private const int InvalidData = 13;
    private const int NotSupported = 50;
    private const int InvalidParameter = 87;
    private const int InvalidName = 123;
    private const int NameTooLong = 206;
    private const int NotDirectory = 267;
    private static readonly long MaxFileTime = DateTime.MaxValue.ToFileTimeUtc();
    private readonly SafeFileHandle _handle;
    private volatile string? _folderPath;

    private EntryHandle(SafeFileHandle handle) => _handle = handle;

    /// <summary>Opens the chosen parent directory, resolving aliases at that boundary.</summary>
    internal static EntryOpen OpenParent(string path, EntryAccess access = EntryAccess.Inspect)
    {
        var native = WindowsPath.Extend(RealFolder.Find(path));
        if (native is null)
            return new EntryOpen.Failed(InvalidName);

        var handle = CreateFileW(native, (uint)access, (uint)ShareAll, 0, OpenExisting, BackupSemantics, 0);
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastPInvokeError();
            handle.Dispose();
            return new EntryOpen.Failed(error);
        }

        var entry = new EntryHandle(handle);
        var failure = entry.ReadAttributes(out var attributes);
        if (failure == 0 && (attributes & FileAttributes.Directory) != 0)
            return new EntryOpen.Opened(entry);

        entry.Dispose();
        return new EntryOpen.Failed(failure == 0 ? NotDirectory : failure);
    }

    internal EntryOpen OpenChild(string name, EntryAccess access, EntryOpenOptions options = default) =>
        OpenNamed(name, access, options, OpenPurpose.Existing);

    /// <param name="attributes">What the folder gets of these: read-only, hidden, system, archive and not indexed.</param>
    internal EntryOpen CreateChildDirectory(string name, bool ignoreCase, bool writeThrough, FileAttributes attributes = 0) =>
        OpenNamed(name, EntryAccess.Traverse, new(IgnoreCase: ignoreCase),
            writeThrough ? OpenPurpose.CreateDirectoryWriteThrough : OpenPurpose.CreateDirectory, attributes);

    internal EntryOpen CreateChildFile(string name, bool ignoreCase = false) => OpenNamed(name,
        EntryAccess.GenericWrite | EntryAccess.Delete | EntryAccess.List, new(Share: FileShare.None, IgnoreCase: ignoreCase),
        OpenPurpose.CreateFile);

    private EntryOpen OpenNamed(string name, EntryAccess access, EntryOpenOptions options, OpenPurpose purpose,
        FileAttributes created = 0)
    {
        if (!WindowsPath.IsLeaf(name))
            return new EntryOpen.Failed(InvalidName);
        if (name.Length > ushort.MaxValue / sizeof(char))
            return new EntryOpen.Failed(NameTooLong);

        return OpenRelative(name, access, options, purpose, created);
    }

    // An empty relative name reopens the same entry with the requested access.
    internal EntryOpen Reopen(EntryAccess access) => OpenRelative(string.Empty, access);

    private unsafe EntryOpen OpenRelative(string name, EntryAccess access, EntryOpenOptions open = default,
        OpenPurpose purpose = OpenPurpose.Existing, FileAttributes created = 0)
    {
        const FileAttributes settable = FileAttributes.ReadOnly | FileAttributes.Hidden | FileAttributes.System |
            FileAttributes.Archive | FileAttributes.NotContentIndexed;
        var create = purpose != OpenPurpose.Existing;
        var ownsHandle = false;
        try
        {
            _handle.DangerousAddRef(ref ownsHandle);
            fixed (char* text = name)
            {
                var bytes = (ushort)(name.Length * sizeof(char));
                var leaf = new UNICODE_STRING { Length = bytes, MaximumLength = bytes, Buffer = text };
                var attributes = new OBJECT_ATTRIBUTES
                {
                    Length = (uint)sizeof(OBJECT_ATTRIBUTES),
                    RootDirectory = _handle.DangerousGetHandle(),
                    ObjectName = &leaf,
                    Attributes = (open.IgnoreCase ? CaseInsensitive : 0) | (create ? DontReparse : 0)
                };
                IO_STATUS_BLOCK io = default;
                nint child = 0;
                uint options = open.Follow ? 0 : OpenReparsePoint;
                if ((access & EntryAccess.Synchronize) != 0)
                    options |= SynchronousIo;
                if (open.Unbuffered)
                    options |= NoIntermediateBuffering;
                if (open.WriteThrough)
                    options |= WriteThrough;
                var share = (uint)(open.Share ?? ShareAll);
                var status = create
                    ? NtCreateFile(&child, (uint)access, &attributes, &io, null, (uint)(created & settable | FileAttributes.Normal),
                        share, CreateNew, purpose switch
                        {
                            OpenPurpose.CreateFile => NonDirectoryFile | SynchronousIo,
                            OpenPurpose.CreateDirectoryWriteThrough => DirectoryFile | WriteThrough,
                            _ => DirectoryFile,
                        }, null, 0)
                    : NtOpenFile(&child, (uint)access, &attributes, &io, share, options);
                return status < 0 ? new EntryOpen.Failed((int)RtlNtStatusToDosError(status))
                    : new EntryOpen.Opened(new EntryHandle(new SafeFileHandle(child, ownsHandle: true)));
            }
        }
        finally
        {
            if (ownsHandle)
                _handle.DangerousRelease();
        }
    }

    internal int ReadIdentity(out EntryIdentity identity) => ReadIdentity(_handle, out identity);

    /// <summary>What tells the entry from another one: the file ID where the filesystem has one. FAT, exFAT and the
    /// drives that programs make, such as WinFsp's, have none. There it is the file index, which a later file can get
    /// again. Where the index is zero too, it is a hash of the entry's path, which a rename changes.</summary>
    internal static unsafe int ReadIdentity(SafeFileHandle handle, out EntryIdentity identity)
    {
        FILE_ID_INFO info = default;
        // A filesystem without 128-bit IDs can report success and return a zero ID.
        if (GetFileInformationByHandleEx(handle, InformationClass.FileIdInfo, &info, (uint)sizeof(FILE_ID_INFO)) != 0 &&
            (info.FileIdLow | info.FileIdHigh) != 0)
        {
            identity = new EntryIdentity(info.VolumeSerialNumber, info.FileIdLow, info.FileIdHigh);
            return 0;
        }

        identity = default;
        BY_HANDLE_FILE_INFORMATION indexed = default;
        if (GetFileInformationByHandle(handle, &indexed) == 0)
            return Marshal.GetLastPInvokeError();
        var index = (ulong)indexed.FileIndexHigh << 32 | indexed.FileIndexLow;
        if (index != 0)
        {
            identity = new EntryIdentity(indexed.VolumeSerialNumber, index, 0);
            return 0;
        }

        if (ReadFinalPath(handle, VolumePath.Nt, normalized: true) is not { } path)
            return NotSupported;
        // Two spellings of one name must give one identity, because a filesystem need not return the stored spelling.
        Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(MemoryMarshal.AsBytes(path.ToUpperInvariant().AsSpan()), hash);
        identity = new EntryIdentity(indexed.VolumeSerialNumber, BinaryPrimitives.ReadUInt64LittleEndian(hash),
            BinaryPrimitives.ReadUInt64LittleEndian(hash[sizeof(ulong)..]));
        return 0;
    }

    internal int ReadAt(Span<byte> buffer, long offset) => RandomAccess.Read(_handle, buffer, offset);

    internal void WriteAt(ReadOnlySpan<byte> buffer, long offset) => RandomAccess.Write(_handle, buffer, offset);

    internal void SetLength(long size) => RandomAccess.SetLength(_handle, size);

    internal int FlushToDisk()
    {
        var held = false;
        try
        {
            _handle.DangerousAddRef(ref held);
            return FlushBorrowed(_handle.DangerousGetHandle());
        }
        finally
        {
            if (held)
                _handle.DangerousRelease();
        }
    }

    internal static int FlushBorrowed(nint handle) => FlushFileBuffers(handle) == 0 ? Marshal.GetLastPInvokeError() : 0;

    internal static int WriteBorrowedLastWriteTime(nint handle, DateTimeOffset time)
    {
        using var borrowed = new EntryHandle(new SafeFileHandle(handle, ownsHandle: false));
        return borrowed.WriteLastWriteTime(time);
    }

    internal static DateTimeOffset? ReadBorrowedLastWriteTime(nint handle)
    {
        using var borrowed = new EntryHandle(new SafeFileHandle(handle, ownsHandle: false));
        return borrowed.ReadLastWriteTime();
    }

    /// <returns>Null when the file has no date, or does not say it.</returns>
    internal DateTimeOffset? ReadLastWriteTime() => Read(InformationClass.FileBasicInfo, out FILE_BASIC_INFO info) == 0 &&
        info.LastWriteTime != 0 ? LastWriteTime(info.LastWriteTime) : null;

    /// <summary>When the file was made or last changed, whichever is later. A file that replaces another one of its name can get
    /// the creation date of that one from Windows.</summary>
    /// <returns>Null when the drive does not say it.</returns>
    internal DateTimeOffset? ReadArrivalTime() => Read(InformationClass.FileBasicInfo, out FILE_BASIC_INFO info) == 0 &&
        Math.Max(info.CreationTime, info.ChangeTime) is > 0 and var time ? LastWriteTime(time) : null;

    internal bool HasSingleLink() =>
        Read(InformationClass.FileStandardInfo, out FILE_STANDARD_INFO info) == 0 && info.NumberOfLinks == 1 && info.DeletePending == 0;

    /// <summary>The space that the volume gets back when this name of the file is deleted; 0 when the query fails.</summary>
    internal ulong ReadFreedBytes() => Read(InformationClass.FileStandardInfo, out FILE_STANDARD_INFO info) == 0 &&
        info is { NumberOfLinks: 1, AllocationSize: > 0 } ? (ulong)info.AllocationSize : 0;

    /// <summary>The volume's logical sector size, which an unbuffered read's offsets and lengths must be multiples of.</summary>
    internal int ReadSectorSize(out uint bytes)
    {
        var error = Read(InformationClass.FileStorageInfo, out FILE_STORAGE_INFO info);
        bytes = info.LogicalBytesPerSector;
        return error;
    }

    internal int CopyBasicInfoFrom(EntryHandle source)
    {
        var error = source.Read(InformationClass.FileBasicInfo, out FILE_BASIC_INFO info);
        if (error != 0)
            return error;
        info.ChangeTime = 0;
        return Write(InformationClass.FileBasicInfo, info);
    }

    /// <summary><see cref="WriteLastWriteTime"/> for a handle that was opened without the right to change attributes.</summary>
    internal int ReopenAndWriteLastWriteTime(DateTimeOffset time)
    {
        var opened = Reopen(EntryAccess.ChangeAttributes);
        if (opened is EntryOpen.Failed failure)
            return failure.WindowsError;
        using var entry = ((EntryOpen.Opened)opened).Entry;
        return entry.WriteLastWriteTime(time);
    }

    /// <summary>Whether a file of this size can exist on the volume: FAT and FAT32 keep a size in 32 bits.</summary>
    internal bool CanHoldFile(ulong size) => size <= uint.MaxValue || !IsOnFat();

    /// <summary>Whether the volume is FAT or FAT32; false for another one, and when Windows does not say.</summary>
    internal unsafe bool IsOnFat()
    {
        const int nameLength = 32;
        var name = stackalloc char[nameLength];
        return GetVolumeInformationByHandleW(_handle, null, 0, null, null, null, name, nameLength) != 0 &&
            new string(name).ToUpperInvariant() is "FAT" or "FAT32";
    }

    internal static int ReadBorrowedIdentity(nint handle, out EntryIdentity identity)
    {
        using var borrowed = new SafeFileHandle(handle, ownsHandle: false);
        return ReadIdentity(borrowed, out identity);
    }

    internal static SafeFileHandle OpenVolume(string volume) =>
        CreateFileW(volume, 0, (uint)ShareAll, 0, OpenExisting, 0, 0);

    internal Guid? ReadVolumeGuid() => ReadLocalPath(resolve: false)?.Volume;

    internal readonly record struct LocalPath(string Path, Guid Volume, int RootLength, bool IsResolved)
    {
        internal string? Resolved => IsResolved ? Path : null;
    }

    internal LocalPath? ReadLocalPath(bool resolve = true)
    {
        var resolved = resolve ? ReadFinalPath(VolumePath.Guid, normalized: true) : null;
        var length = WindowsPath.VolumeRootLength(resolved, out var volume);
        if (resolved is not null && length > 0)
            return new(resolved, volume, length, IsResolved: true);

        var opened = ReadFinalPath(VolumePath.Guid);
        length = WindowsPath.VolumeRootLength(opened, out volume);
        return opened is not null && length > 0 ? new(opened, volume, length, IsResolved: false) : null;
    }

    internal string? ReadResolvedPath()
    {
        if (ReadFinalPath(VolumePath.Guid, normalized: true) is { } local)
            return local;
        // Shares lack volume GUID paths. A local DOS path cannot be compared with a GUID path.
        if (ReadFinalPath(VolumePath.Dos, normalized: true) is { } remote)
            return remote.StartsWith(WindowsPath.ExtendedUnc, StringComparison.OrdinalIgnoreCase) ? remote : null;
        // A drive that a program makes, such as WinFsp's, has neither path. Its device path opens below GLOBALROOT.
        return ReadFinalPath(VolumePath.Nt, normalized: true) is { } device ? WindowsPath.GlobalRoot + device : null;
    }

    /// <summary><see cref="ReadResolvedPath"/> of a folder, read once for all its files, because on a share the server answers it.</summary>
    /// <remarks>Someone can rename the folder meanwhile. Then nothing is found there, and <see cref="ReadFolderPath"/> reads it again.</remarks>
    internal string? FolderPath => _folderPath ?? ReadFolderPath();

    internal string? ReadFolderPath() => _folderPath = ReadResolvedPath();

    internal string? ReadFinalPath(VolumePath format, bool normalized = false) => ReadFinalPath(_handle, format, normalized);

    private static unsafe string? ReadFinalPath(SafeFileHandle handle, VolumePath format, bool normalized)
    {
        const uint fileNameOpened = 8;
        var flags = (uint)format | (normalized ? 0u : fileNameOpened);
        Span<char> buffer = stackalloc char[260];
        for (var attempt = 0; attempt < 2; attempt++)
        {
            uint length;
            fixed (char* path = buffer)
                length = GetFinalPathNameByHandleW(handle, path, (uint)buffer.Length, flags);

            if (length == 0 || length > 32_768)
                return null;
            if (length < buffer.Length)
                return new string(buffer[..(int)length]);
            if (attempt == 0)
                buffer = new char[length];
        }
        return null;
    }

    internal int ReadAttributes(out FileAttributes attributes) => ReadAttributes(out attributes, out _);

    internal int ReadAttributes(out FileAttributes attributes, out DateTimeOffset? modified)
    {
        var error = Read(InformationClass.FileBasicInfo, out FILE_BASIC_INFO info);
        attributes = info.FileAttributes;
        modified = LastWriteTime(info.LastWriteTime);
        return error;
    }

    internal int ReadTag(out EntryTag tag)
    {
        var error = Read(InformationClass.FileAttributeTagInfo, out FILE_ATTRIBUTE_TAG_INFO info);
        tag = new EntryTag(info.FileAttributes, info.ReparseTag);
        return error;
    }

    /// <summary>Opens a folder in this one with <paramref name="rights"/> to its entries. Only a filter's folder needs a second
    /// open.</summary>
    /// <param name="tag">What the entry is now.</param>
    internal EntryOpen OpenFolder(string name, EntryAccess rights, out EntryTag tag)
    {
        tag = default;
        var opened = OpenChild(name, rights);
        if (opened is not EntryOpen.Opened { Entry: var entry })
            return opened;
        var error = entry.ReadTag(out tag);
        if (error == 0 && tag.IsDirectory && (tag.Attributes & FileAttributes.ReparsePoint) == 0)
            return opened;
        using (entry)
            return error == 0 ? entry.OpenDirectoryView(this, name, tag, new(rights)) : new EntryOpen.Failed(error);
    }

    internal EntryOpen OpenDirectoryView(EntryHandle parent, string name, EntryTag tag, DirectoryViewAccess access)
    {
        if (!tag.IsDirectory || tag.IsNameSurrogate)
            return new EntryOpen.Failed(NotDirectory);
        if ((tag.Attributes & FileAttributes.ReparsePoint) == 0)
            return Reopen(access.Rights);
        if (tag.Tag == 0)
            return new EntryOpen.Failed(InvalidData);

        // A filter view can expose children absent from the reparse handle's view.
        var view = parent.OpenChild(name, access.Rights, new(Follow: true, IgnoreCase: access.IgnoreCase));
        if (view is not EntryOpen.Opened opened)
            return view;

        var error = ReadIdentity(out var original);
        if (error == 0)
        {
            error = opened.Entry.ReadIdentity(out var actual);
            if (error == 0 && original == actual)
                return view;
        }

        opened.Entry.Dispose();
        return new EntryOpen.Failed(error == 0 ? InvalidData : error);
    }

    internal int ReadTransferEntry(string name, out TransferEntry entry, out EntryTag tag)
    {
        entry = default;
        var error = ReadTag(out tag);
        if (error != 0)
            return error;

        var version = default(FileVersion);
        if (!tag.IsDirectory && (error = ReadVersion(out version)) != 0)
            return error;
        entry = TransferEntry.From(new FolderEntry(name, tag.Attributes, version.Size, version.Modified), tag);
        if (!tag.IsNameSurrogate)
            return 0;
        error = ReadLink(out var link);
        entry = entry with { Link = link };
        return error;
    }

    internal int ReadVersion(out FileVersion version)
    {
        version = default;
        var error = Read(InformationClass.FileStandardInfo, out FILE_STANDARD_INFO stat);
        if (error != 0)
            return error;
        error = Read(InformationClass.FileBasicInfo, out FILE_BASIC_INFO times);
        if (error == 0)
            version = new(stat.EndOfFile >= 0 ? stat.EndOfFile : null, LastWriteTime(times.LastWriteTime));
        return error;
    }

    /// <returns>Who owns the entry and who can change it; null when Windows does not tell.</returns>
    internal unsafe RawSecurityDescriptor? ReadSecurity()
    {
        const int fileObject = 1;
        const uint ownerAndAccess = 1 | 4;
        nint descriptor;
        if (GetSecurityInfo(_handle, fileObject, ownerAndAccess, null, null, null, null, &descriptor) != 0)
            return null;
        try
        {
            return new(new ReadOnlySpan<byte>((void*)descriptor, (int)GetSecurityDescriptorLength(descriptor)).ToArray(), 0);
        }
        finally
        {
            Marshal.FreeHGlobal(descriptor);
        }
    }

    private unsafe int ReadLink(out LinkTarget? link)
    {
        const uint getReparsePoint = 0x000900A8;
        const int maximumReparseData = 16 * 1024;
        link = null;
        // Without SYNCHRONIZE, a control request that a share does not answer at once cannot be waited for.
        var opened = Reopen(EntryAccess.Inspect | EntryAccess.Synchronize);
        if (opened is EntryOpen.Failed failure)
            return failure.WindowsError;
        using var entry = ((EntryOpen.Opened)opened).Entry;
        Span<byte> data = stackalloc byte[maximumReparseData];
        uint returned = 0;
        fixed (byte* output = data)
        {
            if (DeviceIoControl(entry._handle, getReparsePoint, null, 0, output, (uint)data.Length, &returned, 0) == 0)
                return Marshal.GetLastPInvokeError();
        }
        link = LinkTarget.Parse(data[..(int)returned]);
        return link is null ? InvalidData : 0;
    }

    /// <summary>Whether a file written into this folder can take less room than its size: the folder compresses new
    /// files, or its volume shares the blocks of a file with a copy on the same volume.</summary>
    internal unsafe bool CanStoreSmaller(bool fromSameVolume)
    {
        const uint supportsBlockSharing = 0x08000000;
        if (ReadAttributes(out var attributes) != 0 || (attributes & FileAttributes.Compressed) != 0)
            return true;
        if (!fromSameVolume)
            return false;
        uint flags = 0;
        return GetVolumeInformationByHandleW(_handle, null, 0, null, null, &flags, null, 0) == 0 ||
            (flags & supportsBlockSharing) != 0;
    }

    internal static DateTimeOffset? LastWriteTime(long value) => value is >= 0 && value <= MaxFileTime
        ? new DateTimeOffset(DateTime.FromFileTimeUtc(value)) : null;

    /// <summary>Whether the file holds its data and nothing else: no named stream and no extended attribute.</summary>
    /// <returns>Null where the filesystem has no list of streams to give, as a drive that a WinFsp program makes.
    /// CopyFile2 finds the streams in the same list, so there the data is all that a copy has.</returns>
    internal unsafe bool? HasPlainFileData()
    {
        const int streamHeaderBytes = 24;
        const string defaultStream = "::$DATA";
        var nameBytes = defaultStream.Length * sizeof(char);
        Span<ulong> storage = stackalloc ulong[(streamHeaderBytes + nameBytes + 7) / 8];
        var stream = MemoryMarshal.AsBytes(storage);
        fixed (byte* buffer = stream)
        {
            if (GetFileInformationByHandleEx(_handle, InformationClass.FileStreamInfo, buffer, (uint)stream.Length) == 0)
                return Marshal.GetLastPInvokeError() is InvalidFunction or NotSupported or InvalidParameter ? null : false;
        }

        if (BinaryPrimitives.ReadUInt32LittleEndian(stream) != 0 ||
            BinaryPrimitives.ReadUInt32LittleEndian(stream[4..]) != (uint)nameBytes ||
            !MemoryMarshal.Cast<byte, char>(stream.Slice(streamHeaderBytes, nameBytes)).SequenceEqual(defaultStream))
            return false;

        const int fileEaInformation = 7;
        IO_STATUS_BLOCK io = default;
        uint eaBytes = 0;
        var status = NtQueryInformationFile(_handle, &io, &eaBytes, sizeof(uint), fileEaInformation);
        return status == 0 && io.Information == sizeof(uint) && eaBytes == 0;
    }

    internal unsafe int ReadCaseSensitivity(out bool sensitive)
    {
        const int fileCaseSensitiveInformation = 71;
        const uint caseSensitiveDirectory = 1;
        IO_STATUS_BLOCK io = default;
        uint flags = 0;
        var status = NtQueryInformationFile(_handle, &io, &flags, sizeof(uint), fileCaseSensitiveInformation);
        sensitive = (flags & caseSensitiveDirectory) != 0;
        return status < 0 ? (int)RtlNtStatusToDosError(status) : 0;
    }

    internal bool IsCaseSensitiveDirectory()
    {
        var error = ReadCaseSensitivity(out var sensitive);
        return error switch
        {
            0 => sensitive,
            1 or 50 or 87 or 124 => false,
            _ => throw new System.ComponentModel.Win32Exception(error)
        };
    }

    internal int ReadDirectory(Span<byte> buffer, bool restart, bool includeIdentity) =>
        ReadDirectory(_handle, buffer, restart, includeIdentity);

    internal Task<int> ReadDirectoryAheadAsync(Memory<byte> buffer, bool includeIdentity)
    {
        var held = false;
        try
        {
            // Stop can release the scan while this page is queued or still inside Windows.
            _handle.DangerousAddRef(ref held);
            return Task.Run(() =>
            {
                try
                {
                    using var view = new SafeFileHandle(_handle.DangerousGetHandle(), ownsHandle: false);
                    var page = buffer.Span;
                    page.Clear();
                    return ReadDirectory(view, page, restart: false, includeIdentity);
                }
                finally
                {
                    _handle.DangerousRelease();
                }
            });
        }
        catch
        {
            if (held)
                _handle.DangerousRelease();
            throw;
        }
    }

    private static unsafe int ReadDirectory(SafeFileHandle handle, Span<byte> buffer, bool restart, bool includeIdentity)
    {
        var information = (includeIdentity, restart) switch
        {
            (true, true) => InformationClass.FileIdExtdDirectoryRestartInfo,
            (true, false) => InformationClass.FileIdExtdDirectoryInfo,
            (false, true) => InformationClass.FileFullDirectoryRestartInfo,
            _ => InformationClass.FileFullDirectoryInfo
        };
        fixed (byte* data = buffer)
        {
            return GetFileInformationByHandleEx(handle, information,
                data, (uint)buffer.Length) == 0 ? Marshal.GetLastPInvokeError() : 0;
        }
    }

    // Zero timestamps leave the entry's times unchanged.
    internal int WriteAttributes(FileAttributes attributes) =>
        Write(InformationClass.FileBasicInfo, new FILE_BASIC_INFO { FileAttributes = attributes });

    internal int WriteLastWriteTime(DateTimeOffset time) =>
        Write(InformationClass.FileBasicInfo, new FILE_BASIC_INFO { LastWriteTime = time.ToFileTime() });

    /// <param name="attributes">Zero leaves the attributes unchanged.</param>
    /// <param name="lastWriteTime">Null leaves the modified time unchanged.</param>
    internal int WriteBasicInfo(FileAttributes attributes, DateTimeOffset? lastWriteTime) =>
        Write(InformationClass.FileBasicInfo, new FILE_BASIC_INFO
        {
            FileAttributes = attributes,
            LastWriteTime = lastWriteTime?.ToFileTime() ?? 0
        });

    internal int SetPosixDisposition() =>
        Write(InformationClass.FileDispositionInfoEx, Delete | PosixSemantics | IgnoreReadOnly);

    internal int SetClassicDisposition() => Write(InformationClass.FileDispositionInfo, (byte)1);

    /// <param name="replace">Replace a file that has the name. A folder or a read-only file is never replaced.</param>
    /// <param name="replaceOpenFile">Also replace a file that another handle holds open, where the volume allows it.</param>
    /// <param name="replaceReadOnly">With <paramref name="replaceOpenFile"/>: also replace a read-only file, where the volume
    /// allows it.</param>
    internal int Rename(EntryHandle parent, string name, bool replace = false, bool replaceOpenFile = false, bool replaceReadOnly = false)
    {
        const int fileRenameInformation = 10;
        const int fileRenameInformationEx = 65;
        const uint replaceIfExists = 0x1;
        const uint posixSemantics = 0x2;
        const uint ignoreReadOnly = 0x40;
        if (!replaceOpenFile)
            return Rename(parent, name, fileRenameInformation, replace ? replaceIfExists : 0);
        var error = Rename(parent, name, fileRenameInformationEx, replaceIfExists | posixSemantics | (replaceReadOnly ? ignoreReadOnly : 0));
        // A volume without the extended rename, such as FAT, refuses its class.
        return error is InvalidFunction or InvalidParameter or NotSupported ? Rename(parent, name, fileRenameInformation, replaceIfExists) : error;
    }

    private unsafe int Rename(EntryHandle parent, string name, int informationClass, uint flags)
    {
        if (!WindowsPath.IsLeaf(name))
            return InvalidName;
        if (name.Length > ushort.MaxValue / sizeof(char))
            return NameTooLong;

        // kernel32's SetFileInformationByHandle turns a relative name into a full path even with a root directory,
        // which the kernel refuses as an invalid parameter, so the rename goes to ntdll directly.
        var bytes = sizeof(FILE_RENAME_INFORMATION) + name.Length * sizeof(char);
        Span<byte> buffer = bytes <= 512 ? stackalloc byte[bytes] : new byte[bytes];
        buffer.Clear();
        var held = false;
        try
        {
            parent._handle.DangerousAddRef(ref held);
            fixed (byte* data = buffer)
            {
                var info = (FILE_RENAME_INFORMATION*)data;
                // FileRenameInformation reads the first byte as ReplaceIfExists; the extended class reads all the flags.
                info->Flags = flags;
                info->RootDirectory = parent._handle.DangerousGetHandle();
                info->FileNameLength = (uint)(name.Length * sizeof(char));
                name.AsSpan().CopyTo(new Span<char>(&info->FileName, name.Length));
                IO_STATUS_BLOCK io = default;
                var status = NtSetInformationFile(_handle, &io, data, (uint)buffer.Length, informationClass);
                return status < 0 ? (int)RtlNtStatusToDosError(status) : 0;
            }
        }
        finally
        {
            if (held)
                parent._handle.DangerousRelease();
        }
    }

    public void Dispose() => _handle.Dispose();

    private unsafe int Read<T>(InformationClass infoClass, out T info) where T : unmanaged
    {
        T value = default;
        var result = GetFileInformationByHandleEx(_handle, infoClass, &value, (uint)sizeof(T));
        var error = result == 0 ? Marshal.GetLastPInvokeError() : 0;
        info = value;
        return error;
    }

    private unsafe int Write<T>(InformationClass infoClass, T info) where T : unmanaged =>
        SetFileInformationByHandle(_handle, infoClass, &info, (uint)sizeof(T)) == 0 ? Marshal.GetLastPInvokeError() : 0;

    private enum InformationClass
    {
        FileBasicInfo = 0,
        FileStandardInfo = 1,
        FileDispositionInfo = 4,
        FileStreamInfo = 7,
        FileAttributeTagInfo = 9,
        FileFullDirectoryInfo = 14,
        FileFullDirectoryRestartInfo = 15,
        FileStorageInfo = 16,
        FileIdInfo = 18,
        FileIdExtdDirectoryInfo = 19,
        FileIdExtdDirectoryRestartInfo = 20,
        FileDispositionInfoEx = 21
    }

    private enum OpenPurpose { Existing, CreateDirectory, CreateDirectoryWriteThrough, CreateFile }

    [StructLayout(LayoutKind.Sequential)]
    private struct FILE_STORAGE_INFO
    {
        internal uint LogicalBytesPerSector;
        internal uint PhysicalBytesPerSectorForAtomicity;
        internal uint PhysicalBytesPerSectorForPerformance;
        internal uint FileSystemEffectivePhysicalBytesPerSectorForAtomicity;
        internal uint Flags;
        internal uint ByteOffsetForSectorAlignment;
        internal uint ByteOffsetForPartitionAlignment;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FILE_RENAME_INFORMATION
    {
        internal uint Flags;
        internal nint RootDirectory;
        internal uint FileNameLength;
        internal char FileName;
    }

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct UNICODE_STRING
    {
        internal ushort Length;
        internal ushort MaximumLength;
        internal char* Buffer;
    }

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct OBJECT_ATTRIBUTES
    {
        internal uint Length;
        internal nint RootDirectory;
        internal UNICODE_STRING* ObjectName;
        internal uint Attributes;
        internal nint SecurityDescriptor;
        internal nint SecurityQualityOfService;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IO_STATUS_BLOCK
    {
        internal nint StatusOrPointer;
        internal nuint Information;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FILE_ID_INFO
    {
        internal ulong VolumeSerialNumber;
        internal ulong FileIdLow;
        internal ulong FileIdHigh;
    }

    // The times are FILETIME values, which align to four bytes.
    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct BY_HANDLE_FILE_INFORMATION
    {
        internal FileAttributes FileAttributes;
        internal long CreationTime;
        internal long LastAccessTime;
        internal long LastWriteTime;
        internal uint VolumeSerialNumber;
        internal uint FileSizeHigh;
        internal uint FileSizeLow;
        internal uint NumberOfLinks;
        internal uint FileIndexHigh;
        internal uint FileIndexLow;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FILE_BASIC_INFO
    {
        internal long CreationTime;
        internal long LastAccessTime;
        internal long LastWriteTime;
        internal long ChangeTime;
        internal FileAttributes FileAttributes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FILE_STANDARD_INFO
    {
        internal long AllocationSize;
        internal long EndOfFile;
        internal uint NumberOfLinks;
        internal byte DeletePending;
        internal byte Directory;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FILE_ATTRIBUTE_TAG_INFO
    {
        internal FileAttributes FileAttributes;
        internal uint ReparseTag;
    }

    [LibraryImport("kernel32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial SafeFileHandle CreateFileW(string lpFileName, uint dwDesiredAccess, uint dwShareMode,
        nint lpSecurityAttributes, uint dwCreationDisposition, uint dwFlagsAndAttributes, nint hTemplateFile);

    [LibraryImport("ntdll.dll")]
    private static unsafe partial int NtOpenFile(nint* FileHandle, uint DesiredAccess,
        OBJECT_ATTRIBUTES* ObjectAttributes, IO_STATUS_BLOCK* IoStatusBlock, uint ShareAccess, uint OpenOptions);

    [LibraryImport("ntdll.dll")]
    private static unsafe partial int NtCreateFile(nint* FileHandle, uint DesiredAccess,
        OBJECT_ATTRIBUTES* ObjectAttributes, IO_STATUS_BLOCK* IoStatusBlock, long* AllocationSize,
        uint FileAttributes, uint ShareAccess, uint CreateDisposition, uint CreateOptions, void* EaBuffer, uint EaLength);

    [LibraryImport("ntdll.dll")]
    private static unsafe partial int NtQueryInformationFile(SafeFileHandle FileHandle, IO_STATUS_BLOCK* IoStatusBlock,
        void* FileInformation, uint Length, int FileInformationClass);

    [LibraryImport("ntdll.dll")]
    private static unsafe partial int NtSetInformationFile(SafeFileHandle FileHandle, IO_STATUS_BLOCK* IoStatusBlock,
        void* FileInformation, uint Length, int FileInformationClass);

    [LibraryImport("ntdll.dll")]
    private static partial uint RtlNtStatusToDosError(int Status);

    [LibraryImport("kernel32.dll")]
    private static unsafe partial uint GetFinalPathNameByHandleW(SafeFileHandle hFile,
        char* lpszFilePath, uint cchFilePath, uint dwFlags);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static unsafe partial int GetFileInformationByHandleEx(SafeFileHandle hFile,
        InformationClass FileInformationClass, void* lpFileInformation, uint dwBufferSize);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static unsafe partial int GetFileInformationByHandle(SafeFileHandle hFile, BY_HANDLE_FILE_INFORMATION* lpFileInformation);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static unsafe partial int SetFileInformationByHandle(SafeFileHandle hFile,
        InformationClass FileInformationClass, void* lpFileInformation, uint dwBufferSize);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static unsafe partial int DeviceIoControl(SafeFileHandle hDevice, uint dwIoControlCode, void* lpInBuffer,
        uint nInBufferSize, void* lpOutBuffer, uint nOutBufferSize, uint* lpBytesReturned, nint lpOverlapped);

    [LibraryImport("kernel32.dll")]
    private static unsafe partial int GetVolumeInformationByHandleW(SafeFileHandle hFile, char* lpVolumeNameBuffer,
        uint nVolumeNameSize, uint* lpVolumeSerialNumber, uint* lpMaximumComponentLength, uint* lpFileSystemFlags,
        char* lpFileSystemNameBuffer, uint nFileSystemNameSize);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial int FlushFileBuffers(nint hFile);

    [LibraryImport("advapi32.dll")]
    private static unsafe partial uint GetSecurityInfo(SafeFileHandle handle, int ObjectType, uint SecurityInfo, nint* ppsidOwner,
        nint* ppsidGroup, nint* ppDacl, nint* ppSacl, nint* ppSecurityDescriptor);

    [LibraryImport("advapi32.dll")]
    private static partial uint GetSecurityDescriptorLength(nint pSecurityDescriptor);
}

internal readonly record struct EntryTag(FileAttributes Attributes, uint Tag)
{
    internal bool IsDirectory => (Attributes & FileAttributes.Directory) != 0;
    internal bool IsNameSurrogate => (Tag & 0x20000000) != 0;
}
