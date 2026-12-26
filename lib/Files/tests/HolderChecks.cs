using System.Diagnostics;
using Syno.Files;

/// <summary>Items that a program keeps in use: finding the program, freeing the item, and finishing the Delete or Move that
/// left it. It uses temporary folders, no index service, and only programs that the check starts itself.</summary>
internal static class HolderChecks
{
    internal static async Task RunAsync()
    {
        var root = Directory.CreateTempSubdirectory("pSyCo-Holders-");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        try
        {
            await CheckFolderOfProgramAsync(root.CreateSubdirectory("delete").FullName, deadline.Token);
            await CheckPartOfFolderAsync(root.CreateSubdirectory("part").FullName, deadline.Token);
            await CheckSettledOneByOneAsync(root.CreateSubdirectory("single").FullName, deadline.Token);
            await CheckMoveAsync(root.CreateSubdirectory("move").FullName, deadline.Token);
            await CheckSavedOrdersAsync(root.FullName, deadline.Token);
        }
        finally
        {
            root.Delete(recursive: true);
        }
        Console.WriteLine("PASS: a program in a folder is found and lets go of it while it keeps running, a Delete and a Move finish " +
            "only what was left, also when files came into the folder since, changed orders of an administrator's run are refused, " +
            "and its exit code names each program that let go.");
    }

    private static async Task CheckFolderOfProgramAsync(string root, CancellationToken token)
    {
        var folder = Directory.CreateDirectory(Path.Join(root, "Contracts")).FullName;
        File.WriteAllText(Path.Join(root, "free.txt"), "free");
        using var program = Process.Start(new ProcessStartInfo("cmd.exe", "/d /q /k")
        {
            WorkingDirectory = folder, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true
        })!;
        try
        {
            // Its first output says that cmd runs, so it has the folder open.
            program.StandardInput.WriteLine("echo ready");
            await program.StandardOutput.ReadLineAsync(token);

            var operations = new FileOperations();
            var report = await operations.StartDelete(root, [Entry("Contracts", FileAttributes.Directory), Entry("free.txt")], token)
                .Completion.WaitAsync(token);
            Check(report.Blocked is [{ IsInUse: true } blocked] && blocked.Path == folder && !File.Exists(Path.Join(root, "free.txt")),
                "A Delete did not name the one folder that a program kept, or did not delete the free file.");

            var holders = await operations.FindHoldersAsync([folder], token);
            var holder = holders.Holders.SingleOrDefault(found => found.Process.Id == program.Id);
            Check(holder is { CanUnlock: true, Holds: [{ Item: 0, Use: HoldUse.CurrentFolder, MayWrite: false }] },
                "The search did not find the program that stands in the folder, or did not see that it only stands there.");
            Check(await HolderRelease.ReleaseAsync(ReleaseOrder.For(holder!, ReleaseWay.Unlock), token) is ReleaseOutcome.Released &&
                !program.HasExited, "The program did not let go of the folder, or it did not keep running.");

            // The Delete had emptied the folder, so this file came later and nobody chose to delete it.
            var later = Path.Join(folder, "later.txt");
            File.WriteAllText(later, "later");
            var kept = await operations.FinishDelete(report, report.Blocked, token).Completion.WaitAsync(token);
            Check(kept is { Issues.Count: 1, Items: 0 } && File.Exists(later),
                "Finishing a Delete took a file that came into the freed folder later, or did not say that the folder stays.");
            File.Delete(later);

            report = await operations.FinishDelete(report, report.Blocked, token).Completion.WaitAsync(token);
            Check(report is { Issues.Count: 0, Items: 1 } && !Directory.Exists(folder), "The Delete did not finish with the freed folder.");
            await CheckFreedFileInHeldFolderAsync(root, token);
        }
        finally
        {
            program.Kill();
            await program.WaitForExitAsync(CancellationToken.None);
        }
    }

    // The folder above the freed file is still held, so its own failure must not say that the file is left.
    private static async Task CheckFreedFileInHeldFolderAsync(string root, CancellationToken token)
    {
        var folder = Directory.CreateDirectory(Path.Join(root, "Held")).FullName;
        var file = Path.Join(folder, "freed.txt");
        File.WriteAllText(file, "freed");
        var operations = new FileOperations();
        using var program = Process.Start(new ProcessStartInfo("cmd.exe", "/d /q /k")
        {
            WorkingDirectory = folder, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true
        })!;
        try
        {
            program.StandardInput.WriteLine("echo ready");
            await program.StandardOutput.ReadLineAsync(token);
            DeleteReport report;
            using (new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read))
                report = await operations.StartDelete(root, [Entry("Held", FileAttributes.Directory)], token).Completion.WaitAsync(token);
            Check(report.Blocked is [{ } blocked] && blocked.Path == file, "The Delete did not name only the file in use.");
            report = await operations.FinishDelete(report, report.Blocked, token).Completion.WaitAsync(token);
            Check(!File.Exists(file) && report is { Issues: [{ } left] } && left.Path == folder && report.Finished.SequenceEqual([file]),
                "A freed file that is gone was listed as left, because its folder stayed.");
        }
        finally
        {
            program.Kill();
            await program.WaitForExitAsync(CancellationToken.None);
        }
    }

    private static async Task CheckPartOfFolderAsync(string root, CancellationToken token)
    {
        var records = Directory.CreateDirectory(Path.Join(root, "records")).FullName;
        var folder = Directory.CreateDirectory(Path.Join(root, "Work")).FullName;
        var below = Directory.CreateDirectory(Path.Join(folder, "Drafts")).FullName;
        var held = Path.Join(below, "held.txt");
        File.WriteAllText(held, "held");
        File.WriteAllText(Path.Join(folder, "free.txt"), "free");
        var operations = (await FileOperations.OpenAsync(records, cancellationToken: token)).Operations;
        DeleteReport report;
        using (new FileStream(held, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            report = await operations.StartDelete(root, [Entry("Work", FileAttributes.Directory)], token).Completion.WaitAsync(token);
        }
        Check(report.Blocked is [{ IsInUse: true } blocked] && blocked.Path == held && !File.Exists(Path.Join(folder, "free.txt")),
            "A Delete of a folder did not name the one file that was open in it, or did not delete the free one.");

        var added = Path.Join(folder, "added.txt");
        var addedBelow = Directory.CreateDirectory(Path.Join(folder, "New")).FullName;
        File.WriteAllText(added, "added");
        File.WriteAllText(Path.Join(addedBelow, "added.txt"), "added");
        report = await operations.FinishDelete(report, report.Blocked, token).Completion.WaitAsync(token);
        Check(report is { Stopped: false, Issues.Count: 0, Items: 2 } && !Directory.Exists(below) && File.Exists(added) &&
                File.Exists(Path.Join(addedBelow, "added.txt")),
            "Finishing a Delete did not take exactly the freed file and the folder that it emptied.");

        await operations.ShutdownAsync().WaitAsync(token);
        var reopened = await FileOperations.OpenAsync(records, cancellationToken: token);
        Check(reopened.Interrupted.Operations.IsEmpty, "The next session offered to delete the folder again after the Delete was finished.");
        await reopened.Operations.ShutdownAsync().WaitAsync(token);
    }

    /// <summary>A Delete that is finished file by file, or given up in part, is not offered again by the next session.</summary>
    private static async Task CheckSettledOneByOneAsync(string root, CancellationToken token)
    {
        var records = Directory.CreateDirectory(Path.Join(root, "records")).FullName;
        var folder = Directory.CreateDirectory(Path.Join(root, "Work")).FullName;
        string[] files = [.. new[] { "a.txt", "b.txt", "c.txt" }.Select(name => Path.Join(folder, name))];
        var operations = (await FileOperations.OpenAsync(records, cancellationToken: token)).Operations;
        var held = files.Select(file =>
        {
            File.WriteAllText(file, "held");
            return new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read);
        }).ToArray();
        DeleteReport report, again;
        try
        {
            report = await operations.StartDelete(root, [Entry("Work", FileAttributes.Directory)], token).Completion.WaitAsync(token);
            again = await operations.FinishDelete(report, Only(files[0]), token).Completion.WaitAsync(token);
        }
        finally
        {
            foreach (var file in held)
                file.Dispose();
        }
        Check(report.Blocked.Length == 3 && again is { Issues.Count: 1, Finished.Count: 0 }, "The Delete did not list the three files, or lost one that failed again.");

        again = await operations.FinishDelete(again, again.Blocked, token).Completion.WaitAsync(token);
        Check(again.Finished.SequenceEqual([files[0]], StringComparer.OrdinalIgnoreCase) && File.Exists(files[1]),
            "The run for one file did not say that it is gone, or took another one.");
        // The person deleted this one meanwhile.
        File.Delete(files[1]);
        again = await operations.FinishDelete(report, Only(files[1]), token).Completion.WaitAsync(token);
        Check(again is { Issues.Count: 0, Finished.Count: 1 }, "A file that is gone already failed, or did not count as finished.");
        operations.Release(report, [files[2]]);

        await operations.ShutdownAsync().WaitAsync(token);
        var reopened = await FileOperations.OpenAsync(records, cancellationToken: token);
        Check(reopened.Interrupted.Operations.IsEmpty && File.Exists(files[2]), "The next session offered a Delete of which nothing is left, or a skipped file is gone.");
        await reopened.Operations.ShutdownAsync().WaitAsync(token);

        BlockedEntry[] Only(string file) => [report.Blocked.Single(blocked => blocked.Path.Equals(file, StringComparison.OrdinalIgnoreCase))];
    }

    private static async Task CheckMoveAsync(string root, CancellationToken token)
    {
        var from = Directory.CreateDirectory(Path.Join(root, "from")).FullName;
        var to = Directory.CreateDirectory(Path.Join(root, "to")).FullName;
        var held = Path.Join(from, "held.txt");
        File.WriteAllText(held, "held");
        File.WriteAllText(Path.Join(from, "free.txt"), "free");
        var operations = new FileOperations();
        TransferReport report;
        using (new FileStream(held, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            report = await operations.StartMove(new TransferSelection(from, to, [Entry("held.txt"), Entry("free.txt")],
                ExistingFiles.Ask), token).Completion.WaitAsync(token);
        }
        Check(report.Blocked is [{ IsInUse: true } blocked] && blocked.Entry == held && File.Exists(Path.Join(to, "free.txt")),
            "A Move did not name the one file that was open, or did not move the free file.");

        // A file of the same name that arrived since belongs to the person, so the finishing run leaves it alone.
        File.WriteAllText(Path.Join(from, "free.txt"), "new");
        report = await operations.FinishMove(report, report.Blocked, token).Completion.WaitAsync(token);
        Check(report is { Stopped: false, Blocked.IsEmpty: true } && !File.Exists(held) &&
                File.ReadAllText(Path.Join(to, "held.txt")) == "held" && File.ReadAllText(Path.Join(to, "free.txt")) == "free" &&
                File.ReadAllText(Path.Join(from, "free.txt")) == "new",
            "The Move did not finish with the released file, or touched an entry that it had not left.");
    }

    /// <summary>The file of orders lies where any program of the person can write, so a changed one must never run as administrator.</summary>
    private static async Task CheckSavedOrdersAsync(string root, CancellationToken token)
    {
        const int invalidData = 13;
        var file = Path.Join(root, "orders.json");
        var key = await HolderRelease.SaveAsync(file, [], token);
        Check(await HolderRelease.RunSavedAsync(file, key) == 0, "Saved orders did not run with their key.");

        // This process has no window to close, and no program has the other image.
        var id = (uint)Environment.ProcessId;
        ProgramProcess own = new(id, RunningProcess.ReadImage(id)!);
        ReleaseOrder[] orders = [new(own, ReleaseWay.Close, [], []), new(own with { Image = "ended" }, ReleaseWay.End, [], [])];
        var code = await HolderRelease.RunSavedAsync(file, await HolderRelease.SaveAsync(file, [.. orders], token));
        Check(HolderRelease.ReadExitCode(code, orders.Length) is [ReleaseOutcome.Failed { WindowsError: 32 }, ReleaseOutcome.Released],
            "One program that stayed open hid that another one had let go.");
        const int crashed = unchecked((int)0xE0434352);
        Check(HolderRelease.ReadExitCode(crashed, orders.Length).All(static outcome => outcome is ReleaseOutcome.Failed) &&
                HolderRelease.ReadExitCode(0, orders.Length).All(static outcome => outcome is ReleaseOutcome.Released),
            "The exit code of an administrator's run was read wrong.");

        key = await HolderRelease.SaveAsync(file, [], token);
        File.AppendAllText(file, " ");
        Check(await HolderRelease.RunSavedAsync(file, key) == invalidData, "Changed orders ran with the key of the saved ones.");
    }

    private static FolderEntry Entry(string name, FileAttributes attributes = FileAttributes.Normal) => new(name, attributes, null, null);

    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
