using System.Globalization;

namespace Syno.Files;

internal static class WindowsPath
{
    private const string Extended = @"\\?\";
    internal const string ExtendedUnc = @"\\?\UNC\";
    /// <summary>What a device path, such as <c>\Device\Name\folder</c>, follows to open as a file path.</summary>
    internal const string GlobalRoot = @"\\?\GLOBALROOT";
    private static readonly char[] InvalidLeafCharacters = Path.GetInvalidFileNameChars();

    internal static bool IsLeaf(string name) =>
        name.Length > 0 && name is not ("." or "..") && name.IndexOfAny(InvalidLeafCharacters) < 0;

    internal static int ExtensionStart(ReadOnlySpan<char> name, bool isDirectory)
    {
        var dot = isDirectory ? -1 : name.LastIndexOf('.');
        return dot > 0 ? dot : name.Length;
    }

    internal static string NumberedName(ReadOnlySpan<char> stem, ReadOnlySpan<char> extension, int number) =>
        string.Create(CultureInfo.InvariantCulture, $"{stem} ({number}){extension}");

    /// <returns>The name that <see cref="NumberedName"/> can have added the number to, such as "a.txt" for "a (2).txt"; null for
    /// another name. The numbers start at 2.</returns>
    internal static string? WithoutNumber(string name)
    {
        var open = name.LastIndexOf(" (", StringComparison.Ordinal);
        var close = open > 0 ? name.IndexOf(')', open) : -1;
        if (close < 0 || close != name.Length - 1 && name[close + 1] != '.')
            return null;
        var number = name.AsSpan(open + 2, close - open - 2);
        return number is not ("" or "1" or ['0', ..]) && !number.ContainsAnyExceptInRange('0', '9') ? name.Remove(open, close - open + 1) : null;
    }

    // Use a fully qualified, normalized filesystem path, keeping its original UTF-16.
    internal static string? Extend(string path)
    {
        if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\.\", StringComparison.Ordinal) ||
            path.AsSpan().IndexOfAny('/', '\0') >= 0)
            return null;
        if (path.StartsWith(ExtendedUnc, StringComparison.OrdinalIgnoreCase))
            return path;
        if (path.StartsWith(Extended, StringComparison.Ordinal))
        {
            var root = path.AsSpan(Extended.Length);
            if (root.Length >= 3 && root[1] == ':' && root[2] == '\\' && char.IsAsciiLetter(root[0]))
                return path;
            return VolumeRootLength(path, out _) > 0 ||
                path.StartsWith(GlobalRoot + @"\Device\", StringComparison.OrdinalIgnoreCase) ? path : null;
        }
        return path.StartsWith(@"\\", StringComparison.Ordinal) ? ExtendedUnc + path[2..] : Extended + path;
    }

    /// <summary>The path as a person writes it, without the prefix that <see cref="Extend"/> adds.</summary>
    internal static string Shorten(string path) =>
        path.StartsWith(ExtendedUnc, StringComparison.OrdinalIgnoreCase) ? @"\\" + path[ExtendedUnc.Length..]
        : path.StartsWith(Extended, StringComparison.Ordinal) && path.Length > 5 && path[5] == ':' ? path[Extended.Length..] : path;

    internal static int VolumeRootLength(ReadOnlySpan<char> path, out Guid volume)
    {
        const string prefix = @"\\?\Volume{";
        const int guidLength = 36;
        var rootLength = prefix.Length + guidLength + 1;
        if (path.Length > rootLength && path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
            path[rootLength - 1] == '}' && path[rootLength] == '\\' &&
            Guid.TryParseExact(path.Slice(prefix.Length, guidLength), "D", out volume))
            return rootLength;

        volume = default;
        return 0;
    }
}
