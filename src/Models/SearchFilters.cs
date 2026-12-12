using System.Globalization;
using Syno.SyCo.ViewModels;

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
    internal AttributeFilters Attributes { get; init; }

    internal bool IsDirectChildren => Location is not null && DirectChildren;

    internal bool IsClear => Location is null && Clauses.Length == 0;

    /// <summary>The filters other than Location, as search text, such as "folder: dm:today size:large attrib:h".</summary>
    internal string Clauses =>
        string.Join(' ', new[] { KindClause, ModifiedClause, SizeClause }.OfType<string>().Concat(Attributes.Clauses));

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

    /// <summary>
    /// The filters to keep across restarts after the person changed the shown filters from <paramref name="shown"/>
    /// to these: each group the change touched takes its new choice, and every other group keeps its choice in
    /// <paramref name="saved"/>. So filters that a start request set stay out of the saved state until the person
    /// changes one, as in gozler-ui.
    /// </summary>
    internal SearchFilters SavedOver(SearchFilters shown, SearchFilters saved)
    {
        var modified = (Modified, ModifiedFrom, ModifiedTo) != (shown.Modified, shown.ModifiedFrom, shown.ModifiedTo);
        var size = (Size, MinimumSize, MaximumSize, SizeUnit) != (shown.Size, shown.MinimumSize, shown.MaximumSize, shown.SizeUnit);
        return new SearchFilters
        {
            Location = Location != shown.Location ? Location : saved.Location,
            DirectChildren = DirectChildren != shown.DirectChildren ? DirectChildren : saved.DirectChildren,
            Kind = Kind != shown.Kind ? Kind : saved.Kind,
            Modified = modified ? Modified : saved.Modified,
            ModifiedFrom = modified ? ModifiedFrom : saved.ModifiedFrom,
            ModifiedTo = modified ? ModifiedTo : saved.ModifiedTo,
            Size = size ? Size : saved.Size,
            MinimumSize = size ? MinimumSize : saved.MinimumSize,
            MaximumSize = size ? MaximumSize : saved.MaximumSize,
            SizeUnit = size ? SizeUnit : saved.SizeUnit,
            Attributes = Attributes != shown.Attributes ? Attributes : saved.Attributes
        };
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

/// <summary>
/// The Attributes group: each attribute of <see cref="Listed"/> is Any, Only or Exclude, as gozler-ui's six lists,
/// and each choice other than Any is one clause, so several attributes combine with AND.
/// </summary>
internal readonly record struct AttributeFilters
{
    /// <summary>The attributes the filter pane lists, in its order, with the letter that <c>attrib:</c> takes for each.</summary>
    internal static readonly (FileAttributes Attribute, char Letter)[] Listed =
    [
        (FileAttributes.Hidden, 'h'), (FileAttributes.System, 's'), (FileAttributes.ReadOnly, 'r'),
        (FileAttributes.ReparsePoint, 'l'), (FileAttributes.Compressed, 'c'), (FileAttributes.Encrypted, 'e')
    ];

    // Never share an attribute: With is the only way to set either.
    private readonly FileAttributes _only;
    private readonly FileAttributes _excluded;

    private AttributeFilters(FileAttributes only, FileAttributes excluded)
    {
        _only = only;
        _excluded = excluded;
    }

    internal AttributeChoice this[FileAttributes attribute] =>
        (_only & attribute) != 0 ? AttributeChoice.Only
        : (_excluded & attribute) != 0 ? AttributeChoice.Exclude
        : AttributeChoice.Any;

    internal AttributeFilters With(FileAttributes attribute, AttributeChoice choice) => new(
        choice == AttributeChoice.Only ? _only | attribute : _only & ~attribute,
        choice == AttributeChoice.Exclude ? _excluded | attribute : _excluded & ~attribute);

    /// <summary>One clause per attribute that is not Any, such as "attrib:h" and "!attrib:s".</summary>
    internal IEnumerable<string> Clauses
    {
        get
        {
            foreach (var (attribute, letter) in Listed)
            {
                var choice = this[attribute];
                if (choice != AttributeChoice.Any)
                    yield return (choice == AttributeChoice.Exclude ? "!attrib:" : "attrib:") + letter;
            }
        }
    }
}

/// <summary>
/// An item of the Location list: Everywhere when <paramref name="Folder"/> is null, an indexed volume by its mount, or
/// a folder the person chose.
/// </summary>
/// <param name="Volume">The state of the volume's index; null for Everywhere and for a chosen folder.</param>
internal sealed record SearchLocation(string? Folder, IndexDriveState? Volume = null);
