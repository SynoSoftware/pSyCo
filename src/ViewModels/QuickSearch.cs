using Syno.SyCo.Models;

namespace Syno.SyCo.ViewModels;

/// <summary>
/// Typing in a panel. Quick search moves the focus to the first shown entry whose name starts with the typed
/// text; the quick filter (Ctrl+S) hides the entries whose names do not contain it. One text serves both, so
/// Ctrl+S during a quick search filters by what is already typed. A character after which no name would match
/// is not added, so the text always matches something.
/// </summary>
/// <remarks>Each keystroke reads the shown rows once and copies none of them, whatever the panel's order.</remarks>
internal sealed class QuickSearch(Tab tab)
{
    internal QuickSearchMode Mode { get; private set; }
    internal string Text { get; private set; } = string.Empty;

    internal event EventHandler? Changed;

    /// <returns>The row to focus, or null when the focus stays where it is.</returns>
    internal EntryRow? Type(char character)
    {
        var text = Text + character;
        if (Mode == QuickSearchMode.Filter)
        {
            var filter = new RowFilter.Text(text);
            if (!tab.Rows.Any(filter.Shows))
                return null;
            tab.SetFilter(filter);
            Set(QuickSearchMode.Filter, text);
            return null;
        }

        if (Find(text, from: null, forward: true) is not { } row)
            return null;
        Set(QuickSearchMode.Jump, text);
        return row;
    }

    /// <summary>Removes the last character. A quick search that has no text left closes.</summary>
    /// <returns>The row to focus, or null when the focus stays where it is.</returns>
    internal EntryRow? Erase()
    {
        if (Text.Length == 0)
            return null;

        var text = Text[..^(Text.Length >= 2 && char.IsLowSurrogate(Text[^1]) ? 2 : 1)];
        if (Mode == QuickSearchMode.Filter)
        {
            tab.SetFilter(text.Length == 0 ? null : new RowFilter.Text(text));
            Set(QuickSearchMode.Filter, text);
            return null;
        }
        if (text.Length == 0)
        {
            Close();
            return null;
        }
        Set(QuickSearchMode.Jump, text);
        return Find(text, from: null, forward: true);
    }

    /// <summary>The next or the previous row of a quick search, as Up and Down move to.</summary>
    internal EntryRow? Step(EntryRow? focus, bool forward) =>
        Mode == QuickSearchMode.Jump && focus is not null ? Find(Text, focus, forward) : null;

    /// <summary>The first or the last shown row in the panel's order, where Down and End go from the `..` line.</summary>
    internal EntryRow? Edge(bool first) => Find(string.Empty, from: null, forward: first);

    /// <summary>Turns typing into the quick filter, which first shows the names that contain the text typed so far.</summary>
    internal void StartFilter()
    {
        if (Mode == QuickSearchMode.Filter)
            return;
        var text = Mode == QuickSearchMode.Jump ? Text : string.Empty;
        if (text.Length != 0)
            tab.SetFilter(new RowFilter.Text(text));
        Set(QuickSearchMode.Filter, text);
    }

    /// <summary>Ends typing. A quick filter stays applied, so the next command acts on the entries it shows.</summary>
    internal void Close() => Set(QuickSearchMode.Closed, string.Empty);

    /// <summary>Esc: ends typing, and a quick filter shows every entry again.</summary>
    internal void Cancel()
    {
        if (Mode == QuickSearchMode.Filter && tab.Filter is RowFilter.Text)
            tab.SetFilter(null);
        Close();
    }

    /// <summary>
    /// The first row in the panel's order whose name starts with <paramref name="text"/>; with
    /// <paramref name="from"/>, the nearest such row after it, or before it when <paramref name="forward"/> is false.
    /// </summary>
    private EntryRow? Find(string text, EntryRow? from, bool forward)
    {
        var rows = tab.Rows;
        var sort = tab.Sort;
        var fromIndex = -1;
        if (from is not null)
        {
            var position = 0;
            foreach (var row in rows)
            {
                if (ReferenceEquals(row, from))
                {
                    fromIndex = position;
                    break;
                }
                position++;
            }
            if (fromIndex < 0)
                return null;
        }

        EntryRow? best = null;
        var bestIndex = -1;
        var index = -1;
        foreach (var row in rows)
        {
            index++;
            if (!row.Name.StartsWith(text, StringComparison.OrdinalIgnoreCase))
                continue;
            if (from is not null &&
                (forward ? !Precedes(from, fromIndex, row, index) : !Precedes(row, index, from, fromIndex)))
                continue;
            if (best is null || (forward ? Precedes(row, index, best, bestIndex) : Precedes(best, bestIndex, row, index)))
            {
                best = row;
                bestIndex = index;
            }
        }
        return best;

        // The table orders equal keys by their place in the listing, in both directions.
        bool Precedes(EntryRow first, int firstIndex, EntryRow second, int secondIndex) =>
            (sort?.Compare(first, second) ?? 0) is var order && order != 0 ? order < 0 : firstIndex < secondIndex;
    }

    private void Set(QuickSearchMode mode, string text)
    {
        if (Mode == mode && Text == text)
            return;
        Mode = mode;
        Text = text;
        Changed?.Invoke(this, EventArgs.Empty);
    }
}
