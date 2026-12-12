using Syno.Files;
using Syno.SyCo.Models;
using Syno.SyCo.ViewModels;

/// <summary>Select duplicates on rows the check makes. A whole group marked would let F8 delete every copy of a file.</summary>
static class DuplicateSelectionChecks
{
    private static readonly DateTimeOffset Time = new(2026, 1, 2, 3, 4, 5, TimeSpan.Zero);

    internal static void Check()
    {
        var oldest = Row(@"D:\a", "x.bin", 1, Time, 100);
        var newest = Row(@"D:\b", "x.bin", 1, Time.AddDays(2), 100);
        var middle = Row(@"D:\c", "x.bin", 1, Time.AddDays(1), 100);
        var firstTie = Row(@"D:\a", "y.bin", 2, Time, 50);
        var secondTie = Row(@"D:\b", "y.bin", 2, Time, 50);
        var unknownTime = Row(@"D:\a", "z.bin", 3, null, 10);
        var knownTime = Row(@"D:\b", "z.bin", 3, Time, 10);
        // The other copies of this group are hidden files that the panel does not show.
        var alone = Row(@"D:\a", "w.bin", 4, Time, 5);
        EntryRow[] rows = [oldest, newest, middle, firstTie, secondTie, unknownTime, knownTime, alone];

        var byNewest = DuplicateSelection.Choose(rows, new DuplicateKeep.Newest());
        Require(byNewest.Marks.ToHashSet().SetEquals([oldest, middle, secondTie, unknownTime]) && KeepsOneOfEach(rows, byNewest),
            "Keep the newest marked the newest copy, more than one copy of equal ones, or a whole group.");
        Require(byNewest.Describe() == "Selected 4 of 8 files in 3 groups · 260 B",
            "Select duplicates did not say how many files it marked, in how many groups, and what deleting them frees.");

        var inFolder = DuplicateSelection.Choose(rows, new DuplicateKeep.InFolder(@"D:\b\"));
        Require(inFolder.Marks.ToHashSet().SetEquals([oldest, middle, firstTie, unknownTime]) && KeepsOneOfEach(rows, inFolder),
            "Keep the copies in a folder marked a copy in that folder, or a group with no copy there lost its newest.");

        CheckMask();
        CheckSize();
    }

    /// <summary>A mask that matches every copy of a group must still leave one of them.</summary>
    private static void CheckMask()
    {
        var original = Row(@"D:\a", "photo.jpg", 1, Time, 100);
        var numbered = Row(@"D:\b", "photo (1).jpg", 1, Time.AddDays(1), 100);
        var olderMatch = Row(@"D:\a", "x (1).txt", 2, Time, 10);
        var newerMatch = Row(@"D:\b", "x (1).txt", 2, Time.AddDays(1), 10);
        var first = Row(@"D:\a", "doc.txt", 3, Time, 5);
        var second = Row(@"D:\b", "doc.txt", 3, Time, 5);
        EntryRow[] rows = [original, numbered, olderMatch, newerMatch, first, second];

        var byMask = DuplicateSelection.Choose(rows, new DuplicateKeep.Unmatched(NameMask.Parse("*(1)*")!));
        Require(byMask.Marks.ToHashSet().SetEquals([numbered, olderMatch]) && KeepsOneOfEach(rows, byMask),
            "Select by mask did not mark the matching names, or marked a group whose every name matches whole.");
    }

    /// <summary>A search by name alone groups files of different sizes; equal sizes fall to the newest copy.</summary>
    private static void CheckSize()
    {
        var small = Row(@"D:\a", "s.bin", 1, Time, 10);
        var large = Row(@"D:\b", "s.bin", 1, Time, 30);
        var medium = Row(@"D:\c", "s.bin", 1, Time, 20);
        var older = Row(@"D:\a", "e.bin", 2, Time, 5);
        var newer = Row(@"D:\b", "e.bin", 2, Time.AddDays(1), 5);
        EntryRow[] rows = [small, large, medium, older, newer];

        var byLargest = DuplicateSelection.Choose(rows, new DuplicateKeep.Largest());
        Require(byLargest.Marks.ToHashSet().SetEquals([small, medium, older]) && KeepsOneOfEach(rows, byLargest),
            "Keep the largest marked the largest copy, or did not keep the newest of copies of one size.");
        var bySmallest = DuplicateSelection.Choose(rows, new DuplicateKeep.Smallest());
        Require(bySmallest.Marks.ToHashSet().SetEquals([large, medium, older]) && KeepsOneOfEach(rows, bySmallest),
            "Keep the smallest marked the smallest copy, or did not keep the newest of copies of one size.");
    }

    private static bool KeepsOneOfEach(EntryRow[] rows, DuplicateSelection selection)
    {
        var marked = selection.Marks.ToHashSet();
        return rows.Cast<DuplicateRow>().GroupBy(static row => row.Group).All(group => group.Any(row => !marked.Contains(row)));
    }

    private static DuplicateRow Row(string folder, string name, int group, DateTimeOffset? modified, long size) =>
        new(new FolderEntry(name, FileAttributes.Normal, size, modified), folder, string.Empty, group);

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
