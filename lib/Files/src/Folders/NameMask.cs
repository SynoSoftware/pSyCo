using System.Collections.Immutable;
using System.IO.Enumeration;

namespace Syno.Files;

/// <summary>
/// A name mask as Total Commander writes it: wildcards separated by ";", and after "|" the wildcards
/// that exclude. "*.jpg;*.png|thumb*" matches the pictures whose names do not start with "thumb".
/// A part without "*" or "?" matches every name that contains it. An excluded part that ends in "\"
/// names folders by their whole name: "*.*|obj\" leaves out every folder named obj, with its contents.
/// The excluded part "**\" leaves out the folders that would stay empty: "*.jpg|**\" creates only the
/// folders that receive a picture.
/// </summary>
public sealed class NameMask
{
    private const string EmptyFolders = @"**\";
    private readonly string[] _included;
    private readonly string[] _excluded;
    private readonly string[] _excludedFolders;

    private NameMask(string text, string[] included, string[] excluded, string[] excludedFolders, bool skipsEmptyFolders)
    {
        Text = text;
        _included = included;
        _excluded = excluded;
        _excludedFolders = excludedFolders;
        SkipsEmptyFolders = skipsEmptyFolders;
    }

    /// <summary>The mask as it was written.</summary>
    public string Text { get; }

    /// <summary>A Copy or Move creates a destination folder only when its first entry other than a folder
    /// arrives, so a folder that would stay empty is left out.</summary>
    public bool SkipsEmptyFolders { get; }

    /// <returns>Null when <paramref name="text"/> names nothing to match, or names a folder where only
    /// a file can match: before "|", or as a path, or as Total Commander's "\", which means something
    /// else there.</returns>
    public static NameMask? Parse(string text)
    {
        var bar = text.IndexOf('|');
        List<string> included = [];
        List<string> excluded = [];
        List<string> excludedFolders = [];
        if (!Split(bar < 0 ? text : text[..bar], included, folders: null) ||
            bar >= 0 && !Split(text[(bar + 1)..], excluded, excludedFolders))
            return null;
        var skipsEmptyFolders = excludedFolders.RemoveAll(static folder => folder == EmptyFolders) != 0;
        if (included.Count == 0 && excluded.Count == 0 && excludedFolders.Count == 0 && !skipsEmptyFolders)
            return null;
        return new(text, included.Count == 0 ? ["*"] : [.. included], [.. excluded], [.. excludedFolders], skipsEmptyFolders);
    }

    /// <summary>Tests a name against the file parts; marking applies them to folders too.</summary>
    public bool Matches(string name) => MatchesAny(_included, name) && !MatchesAny(_excluded, name);

    internal bool ExcludesFolders => _excludedFolders.Length > 0;

    /// <summary>A copy filter and a panel's filter by mask: a file must match, and a folder is left out only by a folder part.</summary>
    public bool Includes(string name, bool isFolder) => isFolder ? !MatchesAny(_excludedFolders, name) : Matches(name);

    /// <summary>The selected entries that a Copy or Move with this filter takes.</summary>
    public ImmutableArray<FolderEntry> TakenFrom(ImmutableArray<FolderEntry> entries) =>
        [.. entries.Where(entry => Includes(entry.Name, entry.IsDirectory))];

    private static bool MatchesAny(string[] parts, string name)
    {
        foreach (var part in parts)
        {
            if (FileSystemName.MatchesSimpleExpression(part, name, ignoreCase: true))
                return true;
        }
        return false;
    }

    private static bool Split(string text, List<string> files, List<string>? folders)
    {
        foreach (var part in text.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var slash = part.IndexOf('\\');
            if (slash < 0)
            {
                // "*.*" means every name in a mask, also a name without a dot.
                files.Add(part == "*.*" ? "*" : part.AsSpan().IndexOfAny('*', '?') < 0 ? $"*{part}*" : part);
                continue;
            }
            if (folders is null || slash != part.Length - 1 || slash == 0)
                return false;
            folders.Add(part == EmptyFolders ? part : part[..^1]);
        }
        return true;
    }
}
