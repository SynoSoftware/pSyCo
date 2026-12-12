using Syno.Files;
using Syno.SyCo.Models;

namespace Syno.SyCo.ViewModels;

/// <summary>Which copies of each group of duplicates Select duplicates leaves unmarked.</summary>
internal abstract record DuplicateKeep
{
    private DuplicateKeep() { }

    /// <summary>The copy with the latest modified time; of equal ones, the first in the list.</summary>
    internal sealed record Newest : DuplicateKeep;

    /// <summary>The copy with the earliest modified time; of equal ones, the first in the list.</summary>
    internal sealed record Oldest : DuplicateKeep;

    /// <summary>The largest copy; of equal ones, the newest. Copies differ in size only where the search compared the
    /// name alone.</summary>
    internal sealed record Largest : DuplicateKeep;

    /// <summary>The smallest copy; of equal ones, the newest.</summary>
    internal sealed record Smallest : DuplicateKeep;

    internal sealed record FirstByPath : DuplicateKeep;

    /// <summary>Every copy in <paramref name="Folder"/> and its subfolders; a group with none there keeps its newest.</summary>
    internal sealed record InFolder(string Folder) : DuplicateKeep;

    /// <summary>Every copy whose name <paramref name="Mask"/> does not match, so the matching names are marked; a group
    /// whose every name matches keeps its newest.</summary>
    internal sealed record Unmatched(NameMask Mask) : DuplicateKeep;
}

/// <summary>The marks of Select duplicates: in each group, every copy but the ones it keeps, so no group is ever
/// marked whole. It marks only; the person deletes with F8.</summary>
/// <param name="Files">The copies the rows show.</param>
/// <param name="Groups">The groups that have a marked copy.</param>
/// <param name="Bytes">The size of the marked copies, which deleting them frees.</param>
internal sealed record DuplicateSelection(IReadOnlyList<EntryRow> Marks, int Files, int Groups, ulong Bytes)
{
    internal string Describe() =>
        Strings.FormatCount("panel", "duplicates_marked", Groups, Marks.Count, Files, ByteSize.Format(Bytes));

    /// <param name="rows">The rows the panel shows; the copies of one group need not stand together.</param>
    internal static DuplicateSelection Choose(IReadOnlyList<EntryRow> rows, DuplicateKeep keep)
    {
        Dictionary<int, List<DuplicateRow>> groups = [];
        List<List<DuplicateRow>> ordered = [];
        foreach (var row in rows)
        {
            if (row is not DuplicateRow copy)
                continue;
            if (!groups.TryGetValue(copy.Group, out var group))
            {
                groups.Add(copy.Group, group = []);
                ordered.Add(group);
            }
            group.Add(copy);
        }

        List<EntryRow> marks = [];
        int files = 0, markedGroups = 0;
        ulong bytes = 0;
        foreach (var copies in ordered)
        {
            files += copies.Count;
            var kept = Kept(copies, keep);
            var before = marks.Count;
            foreach (var copy in copies)
            {
                if (kept.Contains(copy))
                    continue;
                marks.Add(copy);
                bytes += copy.Size ?? 0;
            }
            if (marks.Count > before)
                markedGroups++;
        }
        return new(marks, files, markedGroups, bytes);
    }

    /// <returns>At least one of <paramref name="copies"/>.</returns>
    private static HashSet<DuplicateRow> Kept(List<DuplicateRow> copies, DuplicateKeep keep)
    {
        Func<DuplicateRow, bool>? stays = keep switch
        {
            DuplicateKeep.InFolder inFolder => copy => IsAtOrBelow(Path.TrimEndingDirectorySeparator(inFolder.Folder), copy.Folder),
            DuplicateKeep.Unmatched unmatched => copy => !unmatched.Mask.Matches(copy.Name),
            _ => null
        };
        if (stays is not null)
        {
            HashSet<DuplicateRow> staying = [.. copies.Where(stays)];
            if (staying.Count > 0)
                return staying;
            keep = new DuplicateKeep.Newest();
        }

        var best = copies[0];
        foreach (var copy in copies)
        {
            var better = keep switch
            {
                DuplicateKeep.Newest => IsNewer(copy, best),
                DuplicateKeep.Oldest => copy.Modified is { } time && (best.Modified is not { } kept || time < kept),
                DuplicateKeep.Largest => copy.Size is { } size && (best.Size is not { } kept || size > kept || size == kept && IsNewer(copy, best)),
                DuplicateKeep.Smallest => copy.Size is { } size && (best.Size is not { } kept || size < kept || size == kept && IsNewer(copy, best)),
                _ => string.Compare(Path.Join(copy.Folder, copy.Name), Path.Join(best.Folder, best.Name),
                    StringComparison.OrdinalIgnoreCase) < 0
            };
            if (better)
                best = copy;
        }
        return [best];
    }

    private static bool IsNewer(DuplicateRow copy, DuplicateRow than) =>
        copy.Modified is { } time && (than.Modified is not { } kept || time > kept);

    private static bool IsAtOrBelow(string folder, string path) =>
        path.StartsWith(folder, StringComparison.OrdinalIgnoreCase) &&
        (path.Length == folder.Length || path[folder.Length] == '\\' || folder.EndsWith('\\'));
}
