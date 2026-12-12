using System.Collections.Immutable;

namespace Syno.SyCo.Models;

/// <summary>
/// Which items of Search's row menu show, as gozler-ui's Context menu page decides it. The setting is about the menu
/// only: a hidden item still runs from its key, the inspector's buttons and Enter.
/// </summary>
internal static class RowMenu
{
    /// <param name="entries">The menu's items in its order; null for a separator.</param>
    /// <param name="shift">Shift is down as the menu opens.</param>
    /// <param name="folder">The row the menu acts on is a folder, so Open (folders) applies and Open (files) does not.</param>
    /// <returns>Whether each entry shows. A separator shows only between two shown items, and once between them. With
    /// no item shown, every entry is hidden and the menu does not open.</returns>
    internal static bool[] Shown(IReadOnlyList<SearchMenuItem?> entries,
        ImmutableDictionary<SearchMenuItem, MenuItemVisibility> choices, bool shift, bool folder)
    {
        var shown = new bool[entries.Count];
        var hasShownItem = false;
        int? separator = null;
        for (var position = 0; position < entries.Count; position++)
        {
            if (entries[position] is not { } item)
            {
                if (hasShownItem)
                    separator = position;
                continue;
            }
            if (!Applies(item, folder) || !Shows(choices.GetValueOrDefault(item), shift))
                continue;
            if (separator is { } before)
                shown[before] = true;
            separator = null;
            shown[position] = true;
            hasShownItem = true;
        }
        return shown;
    }

    private static bool Applies(SearchMenuItem item, bool folder) => item switch
    {
        SearchMenuItem.OpenFolders => folder,
        SearchMenuItem.OpenFiles => !folder,
        _ => true
    };

    private static bool Shows(MenuItemVisibility visibility, bool shift) => visibility switch
    {
        MenuItemVisibility.Shown => true,
        MenuItemVisibility.WithShift => shift,
        _ => false
    };
}
