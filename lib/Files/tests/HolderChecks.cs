using System.Diagnostics;
using System.Runtime.Versioning;
using Syno.Files;

/// <summary>Items that a program keeps in use: finding the program, freeing the item, and finishing the Delete or Move that
/// left it. It uses temporary folders, no index service, and only programs that the check starts itself.</summary>
[SupportedOSPlatform("windows")]
internal static class HolderChecks
{
    internal static async Task RunAsync()
    {
        var root = Directory.CreateTempSubdirectory("pSyCo-Holders-");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        try
        {
            await CheckFolderOfProgramAsync(root.CreateSubdirectory("delete").FullName, deadline.Token);
            await CheckMoveAsync(root.CreateSubdirectory("move").FullName, deadline.Token);
            await CheckSavedOrdersAsync(root.FullName, deadline.Token);
        }
        finally
        {
            root.Delete(recursive: true);
        }
        Console.WriteLine("PASS: a program in a folder is found and lets go of it while it keeps running, a Delete and a Move finish " +
            "only what was left, and changed orders of an administrator's run are refused.");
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

            report = await operations.FinishDelete(report, report.Blocked, token).Completion.WaitAsync(token);
            Check(report is { Issues.Count: 0, Items: 1 } && !Directory.Exists(folder), "The Delete did not finish with the freed folder.");
        }
        finally
        {
            program.Kill();
            await program.WaitForExitAsync(CancellationToken.None);
        }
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
