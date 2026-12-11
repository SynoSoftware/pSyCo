using System.IO.Enumeration;

namespace Syno.SyCo.Models;

/// <summary>
/// A selection mask as Total Commander writes it: wildcards separated by ";", and after "|" the
/// wildcards that exclude. "*.jpg;*.png|thumb*" matches the pictures whose names do not start with
/// "thumb". A part without "*" or "?" matches every name that contains it.
/// </summary>
internal sealed class NameMask
{
    private readonly string[] _included;
    private readonly string[] _excluded;

    private NameMask(string[] included, string[] excluded)
    {
        _included = included;
        _excluded = excluded;
    }

    /// <returns>Null when <paramref name="text"/> names nothing to match.</returns>
    internal static NameMask? Parse(string text)
    {
        var bar = text.IndexOf('|');
        var included = Split(bar < 0 ? text : text[..bar]);
        var excluded = bar < 0 ? [] : Split(text[(bar + 1)..]);
        if (included.Length == 0 && excluded.Length == 0)
            return null;
        return new(included.Length == 0 ? ["*"] : included, excluded);
    }

    internal bool Matches(string name) => MatchesAny(_included, name) && !MatchesAny(_excluded, name);

    private static bool MatchesAny(string[] parts, string name)
    {
        foreach (var part in parts)
        {
            if (FileSystemName.MatchesSimpleExpression(part, name, ignoreCase: true))
                return true;
        }
        return false;
    }

    private static string[] Split(string text)
    {
        var parts = text.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        for (var index = 0; index < parts.Length; index++)
        {
            var part = parts[index];
            // "*.*" means every name in a mask, also a name without a dot.
            parts[index] = part == "*.*" ? "*" : part.AsSpan().IndexOfAny('*', '?') < 0 ? $"*{part}*" : part;
        }
        return parts;
    }
}
