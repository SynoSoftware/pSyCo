using System.Collections.Immutable;

namespace Syno.SyCo.Models;

/// <summary>One folder of a panel's path as the path bar shows it: its name, and the path that opens it.</summary>
public sealed record PathSegment(string Name, string Path)
{
    // Narrator reads a path bar item by its content's text.
    public override string ToString() => Name;
}

internal static class PathSegments
{
    /// <summary>
    /// The folders of <paramref name="path"/>, from its root to its last folder. The root is one segment that opens
    /// the root, such as "C:" for C:\ and \\server\share for a share. A folder inside an archive splits the same way,
    /// so the archive file is a segment. Empty for a path without a root.
    /// </summary>
    internal static ImmutableArray<PathSegment> Split(string path)
    {
        var root = System.IO.Path.GetPathRoot(path);
        if (string.IsNullOrEmpty(root))
            return [];

        var segments = ImmutableArray.CreateBuilder<PathSegment>();
        segments.Add(new(root.TrimEnd('\\'), root));
        for (var start = root.Length; start < path.Length;)
        {
            var end = path.IndexOf('\\', start);
            if (end < 0)
                end = path.Length;
            if (end > start)
                segments.Add(new(path[start..end], path[..end]));
            start = end + 1;
        }
        return segments.ToImmutable();
    }
}

/// <summary>The first subfolders of a folder by name and the one on the path, for a menu, and how many the folder holds.</summary>
/// <param name="IsComplete">False when some entries could not be read, so some folders may be missing.</param>
/// <param name="Failure">Why the read stopped early, when the reader knows.</param>
internal sealed record SubfolderNames(ImmutableArray<string> Names, int Total, bool IsComplete, Exception? Failure);
