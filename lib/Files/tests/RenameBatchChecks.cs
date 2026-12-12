using System.Collections.Immutable;
using System.Runtime.Versioning;
using Syno.Files;

[SupportedOSPlatform("windows")]
internal static class RenameBatchChecks
{
    internal static async Task RunAsync()
    {
        CheckOrder();
        var root = Directory.CreateTempSubdirectory("pSyCo-RenameBatch-");
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            await CheckBatchAsync(root.FullName, deadline.Token);
            await CheckInterruptedAsync(root.FullName, deadline.Token);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    private static void CheckOrder()
    {
        Require(Order((@"C:\t\1", @"C:\t\2", false), (@"C:\t\2", @"C:\t\3", false), (@"C:\t\3", @"C:\t\4", false)) is
            [{ Row: 2, Kind: RenameStepKind.Final }, { Row: 1, Kind: RenameStepKind.Final }, { Row: 0, Kind: RenameStepKind.Final }],
            "A shift must start at the name that nothing holds.");
        Require(Order((@"C:\t\a", @"C:\t\b", false), (@"C:\t\b", @"C:\t\a", false)) is
            [{ Row: 0, Kind: RenameStepKind.Temporary }, { Row: 1, Kind: RenameStepKind.Final }, { Row: 0, Kind: RenameStepKind.Final }],
            "A swap must move one entry to a temporary name first.");
        Require(Order((@"C:\t\a", @"C:\t\A", false)) is [{ Row: 0, Kind: RenameStepKind.Final }],
            "A change of case must rename the entry directly.");
        Require(Order((@"C:\t\a", @"C:\t\c", false), (@"C:\t\b", @"C:\t\c", false)) is
            [{ Row: 0, Kind: RenameStepKind.Final }, { Row: 1, Kind: RenameStepKind.NumberedTarget }],
            "The later of two equal destinations must get a number.");
        Require(Order((@"C:\t\D", @"C:\t\E", true), (@"C:\t\D\x", @"C:\t\D\y", false)) is
            [{ Row: 1, Kind: RenameStepKind.Final }, { Row: 0, Kind: RenameStepKind.Final }],
            "An entry inside a renamed folder must move before the folder.");
        Require(Order((@"C:\t\D", @"C:\t\E", true), (@"C:\t\x", @"C:\t\D\x", false)) is
            [{ Row: 1, Kind: RenameStepKind.Final }, { Row: 0, Kind: RenameStepKind.Final }],
            "An entry that moves into a renamed folder must move before the folder.");
        Require(Order((@"C:\t\A", @"C:\t\B\A", true), (@"C:\t\B", @"C:\t\A\B", true)) is
            [{ Row: 1, Kind: RenameStepKind.InsideSource }, { Row: 0, Kind: RenameStepKind.Final }],
            "Folders that would end inside each other must fail one of them instead of waiting forever.");

        static ImmutableArray<RenameStep> Order(params (string Source, string Destination, bool IsDirectory)[] rows) =>
            RenameOrder.Build([.. rows.Select(static row => new RenameTransition(row.Source, row.Destination, row.IsDirectory))]);
    }

    private static async Task CheckBatchAsync(string root, CancellationToken token)
    {
        var storage = Path.Join(root, "batch-recovery");
        var work = Directory.CreateDirectory(Path.Join(root, "batch")).FullName;
        foreach (var name in new[] { "a.txt", "b.txt", "c.txt", "d.txt", "e.txt", "x.txt", "y.txt", "z.txt" })
            File.WriteAllText(Path.Join(work, name), name);
        var folder = Directory.CreateDirectory(Path.Join(work, "F")).FullName;
        File.WriteAllText(Path.Join(folder, "f.txt"), "f.txt");

        ImmutableArray<RenameRow> rows =
        [
            Row(work, "a.txt"), Row(work, "b.txt"), Row(work, "c.txt"), Row(work, "F", FileAttributes.Directory),
            Row(folder, "f.txt"), Row(work, "x.txt"), Row(work, "y.txt"),
            Row(work, "e.txt") with { Entry = new("e.txt", FileAttributes.Normal, null, null, new(Guid.NewGuid(), 1)) },
            Row(work, "z.txt")
        ];
        ImmutableArray<RenameName> names =
        [
            new RenameName.Changed("b.txt"), new RenameName.Changed("a.txt"), new RenameName.Changed("d.txt"),
            new RenameName.Changed("G"), new RenameName.Changed("g.txt"), new RenameName.Changed(@"F\x.txt"),
            new RenameName.Changed(@"New\Sub\y.txt"), new RenameName.Changed("e2.txt"), new RenameName.Unchanged()
        ];

        var operations = (await FileOperations.OpenAsync(storage, cancellationToken: token)).Operations;
        try
        {
            using (var stopped = new CancellationTokenSource())
            {
                await stopped.CancelAsync();
                var report = await operations.StartRename(rows, names, stopped.Token).Completion.WaitAsync(token);
                Require(report is { Stopped: true, CanUndo: false } && report.Outcomes[0] is RenameOutcome.NotStarted &&
                    File.ReadAllText(Path.Join(work, "a.txt")) == "a.txt",
                    "A batch stopped before it starts must leave every entry and report each changed row as not started.");
            }

            var batch = await operations.StartRename(rows, names).Completion.WaitAsync(token);
            Require(batch is { Stopped: false, HoldsTemporary: false, RecoveryFailure: null, CanUndo: true } &&
                batch.Outcomes is
                [
                    RenameOutcome.Renamed { RelativePath: "b.txt" }, RenameOutcome.Renamed { RelativePath: "a.txt" },
                    RenameOutcome.Renamed { RelativePath: "d (2).txt" }, RenameOutcome.Renamed { RelativePath: "G" },
                    RenameOutcome.Renamed { RelativePath: "g.txt" }, RenameOutcome.Renamed { RelativePath: @"F\x.txt" },
                    RenameOutcome.Renamed { RelativePath: @"New\Sub\y.txt" },
                    RenameOutcome.Failed { Outcome: EntryEditOutcome.SourceChanged, RelativePath: null },
                    RenameOutcome.Unchanged
                ],
                "A batch must report the name each row got, numbering a name taken outside the batch.");
            Require(File.ReadAllText(Path.Join(work, "a.txt")) == "b.txt" && File.ReadAllText(Path.Join(work, "b.txt")) == "a.txt" &&
                File.ReadAllText(Path.Join(work, "d.txt")) == "d.txt" && File.ReadAllText(Path.Join(work, "d (2).txt")) == "c.txt" &&
                File.Exists(Path.Join(work, "G", "g.txt")) && File.Exists(Path.Join(work, "G", "x.txt")) &&
                File.Exists(Path.Join(work, "New", "Sub", "y.txt")) && File.Exists(Path.Join(work, "e.txt")) &&
                !Directory.Exists(folder),
                "The swap, the folder with its entries, the move into the renamed folder and the new folders must be on disk, " +
                "and the changed entry must keep its name.");
            Require(!Directory.EnumerateFiles(storage).Any(),
                "A finished batch must remove the record of its temporary names.");
            // A list of the entries follows them through the renames in order, as a panel of search results does.
            string[] before = [.. rows.Select(static row => Path.Join(row.Parent, row.Entry.Name))];
            var after = Follow(before, batch.Renames);
            Require(after[0] == Path.Join(work, "b.txt") && after[1] == Path.Join(work, "a.txt") &&
                after[4] == Path.Join(work, "G", "g.txt") && after[5] == Path.Join(work, "G", "x.txt") &&
                after[6] == Path.Join(work, "New", "Sub", "y.txt") && after[7] == before[7],
                "Following the batch's renames in order must lead to each entry's new path, through a swap and a renamed folder.");

            var undo = await operations.UndoRename(batch).Completion.WaitAsync(token);
            Require(Follow(after, undo.Renames).SequenceEqual(before),
                "Following the renames of Undo must lead each entry back to its old path, through a swap and a renamed folder.");
            Require(undo is { Stopped: false, HoldsTemporary: false } &&
                undo.Outcomes.Take(7).All(static result => result is RenameOutcome.Renamed) &&
                undo.Outcomes[7] is RenameOutcome.Unchanged && undo.Outcomes[8] is RenameOutcome.Unchanged,
                "Undo must reverse each rename of the batch and nothing else.");
            Require(File.ReadAllText(Path.Join(work, "a.txt")) == "a.txt" && File.ReadAllText(Path.Join(work, "b.txt")) == "b.txt" &&
                File.ReadAllText(Path.Join(work, "c.txt")) == "c.txt" && File.Exists(Path.Join(folder, "f.txt")) &&
                File.Exists(Path.Join(work, "x.txt")) && File.Exists(Path.Join(work, "y.txt")) &&
                !Directory.Exists(Path.Join(work, "G")) && Directory.Exists(Path.Join(work, "New", "Sub")),
                "Undo must restore every old name and leave the folders that the batch created.");
        }
        finally
        {
            await operations.ShutdownAsync();
        }
    }

    /// <returns>Each path after the renames: a renamed entry takes its new path, and an entry below a renamed folder
    /// keeps its place below it.</returns>
    private static string[] Follow(string[] paths, IEnumerable<RenamedPath> renames)
    {
        var current = paths.ToArray();
        foreach (var rename in renames)
        {
            for (var index = 0; index < current.Length; index++)
            {
                if (string.Equals(current[index], rename.From, StringComparison.OrdinalIgnoreCase))
                    current[index] = rename.To;
                else if (rename.IsDirectory && current[index].StartsWith(rename.From + "\\", StringComparison.OrdinalIgnoreCase))
                    current[index] = rename.To + current[index][rename.From.Length..];
            }
        }
        return current;
    }

    /// <summary>Writes the record that a batch leaves when the process ends during a swap.</summary>
    private static async Task CheckInterruptedAsync(string root, CancellationToken token)
    {
        var storage = Directory.CreateDirectory(Path.Join(root, "interrupted-recovery")).FullName;
        var swapped = Directory.CreateDirectory(Path.Join(root, "swapped")).FullName;
        var single = Directory.CreateDirectory(Path.Join(root, "single")).FullName;
        foreach (var name in new[] { "p.txt", "q.txt" })
            File.WriteAllText(Path.Join(swapped, name), name);
        File.WriteAllText(Path.Join(single, "r.txt"), "r.txt");

        var recovery = new OperationRecovery(storage);
        // p.txt and q.txt swap: p.txt is at its temporary name and q.txt already took p.txt.
        Interrupt(recovery, swapped, new(0, Identity(swapped, "p.txt"), Path.Join(swapped, "p.txt"), "~syco-1",
            Path.Join(swapped, "q.txt"), IsDirectory: false, Numbers: true));
        File.Move(Path.Join(swapped, "p.txt"), Path.Join(swapped, "~syco-1"));
        File.Move(Path.Join(swapped, "q.txt"), Path.Join(swapped, "p.txt"));
        // r.txt is at its temporary name and nothing took its old name.
        Interrupt(recovery, single, new(0, Identity(single, "r.txt"), Path.Join(single, "r.txt"), "~syco-1",
            Path.Join(single, "s.txt"), IsDirectory: false, Numbers: true));
        File.Move(Path.Join(single, "r.txt"), Path.Join(single, "~syco-1"));

        var opened = await FileOperations.OpenAsync(storage, cancellationToken: token);
        var operations = opened.Operations;
        try
        {
            Require(opened.Interrupted.Operations is [{ Kind: FileOperationKind.Rename }, { Kind: FileOperationKind.Rename }],
                "Both interrupted batches must be listed for recovery.");
            var interrupted = opened.Interrupted.Operations.ToDictionary(static operation => operation.Source, StringComparer.OrdinalIgnoreCase);

            var continued = await operations.ContinueRename(interrupted[swapped]).Completion.WaitAsync(token);
            Require(continued is { HoldsTemporary: false, Outcomes: [RenameOutcome.Renamed { RelativePath: "q.txt" }] } &&
                File.ReadAllText(Path.Join(swapped, "q.txt")) == "p.txt" && File.ReadAllText(Path.Join(swapped, "p.txt")) == "q.txt",
                "Continue must move the entry at its temporary name to its new name.");

            Require(await operations.DismissOperationAsync(interrupted[single].Id, token) == InterruptedDismissal.Dismissed &&
                File.ReadAllText(Path.Join(single, "r.txt")) == "r.txt" && !File.Exists(Path.Join(single, "~syco-1")),
                "Dismiss must return the entry at its temporary name to its old name.");
            Require((await operations.ReadInterruptedOperationsAsync(token)).Operations.IsEmpty,
                "Resolved batches must remove their records.");
        }
        finally
        {
            await operations.ShutdownAsync();
        }

        static void Interrupt(OperationRecovery recovery, string folder, OperationRecovery.StagedRename entry)
        {
            using var parent = ((EntryOpen.Opened)EntryHandle.OpenParent(folder)).Entry;
            var volume = OperationVolume.Read(parent);
            Require(parent.ReadIdentity(out var identity) == 0 && volume is not null, "Could not identify the test folder.");
            using var lease = recovery.PrepareRename(new(new(folder, identity), volume!.Id));
            Require(lease.BeforeChange(CancellationToken.None) is null && lease.SaveStaged(entry) is null,
                "Could not write the interrupted Multi-Rename record.");
        }

        static EntryIdentity Identity(string folder, string name)
        {
            using var parent = ((EntryOpen.Opened)EntryHandle.OpenParent(folder)).Entry;
            using var entry = ((EntryOpen.Opened)parent.OpenChild(name, EntryAccess.Inspect)).Entry;
            Require(entry.ReadIdentity(out var identity) == 0, "Could not identify a test file.");
            return identity;
        }
    }

    private static RenameRow Row(string parent, string name, FileAttributes attributes = FileAttributes.Normal) =>
        new(parent, new FolderEntry(name, attributes, null, null));

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
