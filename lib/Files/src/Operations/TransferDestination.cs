using System.Runtime.Versioning;

namespace Syno.Files;

/// <summary>The destination intent established by the text alone, before any filesystem access.</summary>
public abstract record TransferDestination(string Path)
{
    public sealed record Folder(string Path) : TransferDestination(Path);
    public sealed record Typed(string Path) : TransferDestination(Path);
    internal sealed record Root(string Path) : TransferDestination(Path);

    public abstract record Input
    {
        public sealed record Accepted(TransferDestination Destination) : Input;
        public sealed record Refused(EntryEditOutcome Failure) : Input;
    }

    [SupportedOSPlatform("windows")]
    public static Input Read(string typed, string sourceFolder, string suggestedFolder, string? selectedName)
    {
        // File Explorer's Copy as path puts the path in quotes.
        var text = typed.Trim().Trim('"').Trim().Replace('/', '\\');
        if (text.Length == 0)
            return new Input.Refused(new EntryEditOutcome.InvalidParent(typed));

        var suggested = System.IO.Path.TrimEndingDirectorySeparator(suggestedFolder);
        var keepsSuggestion = suggested.Length != 0 && text.StartsWith(suggested, StringComparison.Ordinal) &&
            (text.Length == suggested.Length || suggested.EndsWith('\\') || text[suggested.Length] == '\\');
        var expanded = keepsSuggestion ? suggested + Environment.ExpandEnvironmentVariables(text[suggested.Length..])
            : Environment.ExpandEnvironmentVariables(text);
        expanded = expanded.Replace('/', '\\');

        try
        {
            var root = keepsSuggestion ? suggested : System.IO.Path.GetPathRoot(expanded) ?? string.Empty;
            var tail = expanded[root.Length..];
            var parts = tail.Split('\\', StringSplitOptions.RemoveEmptyEntries);
            for (var index = 0; index < parts.Length; index++)
            {
                var part = parts[index];
                if (part is "." or "..")
                    continue;
                if (EntryEdits.NormalizeName(part) is not { } name)
                    return new Input.Refused(new EntryEditOutcome.InvalidName(part));
                parts[index] = name;
            }

            var relative = string.Join('\\', parts);
            var combined = keepsSuggestion || tail.StartsWith('\\') ? System.IO.Path.Join(root, relative) : root + relative;
            var fullPath = System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(combined, sourceFolder));
            if (WindowsPath.Extend(fullPath) is null || !IsFilesystemRoot(fullPath))
                return new Input.Refused(new EntryEditOutcome.InvalidParent(typed));

            if (selectedName is null || System.IO.Path.EndsInDirectorySeparator(expanded) ||
                expanded.Equals(suggested, StringComparison.Ordinal) || parts.Length == 0 || parts[^1] is "." or "..")
                return new Input.Accepted(new Folder(fullPath));

            if (System.IO.Path.GetFileName(expanded) == selectedName || parts[^1] == selectedName)
                return new Input.Accepted(new Folder(System.IO.Path.GetDirectoryName(fullPath) ?? fullPath));

            return new Input.Accepted(new Typed(fullPath));
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return new Input.Refused(new EntryEditOutcome.InvalidParent(typed));
        }
    }

    private static bool IsFilesystemRoot(string path)
    {
        var root = System.IO.Path.GetPathRoot(path);
        if (root is null || !root.StartsWith(@"\\", StringComparison.Ordinal))
            return root is not null;
        if (root.StartsWith(@"\\?\", StringComparison.Ordinal) && !root.StartsWith(WindowsPath.ExtendedUnc, StringComparison.OrdinalIgnoreCase))
            return true;

        var unc = root.StartsWith(WindowsPath.ExtendedUnc, StringComparison.OrdinalIgnoreCase)
            ? root[WindowsPath.ExtendedUnc.Length..] : root[2..];
        var names = unc.Split('\\', StringSplitOptions.RemoveEmptyEntries);
        return names is [var server, var share] && WindowsPath.IsLeaf(server) && WindowsPath.IsLeaf(share);
    }
}
