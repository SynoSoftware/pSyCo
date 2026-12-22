using System.Collections.Immutable;
using Syno.Files;
using Syno.Index;
using Syno.SyCo;
using Syno.SyCo.ViewModels;

/// <summary>When items in use are freed without a question, and what the Unlock dialog proposes. A wrong answer here loses
/// unsaved work or stops a service that nobody chose to stop.</summary>
static class UnlockChecks
{
    private const string Folder = @"C:\Work";
    private static readonly ImmutableArray<BlockedEntry> Items =
        [new(@"C:\Work\Plan.pdf", @"C:\Work\Plan.pdf", IsInUse: true), new(@"C:\Work\Shop.mdf", @"C:\Work\Shop.mdf", IsInUse: true)];

    internal static void Check()
    {
        var reader = Program(1, HolderKind.App, writes: false, 0);
        var writer = Program(2, HolderKind.App, writes: true, 0);
        var service = Program(3, HolderKind.Service, writes: true, 0, 1);

        Check(Found(reader).IsDirect, "A program that only reads an item did not let the button finish at once.");
        Check(!Found(writer).IsDirect && !Found(reader, writer).IsDirect && !Found(service).IsDirect,
            "The button would take an item from a program that can write to it, or stop a service, without a question.");
        Check(!Found(reader with { NeedsAdministrator = true }).IsDirect, "The button hid that Windows will ask for permission.");
        Check(new ItemsInUse(Items, new([reader], Unseen: 8, IsLate: false, IndexFailure: null)).IsDirect,
            "The programs that Windows always protects took the one-click button away.");
        Check(!new ItemsInUse(Items, new([reader], Unseen: 1, IsLate: false, IndexFailureKind.Unavailable)).IsDirect,
            "The button did not say that the index service was missing from the search.");

        var plan = new UnlockPlan(new ItemsInUse(Items), Folder);
        plan.Show(Found(writer, service));
        var (writing, serving) = (plan.Rows[0], plan.Rows[1]);
        Check(writing is { IsChecked: true, Way: ReleaseWay.Close } && serving is { IsChecked: false, Way: ReleaseWay.Stop },
            "The dialog did not propose to close the program that can save, or proposed to stop a service.");
        Check(!plan.CanAct, "The dialog would close a program while a service still keeps its only item in use.");
        serving.IsChecked = true;
        Check(plan is { CanAct: true, Stays.Length: 0 }, "The dialog did not count the items that the checked programs free.");
        Check(writing.ToString() == writer.Name, "Narrator would read a row's type instead of the program's name.");
        writing.IsChecked = false;
        Check(plan.CanAct && plan.Stays.Length != 0, "The dialog did not say that an item of an unchecked program stays.");
    }

    private static ItemsInUse Found(params ImmutableArray<Holder> holders) => new(Items, new(holders, Unseen: 0, IsLate: false, IndexFailure: null));

    private static Holder Program(uint id, HolderKind kind, bool writes, params int[] items) => new(new(id, $"program{id}"), $"Program {id}",
        null, kind, [.. items.Select(item => new Hold(item, Items[item].Path, IsFolder: false, HoldUse.Open, writes,
            new HeldFile(Items[item].Path, [])))]) { HasWindow = true };

    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
