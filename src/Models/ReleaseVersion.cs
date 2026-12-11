using System.Collections.Immutable;
using System.Globalization;
using System.Reflection;

namespace Syno.SyCo.Models;

/// <summary>
/// A release's version, such as 1.4.0: one to four numbers separated by dots. Versions compare number by number,
/// and a missing number counts as 0, so 1.10.0 is newer than 1.9.3 and 1.4 equals 1.4.0. A pre-release such as
/// 1.4.0-beta is not a release version.
/// </summary>
internal sealed class ReleaseVersion : IComparable<ReleaseVersion>
{
    private const int MaxParts = 4;
    // Nine digits always fit in an int.
    private const int MaxDigits = 9;
    private readonly ImmutableArray<int> _parts;

    private ReleaseVersion(ImmutableArray<int> parts) => _parts = parts;

    /// <summary>The running pSyCo's version: the one source for every place that shows, sends or compares it.</summary>
    internal static ReleaseVersion Running { get; } = ReadRunning();

    /// <summary>The running version as About and the diagnostic report show it, such as "1.3.2 (4fe0d90)".</summary>
    internal static string RunningText => TextOf(typeof(ReleaseVersion).Assembly);

    /// <summary>Reads a release tag such as "v1.4.0" or "1.4.0"; null for a pre-release or a tag that is not a version.</summary>
    internal static ReleaseVersion? TryParse(string? tag)
    {
        if (string.IsNullOrEmpty(tag))
            return null;
        var pieces = (tag is ['v' or 'V', .. var rest] ? rest : tag).Split('.');
        if (pieces.Length > MaxParts)
            return null;
        var parts = ImmutableArray.CreateBuilder<int>(pieces.Length);
        foreach (var piece in pieces)
        {
            if (piece.Length is 0 or > MaxDigits || !piece.All(char.IsAsciiDigit))
                return null;
            parts.Add(int.Parse(piece, CultureInfo.InvariantCulture));
        }
        return new(parts.MoveToImmutable());
    }

    /// <summary>
    /// An assembly's version as About shows it. The build writes the release number, then "+" and the source commit;
    /// seven characters of the commit name it.
    /// </summary>
    internal static string TextOf(Assembly assembly)
    {
        var version = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?? assembly.GetName().Version?.ToString() ?? Strings.Get("start", "version_unknown");
        return version.Split('+') is [var number, { Length: > 7 } commit] ? $"{number} ({commit[..7]})" : version;
    }

    public int CompareTo(ReleaseVersion? other)
    {
        if (other is null)
            return 1;
        for (var index = 0; index < Math.Max(_parts.Length, other._parts.Length); index++)
        {
            var difference = PartAt(index).CompareTo(other.PartAt(index));
            if (difference != 0)
                return difference;
        }
        return 0;
    }

    internal bool IsNewerThan(ReleaseVersion other) => CompareTo(other) > 0;

    public override string ToString() => string.Join('.', _parts);

    private int PartAt(int index) => index < _parts.Length ? _parts[index] : 0;

    private static ReleaseVersion ReadRunning()
    {
        var assembly = typeof(ReleaseVersion).Assembly;
        var text = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? string.Empty;
        return TryParse(text.Split('+')[0].Split('-')[0]) ?? TryParse(assembly.GetName().Version?.ToString(3)) ?? new([0]);
    }
}
