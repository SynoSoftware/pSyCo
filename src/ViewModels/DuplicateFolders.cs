using System.Collections.Immutable;
using System.Text;
using Syno.SyCo.Models;

namespace Syno.SyCo.ViewModels;

/// <summary>The folders that Find duplicate files' "Search in" text names, separated by semicolons. A folder whose name holds a
/// semicolon stands in quotes.</summary>
internal static class DuplicateFolders
{
    /// <param name="offered">The folder the dialog offered.</param>
    /// <returns>The full paths; with <c>Invalid</c> the first part that names no full path, or an empty text when no
    /// folder is named.</returns>
    internal static (ImmutableArray<string> Folders, string? Invalid) Read(string text, string offered)
    {
        var folders = ImmutableArray.CreateBuilder<string>();
        var part = new StringBuilder();
        var quoted = false;
        foreach (var character in text.Append(';'))
        {
            if (character == '"')
            {
                quoted = !quoted;
                continue;
            }
            if (character != ';' || quoted)
            {
                part.Append(character);
                continue;
            }
            var written = part.ToString().Trim();
            part.Clear();
            if (written.Length == 0)
                continue;
            if (ReadOne(written, offered) is not { } folder)
                return ([], written);
            folders.Add(folder);
        }
        if (folders.Count == 0)
            return ([], string.Empty);
        return (folders.ToImmutable(), null);
    }

    /// <summary>The full path the text names, without reading the disk; null when it names none.</summary>
    internal static string? ReadOne(string text, string offered) =>
        Path.IsPathFullyQualified(Environment.ExpandEnvironmentVariables(TypedPath.Unquoted(text))) ? TypedPath.Folder(text, offered) : null;

    /// <returns><paramref name="text"/> with <paramref name="folder"/> added at its end, unless it names the folder
    /// already.</returns>
    internal static string Add(string text, string folder, string offered)
    {
        var named = Read(text, offered).Folders;
        var trimmed = Path.TrimEndingDirectorySeparator(folder);
        if (named.Any(each => string.Equals(Path.TrimEndingDirectorySeparator(each), trimmed, StringComparison.OrdinalIgnoreCase)))
            return text;
        var written = folder.Contains(';') ? $"\"{folder}\"" : folder;
        var before = text.TrimEnd();
        return before.Length == 0 ? written : before.EndsWith(';') ? $"{before} {written}" : $"{before}; {written}";
    }
}
