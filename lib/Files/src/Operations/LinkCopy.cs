using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace Syno.Files;

/// <summary>Where a link leads, as its reparse data stores it. Two links with equal values lead to the same place.</summary>
/// <param name="Tag">The reparse tag, which says what kind of link it is.</param>
/// <param name="Target">The stored target, without a trailing backslash that changes nothing; the data as hexadecimal
/// text for a kind of link whose layout is not known here.</param>
internal sealed record LinkTarget(uint Tag, string Target, bool IsRelative)
{
    private const uint MountPoint = 0xA0000003;
    private const uint SymbolicLink = 0xA000000C;
    private const int HeaderLength = 8;
    private const int MaxPath = 260;
    private const string NativePrefix = @"\??\";

    internal bool IsSymbolicLink => Tag == SymbolicLink;

    /// <summary>The target as CreateSymbolicLinkW takes it; null when only CopyFile2 can copy the link, such as a
    /// symbolic link to a share.</summary>
    internal string? CreationTarget
    {
        get
        {
            if (!IsSymbolicLink)
                return null;
            if (IsRelative)
                return Target.Length < MaxPath ? Target : null;
            if (!Target.StartsWith(NativePrefix, StringComparison.Ordinal))
                return null;
            var path = Target[NativePrefix.Length..];
            if (path.StartsWith("Volume{", StringComparison.OrdinalIgnoreCase))
                return @"\\?\" + path;
            return path is [var letter, ':', '\\', ..] && char.IsAsciiLetter(letter) && path.Length < MaxPath ? path : null;
        }
    }

    /// <summary>The path that the link leads to; null for a kind of link whose layout is not known here.</summary>
    /// <param name="folder">The folder that holds the link.</param>
    internal string? PathFrom(string folder)
    {
        const string share = @"UNC\";
        if (Tag is not (MountPoint or SymbolicLink))
            return null;
        if (IsRelative)
            return Path.GetFullPath(Target, folder);
        if (!Target.StartsWith(NativePrefix, StringComparison.Ordinal))
            return null;
        var path = Target[NativePrefix.Length..];
        return path.StartsWith(share, StringComparison.OrdinalIgnoreCase) ? @"\\" + path[share.Length..]
            : path is [_, ':', '\\', ..] ? path : @"\\?\" + path;
    }

    /// <param name="data">A REPARSE_DATA_BUFFER.</param>
    /// <returns>Null when the data is not a whole buffer.</returns>
    internal static LinkTarget? Parse(ReadOnlySpan<byte> data)
    {
        if (data.Length < HeaderLength)
            return null;
        var tag = BinaryPrimitives.ReadUInt32LittleEndian(data);
        var length = BinaryPrimitives.ReadUInt16LittleEndian(data[4..]);
        if (length > data.Length - HeaderLength)
            return null;
        var body = data.Slice(HeaderLength, length);
        // The name offsets and lengths come first; a symbolic link has its flags after them.
        var namesLength = tag switch { MountPoint => 8, SymbolicLink => 12, _ => 0 };
        if (namesLength == 0)
            return new LinkTarget(tag, Convert.ToHexString(body), IsRelative: false);
        if (body.Length < namesLength)
            return null;
        var offset = BinaryPrimitives.ReadUInt16LittleEndian(body);
        var size = BinaryPrimitives.ReadUInt16LittleEndian(body[2..]);
        var names = body[namesLength..];
        if (size % sizeof(char) != 0 || offset + size > names.Length)
            return null;

        var target = new string(MemoryMarshal.Cast<byte, char>(names.Slice(offset, size)));
        var isRelative = tag == SymbolicLink && (BinaryPrimitives.ReadUInt32LittleEndian(body[8..]) & 1) != 0;
        if (isRelative)
            target = target.Replace('/', '\\');
        var trimmed = target.TrimEnd('\\');
        // The root of a drive or a volume needs its backslash.
        return new LinkTarget(tag, trimmed is [.., not (':' or '}')] ? trimmed : target, isRelative);
    }
}

/// <summary>Makes a link that leads where another link leads. Neither link is followed.</summary>
internal static partial class LinkCopy
{
    private const uint DirectoryLink = 0x1;
    private const uint AllowUnprivilegedCreate = 0x2;
    private const int InvalidParameter = 87;
    private const int IncorrectFunction = unchecked((int)0x80070001);
    private const int NotSupported = unchecked((int)0x80070032);

    /// <summary>Makes the link at a free name and gives it the source link's attributes and times.</summary>
    /// <param name="created">The new link's identity when the outcome is Applied.</param>
    internal static EntryEditOutcome Create(TransferFileSource source, TransferFileDestination destination, EntryDelete delete,
        out EntryIdentity created)
    {
        created = default;
        var from = source.Path;
        var to = destination.Path;
        var parent = destination.Parent.Handle;
        if (source.Entry.Link is not { } link || source.Capture.Captured.ReadResolvedPath() is not { } sourcePath)
            return new EntryEditOutcome.UnresolvedPath(from);
        if (parent.ReadResolvedPath() is not { } parentPath)
            return new EntryEditOutcome.UnresolvedPath(to);

        // A failed folder link can leave a plain folder, which is this copy's to remove only when the name was free.
        if (parent.OpenChild(destination.Name, EntryAccess.Inspect, new(IgnoreCase: !parent.IsCaseSensitiveDirectory()))
            is EntryOpen.Opened existing)
        {
            existing.Entry.Dispose();
            return new EntryEditOutcome.NameInUse(to);
        }

        var isFolder = source.Entry.Kind == TransferKind.FolderLink;
        var path = Path.Join(parentPath, destination.Name);
        var copy = link.CreationTarget is { } target ? CreateSymbolicLink(path, target, isFolder)
            : FileCopy.CreateLink(sourcePath, path, link.IsSymbolicLink, isFolder);
        var opened = copy is FileCopyOutcome.NameInUse ? null
            : parent.OpenChild(destination.Name, EntryAccess.DeleteWithAttributes) as EntryOpen.Opened;
        using var output = opened?.Entry;
        if (copy is not FileCopyOutcome.Created)
        {
            if (isFolder && output is not null && output.ReadTag(out var left) == 0 && left.IsDirectory &&
                (left.Attributes & FileAttributes.ReparsePoint) == 0)
                delete.TryRemoveChecked(output, CancellationToken.None);
            return copy switch
            {
                FileCopyOutcome.NameInUse => new EntryEditOutcome.NameInUse(to),
                // FAT and exFAT hold no links.
                FileCopyOutcome.Failed { HResult: IncorrectFunction or NotSupported } => new EntryEditOutcome.UnsupportedEntry(from),
                FileCopyOutcome.Failed failed => new EntryEditOutcome.CopyFailed(to, failed.HResult),
                _ => new EntryEditOutcome.UnresolvedPath(to)
            };
        }

        if (output is null || output.ReadIdentity(out created) != 0 ||
            output.ReadTransferEntry(destination.Name, out var made, out _) != 0)
            return new EntryEditOutcome.UnresolvedPath(to);
        if (made.Kind != source.Entry.Kind || made.Link != link)
        {
            delete.TryRemoveChecked(output, CancellationToken.None);
            return new EntryEditOutcome.UnsupportedEntry(from);
        }
        // The link is whole without the source's attributes and times, so a refusal here is not a failure.
        output.CopyBasicInfoFrom(source.Capture.Captured);
        return new EntryEditOutcome.Applied(to);
    }

    /// <summary>Puts a new link in the place of an existing one. The new link is made under a temporary name first,
    /// because Windows can refuse to make it, and the existing link must then stay.</summary>
    internal static EntryEditOutcome Replace(TransferFileSource source, TransferFileDestination destination, FileReplacement existing,
        EntryDelete delete, CancellationToken token, out EntryIdentity created)
    {
        var parent = destination.Parent.Handle;
        var temporary = new TransferFileDestination(destination.Parent, Path.GetRandomFileName());
        var outcome = Create(source, temporary, delete, out created);
        if (outcome is not EntryEditOutcome.Applied)
            return outcome;
        var opened = parent.OpenChild(temporary.Name, EntryAccess.Delete);
        if (opened is EntryOpen.Failed failure)
            return new EntryEditOutcome.Refused(temporary.Path, failure.WindowsError);
        using var output = ((EntryOpen.Opened)opened).Entry;
        EntryEditOutcome? refusal;
        try
        {
            refusal = existing.Remove(destination, source.Capture.Identity, delete, token);
        }
        catch (OperationCanceledException)
        {
            delete.TryRemoveChecked(output, CancellationToken.None);
            throw;
        }
        if (refusal is null)
        {
            var error = output.Rename(parent, destination.Name);
            if (error == 0)
                return new EntryEditOutcome.Applied(destination.Path);
            refusal = new EntryEditOutcome.ReplacementIncomplete(destination.Path,
                new EntryEditOutcome.Refused(destination.Path, error));
        }
        delete.TryRemoveChecked(output, CancellationToken.None);
        return refusal;
    }

    /// <summary>Makes a symbolic link. With Developer Mode on this needs no administrator rights, which CopyFile2
    /// always asks for.</summary>
    private static FileCopyOutcome CreateSymbolicLink(string path, string target, bool isFolder)
    {
        var flags = isFolder ? DirectoryLink : 0;
        if (CreateSymbolicLinkW(path, target, flags | AllowUnprivilegedCreate) != 0)
            return FileCopy.LinkResult(0);
        var error = Marshal.GetLastPInvokeError();
        // Windows before 10 version 1703 does not know the unprivileged flag.
        if (error == InvalidParameter)
            error = CreateSymbolicLinkW(path, target, flags) != 0 ? 0 : Marshal.GetLastPInvokeError();
        return FileCopy.LinkResult(error == 0 ? 0 : unchecked((int)(0x80070000u | (uint)error)));
    }

    [LibraryImport("kernel32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial byte CreateSymbolicLinkW(string lpSymlinkFileName, string lpTargetFileName, uint dwFlags);
}
