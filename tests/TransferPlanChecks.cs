using System.Collections.Immutable;
using System.Threading.Channels;
using Syno.Files;
using Syno.SyCo.ViewModels;

/// <summary>What the Copy dialog says before a transfer starts, and which entries it then takes.</summary>
static class TransferPlanChecks
{
    private const long GiB = 1L << 30;
    private static readonly KnownAmount None = new(0, 0);

    /// <summary>A number that is only partly known never reads as the whole number, and an unknown one never as nothing.</summary>
    internal static void CheckText()
    {
        var copy = Cost(ExistingFiles.UpdateNewer, new(82, 82), new(6, 6));
        Check(TransferText.Replaces(FileOperationKind.Copy, copy) == "82 older files, 6 newer stay" &&
              TransferText.Replaces(FileOperationKind.Move, copy) == "82 older files" &&
              TransferText.NotMoved(copy) == "6 newer files stay at the source",
            "The files that stay were not said, or a Move said them twice.");
        Check(TransferText.Replaces(FileOperationKind.Copy, Cost(ExistingFiles.UpdateNewer, new(82, null), new(6, null))) ==
              "At least 82 older files, 6 newer stay", "A partly known number was not said as the least.");
        Check(TransferText.Replaces(FileOperationKind.Copy, Cost(ExistingFiles.UpdateNewer, new(0, null), new(0, null))) ==
              "Older files, number not known" && TransferText.Replaces(FileOperationKind.Copy, null) == "—",
            "An unknown number read as nothing.");
        var mirror = new TransferCost(ExistingFiles.UpdateChanged, new(new(82, 82), new(6, 6), None, None), new(None, None, None, None), None);
        Check(TransferText.Replaces(FileOperationKind.Mirror, mirror) == "88 changed files, 6 newer · asks before deleting" &&
              TransferText.ReplacesNewer(mirror) && !TransferText.ReplacesNewer(copy), "A Mirror did not warn of the newer files that go.");
        Check(TransferText.Replaces(FileOperationKind.Copy, Cost(ExistingFiles.KeepBoth, None, new(6, 6))) == "Nothing, copies get a number" &&
              TransferText.NotMoved(Cost(ExistingFiles.KeepBoth, None, new(6, 6))) == "Nothing" &&
              TransferText.NotMoved(Cost(ExistingFiles.Ask, None, new(6, 6))) == "Depends on your answers",
            "A rule that replaces nothing was worded as one that does.");

        var drive = new TransferDrive("D:", 1000 * (ulong)GiB, 100 * (ulong)GiB, 50 * (ulong)GiB, null);
        Check(Uses(new(25 * GiB, 25 * GiB)) == ByteSize.Format(25 * GiB) + ", 2% of D:" &&
              Uses(new(GiB, GiB)) == ByteSize.Format(GiB) + ", <1% of D:" &&
              Uses(new(GiB, null)) == "At least " + ByteSize.Format(GiB) + ", <1% of D:" &&
              Uses(new(0, GiB)) == "Up to " + ByteSize.Format(GiB) + ", <1% of D:" &&
              Uses(new(0, null)) == "Not known" && Uses(new(-GiB, -GiB)) == "Nothing" &&
              Uses(new(60 * GiB, 60 * GiB)) == ByteSize.Format(60 * GiB) + ", " + ByteSize.Format(10 * GiB) + " too much",
            "The room that a transfer takes was worded wrongly.");

        string Uses(KnownAmount uses) => TransferText.Uses(Cost(ExistingFiles.UpdateNewer, None, None) with { Uses = uses, Drive = drive });
    }

    /// <summary>An entry that cannot go stays out and comes back when it can, and only the answer for the present destination counts.</summary>
    internal static async Task CheckAsync()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var root = Directory.CreateTempSubdirectory("pSyCo-TransferPlan-");
        var engine = new FileOperations();
        try
        {
            var source = root.CreateSubdirectory("source").FullName;
            var taken = root.CreateSubdirectory("taken").FullName;
            var empty = root.CreateSubdirectory("empty").FullName;
            var entries = ImmutableArray.CreateBuilder<FolderEntry>();
            foreach (var name in new[] { "a.txt", "clash", "c.txt" })
            {
                var file = new FileInfo(Path.Join(source, name));
                File.WriteAllText(file.FullName, name);
                entries.Add(new(name, FileAttributes.Normal, file.Length, file.LastWriteTimeUtc));
            }
            File.WriteAllText(Path.Join(taken, "a.txt"), "old");
            File.SetLastWriteTimeUtc(Path.Join(taken, "a.txt"), DateTime.UtcNow.AddDays(-1));
            Directory.CreateDirectory(Path.Join(taken, "clash"));

            var questions = Channel.CreateUnbounded<(TransferSelection Selection, TaskCompletionSource<TransferAnswer> Answer)>();
            var folder = new FolderReference(source);
            var prompt = new TransferPrompt(FileOperationKind.Copy, folder, entries.ToImmutable(), taken)
            {
                Sources = [new SourceFolder(folder, entries.ToImmutable())],
                // It answers also after it was cancelled, as a read that was already done.
                ReadFacts = (selection, _) =>
                {
                    var answer = new TaskCompletionSource<TransferAnswer>(TaskCreationOptions.RunContinuationsAsynchronously);
                    questions.Writer.TryWrite((selection, answer));
                    return answer.Task;
                }
            };
            var plan = new TransferPlan(prompt, ExistingFiles.UpdateNewer, defaultVerify: false);
            var opening = plan.OpenAsync();
            var first = await questions.Reader.ReadAsync(deadline.Token);
            plan.Include([plan.Rows[2]], false);
            Check(plan.CanStart && plan.Title == "Copy 2 of 3 items" && plan.Cost is null &&
                  Names(plan) is ["a.txt", "clash"] && plan.ToOptions() is TransferOptions.Items { Cost: null, Claim: null, Unticked: [2] },
                "A Copy could not start before its cost was known, or did not take exactly what was ticked.");

            first.Answer.SetResult(new(await ReadAsync(first.Selection), "Copy Other"));
            await opening.WaitAsync(deadline.Token);
            Check(!plan.Rows[1].CanGo && plan.Rows[1].Existing == "A folder has this name" && plan.Rows[0].Existing == "An older file" &&
                  plan.Title == "Copy 1 of 3 items" && Names(plan) is ["a.txt"] && plan is { CanStart: true, WaitsFor: "Copy Other", CanRunNow: true } &&
                  TransferText.Replaces(plan.Kind, plan.Cost) == "1 older file", "An entry that cannot go was taken, or the others were not.");
            plan.Include([plan.Rows[0]], false);
            Check(!plan.CanStart && plan.Blocker is not null, "A Copy that takes nothing could start.");
            plan.Include([plan.Rows[0]], true);

            plan.SetDestination(empty + Path.DirectorySeparatorChar);
            Check(plan.CanStart && Names(plan) is ["a.txt", "clash"], "The answer for an older destination kept an entry out.");
            var second = await questions.Reader.ReadAsync(deadline.Token);
            plan.SetDestination(taken + Path.DirectorySeparatorChar);
            var third = await questions.Reader.ReadAsync(deadline.Token);
            plan.SetDestination(empty + Path.DirectorySeparatorChar);
            var fourth = await questions.Reader.ReadAsync(deadline.Token);
            var shown = Channel.CreateUnbounded<string>();
            plan.Changed += () => shown.Writer.TryWrite(plan.WaitsFor);
            var (lateThird, lateSecond) = (await ReadAsync(third.Selection), await ReadAsync(second.Selection));
            fourth.Answer.SetResult(new(await ReadAsync(fourth.Selection), "Copy Fourth"));
            Check(await shown.Reader.ReadAsync(deadline.Token) == "Copy Fourth", "The answer for the present destination was not shown.");
            // An answer for an older destination must change nothing, also when it is the last one that comes.
            third.Answer.SetResult(new(lateThird, "Copy Third"));
            second.Answer.SetResult(new(lateSecond, "Copy Second"));
            using (var late = new CancellationTokenSource(TimeSpan.FromMilliseconds(200)))
            {
                try
                {
                    await shown.Reader.ReadAsync(late.Token);
                    throw new InvalidOperationException("An answer for an older destination was shown.");
                }
                catch (OperationCanceledException) when (late.IsCancellationRequested)
                {
                }
            }
            Check(plan.Rows[1].CanGo && plan.Rows[1].IsWanted && !plan.Rows[2].IsWanted && plan.Title == "Copy 2 of 3 items" &&
                  plan.WaitsFor == "Copy Fourth", "An entry that fits again stayed out.");

            plan.SetRule(ExistingFiles.Skip);
            var chosen = (TransferOptions.Items)plan.ToOptions();
            var edited = new TransferPlan(prompt with { Edited = chosen }, ExistingFiles.Ask, defaultVerify: true);
            Check(edited.Title == "Edit copy of 2 of 3 items" && edited is { Rule: ExistingFiles.Skip, Verify: false } &&
                  edited.Destination == chosen.Destination && !edited.Rows[2].IsWanted, "Edit did not open with the settings of the operation.");
            plan.Close();

            Task<TransferFacts> ReadAsync(TransferSelection selection) =>
                engine.ReadTransferFactsAsync(selection, FileOperationKind.Copy, deadline.Token);
        }
        finally
        {
            await engine.ShutdownAsync().WaitAsync(TimeSpan.FromSeconds(10));
            root.Delete(recursive: true);
        }

        static string[] Names(TransferPlan plan) =>
            [.. ((TransferOptions.Items)plan.ToOptions()).Sources!.Value.SelectMany(static source => source.Entries).Select(static entry => entry.Name)];
    }

    private static TransferCost Cost(ExistingFiles rule, KnownAmount older, KnownAmount newer) => rule == ExistingFiles.UpdateNewer
        ? new(rule, new(older, None, None, None), new(None, newer, None, None), None) { LeftBehind = newer }
        : new(rule, new(None, None, None, None), new(None, newer, None, None), None) { LeftBehind = rule == ExistingFiles.KeepBoth ? None : newer };

    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
