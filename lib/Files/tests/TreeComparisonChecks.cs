using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using Syno.Files;

/// <summary>The tree comparison behind Synchronize folders, on real temporary folders.</summary>
[SupportedOSPlatform("windows")]
internal static class TreeComparisonChecks
{
    private static readonly DateTime Time = new(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);

    internal static async Task RunAsync()
    {
        await CheckDifferencesAsync();
        await CheckUnreadableFolderAsync();
        await CheckStopAsync();
        Console.WriteLine("PASS: tree comparison by Sync's rule, past an unreadable folder, and its Stop.");
    }

    private static async Task CheckDifferencesAsync()
    {
        var root = Directory.CreateTempSubdirectory("pSyCo-TreeComparison-");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            var from = root.CreateSubdirectory("source");
            var to = root.CreateSubdirectory("destination");
            Write(from, "same.txt", [1, 2], Time);
            Write(to, "same.txt", [1, 2], Time);
            Write(from, "size.txt", [1, 2, 3], Time);
            Write(to, "size.txt", [1, 2], Time);
            Write(from, "time.txt", [1], Time);
            Write(to, "time.txt", [1], Time.AddSeconds(1));
            Write(from, "new.txt", [1, 2, 3, 4], Time);
            var added = from.CreateSubdirectory("added");
            Write(added, "a.bin", [1], Time);
            Write(added.CreateSubdirectory("deep"), "b.bin", [1, 2], Time);
            Write(to, "old.txt", [9, 9, 9], Time);
            var former = to.CreateSubdirectory("former");
            Write(former, "c.bin", [1, 2, 3, 4, 5], Time);
            former.CreateSubdirectory("empty");
            Write(from.CreateSubdirectory("common"), "inner.txt", [1], Time);
            Write(to.CreateSubdirectory("common"), "inner.txt", [2], Time.AddHours(1));
            Write(from, "kind", [1], Time);
            to.CreateSubdirectory("kind");

            var operations = new FileOperations();
            var (entries, outcome) = await CompareAsync(operations, from.FullName, to.FullName, listSame: false, deadline.Token);
            var found = entries.ToDictionary(entry => entry.Path, entry => entry.Difference);
            Check(found.Count == 8 && !found.ContainsKey("same.txt") &&
                  found["size.txt"] == TreeDifference.Changed && found["time.txt"] == TreeDifference.Changed &&
                  found[Path.Join("common", "inner.txt")] == TreeDifference.Changed &&
                  found["new.txt"] == TreeDifference.SourceOnly && found["old.txt"] == TreeDifference.DestinationOnly &&
                  found["kind"] == TreeDifference.KindConflict,
                "The comparison misjudged a file that is the same, newer, larger, only on one side, or of another kind.");
            Check(entries.Single(entry => entry.Path == "added") is
                  { IsFolder: true, Difference: TreeDifference.SourceOnly, Source.Size: 3, Destination: null } &&
                  entries.Single(entry => entry.Path == "former") is
                  { IsFolder: true, Difference: TreeDifference.DestinationOnly, Destination.Size: 5, Source: null },
                "A folder that one side alone has was not one entry with the bytes it holds.");
            Check(outcome is TreeComparisonStep.Compared
                  {
                      Totals: { CopyFiles: 6, CopyBytes: 12, Same: 1, Conflicts: 1, NotCompared: 0, DestinationOnly: { Files: 2, Folders: 2, Bytes: 8 } }
                  },
                "The comparison's totals disagree with its entries, or with what Mirror's review counts.");

            (entries, _) = await CompareAsync(operations, from.FullName, to.FullName, listSame: true, deadline.Token);
            Check(entries.Count == 9 && entries.Single(entry => entry.Path == "same.txt").Difference == TreeDifference.Same,
                "Listing the same files did not list them.");

            await operations.StartSync(from.FullName, to.FullName, deadline.Token).Completion.WaitAsync(deadline.Token);
            (_, outcome) = await CompareAsync(operations, from.FullName, to.FullName, listSame: false, deadline.Token);
            Check(outcome is TreeComparisonStep.Compared { Totals: { CopyFiles: 0, Same: 7, Conflicts: 1 } },
                "After Sync, the comparison still found files to copy: it and Sync disagree about which files differ.");
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    private static async Task CheckUnreadableFolderAsync()
    {
        var root = Directory.CreateTempSubdirectory("pSyCo-TreeComparisonRefused-");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var locked = root.CreateSubdirectory(Path.Join("source", "locked"));
        var deny = new FileSystemAccessRule(WindowsIdentity.GetCurrent().User!, FileSystemRights.ListDirectory, AccessControlType.Deny);
        var security = locked.GetAccessControl();
        try
        {
            var from = locked.Parent!;
            var to = root.CreateSubdirectory("destination");
            Write(locked, "hidden.txt", [1], Time);
            to.CreateSubdirectory("locked");
            Write(from, "after.txt", [1], Time);
            security.AddAccessRule(deny);
            locked.SetAccessControl(security);

            var (entries, outcome) = await CompareAsync(new FileOperations(), from.FullName, to.FullName, listSame: false,
                deadline.Token);
            Check(entries.Count == 2 &&
                  entries.Single(entry => entry.Path == "locked") is
                  { Difference: TreeDifference.NotCompared, Failure: EntryEditOutcome.Refused { WindowsError: 5 } } &&
                  entries.Single(entry => entry.Path == "after.txt").Difference == TreeDifference.SourceOnly &&
                  outcome is TreeComparisonStep.Compared { Totals: { NotCompared: 1, CopyFiles: 1 } },
                "An unreadable folder was not listed with its reason, or it hid the rest of the comparison.");
        }
        finally
        {
            security.RemoveAccessRule(deny);
            locked.SetAccessControl(security);
            root.Delete(recursive: true);
        }
    }

    private static async Task CheckStopAsync()
    {
        var root = Directory.CreateTempSubdirectory("pSyCo-TreeComparisonStop-");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            var from = root.CreateSubdirectory("source");
            var to = root.CreateSubdirectory("destination");
            Write(from, "new.txt", [1], Time);
            using var parent = ((EntryOpen.Opened)EntryHandle.OpenParent(root.FullName)).Entry;
            var volume = OperationVolume.Read(parent) ?? throw new InvalidOperationException("Could not identify the test volume.");
            var queue = new OperationQueue();
            var operations = new FileOperations(queue, deleteWorkers: 1);
            var occupying = queue.Enqueue(OperationLane.Transfers, volume.Devices);
            var grant = queue.Observe(occupying)?.Status.Grant ?? throw new InvalidOperationException("The transfer slot was unavailable.");

            using var stop = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
            var comparing = CompareAsync(operations, from.FullName, to.FullName, listSame: false, stop.Token);
            await WaitForTurnsAsync(queue, 2, deadline.Token);
            await stop.CancelAsync();
            TreeComparisonStep? outcome = null;
            try
            {
                (_, outcome) = await comparing.WaitAsync(deadline.Token);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested && !deadline.IsCancellationRequested)
            {
            }
            await WaitForTurnsAsync(queue, 1, deadline.Token);
            Check(outcome is null && queue.Report(grant, WorkerUpdate.Finished),
                "A stopped comparison reported an outcome, or kept its place in the transfer lane.");
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    private static async Task<(List<TreeEntry> Entries, TreeComparisonStep? Outcome)> CompareAsync(FileOperations operations,
        string source, string destination, bool listSame, CancellationToken token)
    {
        List<TreeEntry> entries = [];
        TreeComparisonStep? outcome = null;
        await foreach (var step in operations.CompareTreesAsync(source, destination, listSame, token))
        {
            if (step is TreeComparisonStep.Page page)
                entries.AddRange(page.Entries);
            else
                outcome = step;
        }
        return (entries, outcome);
    }

    private static async Task WaitForTurnsAsync(OperationQueue queue, int turns, CancellationToken token)
    {
        var snapshot = queue.Snapshot();
        while (snapshot.Turns.Length != turns)
        {
            await queue.WaitForChangeAsync(snapshot.Sequence, token);
            snapshot = queue.Snapshot();
        }
    }

    private static void Write(DirectoryInfo folder, string name, byte[] bytes, DateTime modified)
    {
        var path = Path.Join(folder.FullName, name);
        File.WriteAllBytes(path, bytes);
        File.SetLastWriteTimeUtc(path, modified);
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
