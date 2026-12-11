namespace Syno.SyCo.Models;

/// <summary>
/// What an entry's icon depends on. Windows gives a file its type's icon from the extension alone, so every entry of
/// one type shares one icon and no file is read for it (goz DESIGN, "Icons").
/// </summary>
public sealed record FileType
{
    internal static readonly FileType Folder = new(FileKind.Folder, string.Empty);
    internal static readonly FileType NoExtension = new(FileKind.NoExtension, string.Empty);

    private FileType(FileKind kind, string extension)
    {
        Kind = kind;
        Extension = extension;
    }

    internal FileKind Kind { get; }

    /// <summary>The extension in lower case with its dot, such as ".txt"; empty for a folder and a file without one.</summary>
    internal string Extension { get; }

    internal static FileType Of(string name, bool isFolder) =>
        isFolder ? Folder
        : Path.GetExtension(name) is { Length: > 0 } extension ? new(FileKind.ByExtension, extension.ToLowerInvariant())
        : NoExtension;
}
