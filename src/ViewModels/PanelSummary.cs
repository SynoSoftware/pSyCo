using Syno.SyCo.Models;

namespace Syno.SyCo.ViewModels;

/// <summary>
/// The text of a panel's status line: how many entries the panel lists or has marked, and their size.
/// It counts the listing once per listing and the marks once per change of the marks, so a cursor move costs nothing.
/// </summary>
internal sealed class PanelSummary
{
    private IReadOnlyList<EntryRow> _rows = [];
    private IReadOnlyList<object> _marks = [];
    private Tally _listed;
    private Tally _marked;
    private int _hidden;
    private RowFilter? _filter;

    /// <summary>While a filter is on, the line says which one, how many entries it hides and how to show them again.</summary>
    internal string Text => _filter switch
    {
        null => Describe(_listed, _marked),
        RowFilter.Marked => Strings.Format("panel", "filter_marked", Describe(_listed, _marked), _hidden),
        RowFilter.Equal => Strings.Format("panel", "filter_equal", Describe(_listed, _marked), _hidden),
        _ => Strings.Format("panel", "filter_text", Describe(_listed, _marked), _hidden)
    };

    /// <param name="hidden">The entries of the folder that <paramref name="filter"/> hides, so the line never passes for the whole folder.</param>
    internal void SetRows(IReadOnlyList<EntryRow> rows, int hidden, RowFilter? filter)
    {
        _rows = rows;
        _listed = Tally.Of(rows);
        _hidden = hidden;
        _filter = filter;
    }

    internal void SetMarks(IReadOnlyList<object> marks)
    {
        if (ReferenceEquals(_marks, marks))
            return;
        _marks = marks;
        _marked = Tally.Of(marks);
    }

    /// <summary>Counts again after folder sizes arrived for rows that are already listed.</summary>
    internal void RefreshSizes()
    {
        _listed = Tally.Of(_rows);
        _marked = Tally.Of(_marks);
    }

    /// <summary>
    /// A size that is not known never hides the sizes that are: "14 items · (3.4 GiB, 12 unknown)".
    /// </summary>
    internal static string Describe(Tally listed, Tally marked)
    {
        var counted = marked.Items == 0 ? listed : marked;
        var count = marked.Items != 0 ? Strings.Format("panel", "selected", marked.Items, listed.Items)
            : Strings.FormatCount("panel", "items", listed.Items);
        if (counted.Items == 0)
            return count;
        if (counted.Unknown == 0)
            return Strings.Format("panel", "count_size", count, ByteSize.Format(counted.Bytes));
        return counted.Unknown == counted.Items
            ? Strings.Format("panel", "count_unknown", count, counted.Unknown)
            : Strings.Format("panel", "count_size_unknown", count, ByteSize.Format(counted.Bytes), counted.Unknown);
    }

    /// <param name="Unknown">The entries, folders in practice, whose size is not read yet.</param>
    internal readonly record struct Tally(int Items, ulong Bytes, int Unknown)
    {
        internal static Tally Of(IReadOnlyList<object> rows)
        {
            ulong bytes = 0;
            var items = 0;
            var unknown = 0;
            for (var index = 0; index < rows.Count; index++)
            {
                if (rows[index] is not EntryRow row)
                    continue;
                items++;
                if (row.Size is { } size)
                    bytes += size;
                else
                    unknown++;
            }
            return new(items, bytes, unknown);
        }
    }
}
