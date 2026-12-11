using System.Globalization;

namespace Syno.SyCo.Models;

/// <summary>
/// The Search page's filters, as gozler-ui's filter pane holds them. Each group except Location is one clause of
/// search text, which <see cref="ViewModels.Search"/> parses apart from the typed text and adds to it, so a typed
/// unclosed quote or <c>|</c> never changes what a filter means. A group at its first choice adds nothing.
/// </summary>
internal sealed record SearchFilters
{
    internal static readonly SearchFilters None = new();

    /// <summary>The folder the search stays in; null searches everywhere.</summary>
    internal string? Location { get; init; }

    /// <summary>Only the entries directly in <see cref="Location"/>, not those in its subfolders.</summary>
    internal bool DirectChildren { get; init; }

    internal KindFilter Kind { get; init; }
    internal ModifiedFilter Modified { get; init; }

    /// <summary>The first and last day of the custom range, used while <see cref="Modified"/> is Custom.
    /// Either may be open.</summary>
    internal DateOnly? ModifiedFrom { get; init; }

    internal DateOnly? ModifiedTo { get; init; }
    internal SizeFilter Size { get; init; }

    /// <summary>The smallest and largest size of the custom range, in <see cref="SizeUnit"/>, used while
    /// <see cref="Size"/> is Custom. Either may be open.</summary>
    internal ulong? MinimumSize { get; init; }

    internal ulong? MaximumSize { get; init; }
    internal SizeUnit SizeUnit { get; init; } = SizeUnit.Megabytes;
    internal AttributeFilter Attribute { get; init; }

    internal bool IsDirectChildren => Location is not null && DirectChildren;

    internal bool IsClear => Location is null && Clauses.Length == 0;

    /// <summary>The filters other than Location, as search text, such as "folder: dm:today size:large".</summary>
    internal string Clauses => string.Join(' ', new[] { KindClause, ModifiedClause, SizeClause, AttributeClause }.OfType<string>());

    /// <summary>Every filter as search text that a person could type, Location first.</summary>
    internal string Text
    {
        get
        {
            if (Location is not { } folder)
                return Clauses;
            var quoted = folder.Contains(' ') ? $"\"{folder}\"" : folder;
            var location = (IsDirectChildren ? "parent:" : "ancestor:") + quoted;
            return Clauses.Length == 0 ? location : $"{location} {Clauses}";
        }
    }

    private string? KindClause => Kind switch
    {
        KindFilter.Folders => "folder:",
        KindFilter.Files => "file:",
        KindFilter.Audio => "audio:",
        KindFilter.Archives => "zip:",
        KindFilter.Documents => "doc:",
        KindFilter.Executables => "exe:",
        KindFilter.Pictures => "pic:",
        KindFilter.Videos => "video:",
        _ => null
    };

    private string? ModifiedClause => Modified switch
    {
        ModifiedFilter.Today => "dm:today",
        ModifiedFilter.Yesterday => "dm:yesterday",
        ModifiedFilter.Last7Days => "dm:last7days",
        ModifiedFilter.Last30Days => "dm:last30days",
        ModifiedFilter.Last365Days => "dm:last365days",
        ModifiedFilter.Custom => Range("dm:", Day(ModifiedFrom), Day(ModifiedTo)),
        _ => null
    };

    private string? SizeClause => Size switch
    {
        SizeFilter.AnySize => null,
        SizeFilter.Custom => Range("size:", Amount(MinimumSize), Amount(MaximumSize)),
        _ => "size:" + Size.ToString().ToLowerInvariant()
    };

    private string? AttributeClause => Attribute switch
    {
        AttributeFilter.Hidden => "attrib:h",
        AttributeFilter.NotHidden => "!attrib:h",
        AttributeFilter.System => "attrib:s",
        AttributeFilter.NotSystem => "!attrib:s",
        AttributeFilter.ReadOnly => "attrib:r",
        AttributeFilter.NotReadOnly => "!attrib:r",
        AttributeFilter.Link => "attrib:l",
        AttributeFilter.NotLink => "!attrib:l",
        AttributeFilter.Compressed => "attrib:c",
        AttributeFilter.NotCompressed => "!attrib:c",
        AttributeFilter.Encrypted => "attrib:e",
        AttributeFilter.NotEncrypted => "!attrib:e",
        _ => null
    };

    private static string? Range(string function, string? first, string? last) => (first, last) switch
    {
        (null, null) => null,
        (_, null) => $"{function}>={first}",
        (null, _) => $"{function}<={last}",
        _ => $"{function}{first}..{last}"
    };

    private static string? Day(DateOnly? day) => day?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private string? Amount(ulong? size) => size is { } amount
        ? amount.ToString(CultureInfo.InvariantCulture) + SizeUnit switch
        {
            SizeUnit.Kilobytes => "kb",
            SizeUnit.Gigabytes => "gb",
            _ => "mb"
        }
        : null;
}
