namespace Syno.SyCo.Models;

/// <summary>How a panel's folder changed: into a folder it held, up to the folder that holds it, or any other way.</summary>
internal abstract record FolderStep
{
    private FolderStep() { }

    internal sealed record Into(string Name) : FolderStep;
    internal sealed record Up : FolderStep;
    internal sealed record Other : FolderStep;

    private static readonly Up UpStep = new();
    private static readonly Other OtherStep = new();

    internal static FolderStep Between(string from, string to)
    {
        var left = Path.TrimEndingDirectorySeparator(from);
        var reached = Path.TrimEndingDirectorySeparator(to);
        if (left.Length == 0 || reached.Length == 0)
            return OtherStep;
        if (IsParent(left, reached) && Path.GetFileName(reached) is { Length: > 0 } name)
            return new Into(name);
        return IsParent(reached, left) ? UpStep : OtherStep;
    }

    /// <summary>The folder that holds <paramref name="folder"/>; null for a drive's or a share's root.</summary>
    internal static string? Parent(string folder) => Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(folder));

    internal static bool IsSame(string folder, string other) => string.Equals(Path.TrimEndingDirectorySeparator(folder),
        Path.TrimEndingDirectorySeparator(other), StringComparison.OrdinalIgnoreCase);

    /// <summary>Whether <paramref name="path"/> lies below <paramref name="folder"/>, at any depth.</summary>
    internal static bool IsBelow(string path, string folder)
    {
        var prefix = Path.TrimEndingDirectorySeparator(folder) + Path.DirectorySeparatorChar;
        // A root such as C:\ keeps its separator when trimmed.
        if (prefix.EndsWith(@"\\", StringComparison.Ordinal))
            prefix = prefix[..^1];
        return path.Length > prefix.Length && path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsParent(string parent, string child) => Parent(child) is { } holder && IsSame(holder, parent);
}
