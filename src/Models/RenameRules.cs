using System.Collections.Immutable;
using Syno.Files;

namespace Syno.SyCo.Models;

/// <summary>The values of one Multi-Rename rule, as the engine takes them. <see cref="Default"/> holds gozler-ui's defaults.</summary>
internal sealed record RenameFields(string Name, string Extension, string Search, string Replacement,
    bool MatchCase, bool FirstOnly, bool IncludeExtension, bool RegularExpression, bool WholeName,
    RenameCase Case, long Start, long Step, int? Digits)
{
    internal static RenameFields Default { get; } = new("[N]", "[E]", string.Empty, string.Empty,
        MatchCase: false, FirstOnly: false, IncludeExtension: true, RegularExpression: false, WholeName: false,
        RenameCase.Unchanged, Start: 1, Step: 1, Digits: 1);

    internal RenameMasks Masks => new(Name, Extension);
    internal RenameCounter Counter => new(Start, Step, Digits);

    internal RenameTransform Transform => new(Search.Length == 0 ? null : new RenameReplace(Search, Replacement)
    {
        MatchCase = MatchCase,
        FirstOnly = FirstOnly,
        IncludeExtension = IncludeExtension,
        RegularExpression = RegularExpression,
        WholeName = WholeName && RegularExpression,
    }, Case);
}

internal sealed record SavedRename(string Name, RenameFields Fields);

/// <summary>
/// The rules Multi-Rename keeps across restarts: the saved renames, by name in alphabetical order as Total Commander
/// lists them, and the last texts of the name, extension, Search for and Replace with boxes, newest first.
/// </summary>
internal sealed record RenameRules
{
    internal const int HistoryLimit = 20;
    internal const int SavedLimit = 200;
    internal const int NameLimit = 100;

    /// <summary>Two saved renames whose names differ only in case are one, as Total Commander's are.</summary>
    internal static StringComparer NameComparer => StringComparer.CurrentCultureIgnoreCase;

    internal ImmutableArray<SavedRename> Saved { get; init; } = [];
    internal ImmutableArray<string> NameMasks { get; init; } = [];
    internal ImmutableArray<string> ExtensionMasks { get; init; } = [];
    internal ImmutableArray<string> Searches { get; init; } = [];
    internal ImmutableArray<string> Replacements { get; init; } = [];

    internal SavedRename? Find(string name) => Saved.FirstOrDefault(saved => NameComparer.Equals(saved.Name, name));

    /// <summary>Saves the fields under the name, in place of a saved rename of that name.</summary>
    internal RenameRules Save(string name, RenameFields fields) =>
        this with { Saved = Sort(Saved.RemoveAll(saved => NameComparer.Equals(saved.Name, name)).Add(new(name, fields))) };

    internal RenameRules Delete(string name) =>
        this with { Saved = Saved.RemoveAll(saved => NameComparer.Equals(saved.Name, name)) };

    /// <summary>Puts the texts of the four boxes first in their histories, as Rename does.</summary>
    internal RenameRules Remember(RenameFields fields) => this with
    {
        NameMasks = Remember(NameMasks, fields.Name),
        ExtensionMasks = Remember(ExtensionMasks, fields.Extension),
        Searches = Remember(Searches, fields.Search),
        Replacements = Remember(Replacements, fields.Replacement),
    };

    /// <summary>Takes one text out of one box's history, as Shift+Delete in its open list does.</summary>
    internal RenameRules Forget(RenameField box, string text) => box switch
    {
        RenameField.Name => this with { NameMasks = NameMasks.Remove(text, StringComparer.Ordinal) },
        RenameField.Extension => this with { ExtensionMasks = ExtensionMasks.Remove(text, StringComparer.Ordinal) },
        RenameField.Search => this with { Searches = Searches.Remove(text, StringComparer.Ordinal) },
        _ => this with { Replacements = Replacements.Remove(text, StringComparer.Ordinal) },
    };

    internal bool HoldsSameHistories(RenameRules other) =>
        NameMasks.SequenceEqual(other.NameMasks) && ExtensionMasks.SequenceEqual(other.ExtensionMasks) &&
        Searches.SequenceEqual(other.Searches) && Replacements.SequenceEqual(other.Replacements);

    internal static ImmutableArray<SavedRename> Sort(ImmutableArray<SavedRename> saved) =>
        saved.Sort(static (a, b) => NameComparer.Compare(a.Name, b.Name));

    private static ImmutableArray<string> Remember(ImmutableArray<string> history, string text)
    {
        if (text.Length == 0)
            return history;
        var remembered = history.Remove(text, StringComparer.Ordinal).Insert(0, text);
        return remembered.Length > HistoryLimit ? ImmutableArray.Create(remembered, 0, HistoryLimit) : remembered;
    }
}
