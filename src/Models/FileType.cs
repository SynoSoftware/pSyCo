namespace Syno.SyCo.Models;

/// <summary>
/// What an entry's icon depends on. Windows gives a file its type's icon from the extension alone, so every entry of
/// one type shares one icon and no file is read for it (goz DESIGN, "Icons").
/// </summary>
public sealed record FileType
{
    internal static readonly FileType Folder = new(FileKind.Folder, string.Empty, isLink: false);
    internal static readonly FileType NoExtension = new(FileKind.NoExtension, string.Empty, isLink: false);
    internal static readonly FileType OpenFolder = new(FileKind.OpenFolder, string.Empty, isLink: false);
    private static readonly FileType FolderLink = new(FileKind.Folder, string.Empty, isLink: true);
    private static readonly FileType NoExtensionLink = new(FileKind.NoExtension, string.Empty, isLink: true);

    private FileType(FileKind kind, string extension, bool isLink)
    {
        Kind = kind;
        Extension = extension;
        IsLink = isLink;
    }

    internal FileKind Kind { get; }

    /// <summary>The extension in lower case with its dot, such as ".txt"; empty for a folder and a file without one.</summary>
    internal string Extension { get; }

    /// <summary>A junction or a symbolic link, whose icon carries Windows' link arrow, as in File Explorer.</summary>
    internal bool IsLink { get; }

    /// <param name="isLink">Whether the entry's reparse tag names another entry; false where that is not known.</param>
    internal static FileType Of(string name, bool isFolder, bool isLink) =>
        isFolder ? isLink ? FolderLink : Folder
        : Path.GetExtension(name) is { Length: > 0 } extension ? new(FileKind.ByExtension, extension.ToLowerInvariant(), isLink)
        : isLink ? NoExtensionLink : NoExtension;
}
