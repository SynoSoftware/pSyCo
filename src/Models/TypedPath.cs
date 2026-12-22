using Syno.Files;

namespace Syno.SyCo.Models;

/// <summary>
/// Reads a path the person types in a dialog. Every dialog follows the rule of a Copy's destination: quotes around the path
/// are left out, environment variables such as %USERPROFILE% are read, and a name that Windows does not allow is refused.
/// </summary>
internal static class TypedPath
{
    /// <summary>The typed text without the quotes around it, as Copy as path in File Explorer writes them.</summary>
    internal static string Unquoted(string text) => text.Trim().Trim('"').Trim();

    /// <param name="offered">The folder the dialog offered. Its own name is kept as it is, also with a % in it.</param>
    /// <param name="relativeTo">Where a relative path starts; null for <paramref name="offered"/>.</param>
    /// <returns>The folder's full path; null when the text names none.</returns>
    internal static string? Folder(string text, string offered, string? relativeTo = null) =>
        TransferDestination.Read(text, relativeTo ?? offered, offered, selectedName: null) is
            TransferDestination.Input.Accepted { Destination: TransferDestination.Folder folder } ? folder.Path : null;

    /// <param name="offered">The full path of the file the dialog offered; a relative path starts in its folder.</param>
    /// <returns>The file's full path; null when the text names no file.</returns>
    internal static string? File(string text, string offered)
    {
        if (text == offered)
            return offered;
        if (Path.EndsInDirectorySeparator(Unquoted(text)))
            return null;
        var path = Folder(text, Path.GetDirectoryName(offered)!);
        return Path.GetFileName(path) is { Length: > 0 } ? path : null;
    }
}
