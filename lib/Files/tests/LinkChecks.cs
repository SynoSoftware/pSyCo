using System.Diagnostics;
using System.Runtime.Versioning;
using Syno.Files;

/// <summary>Copy, Sync, Mirror and Move of junctions and symbolic links, on real temporary folders. A transfer that
/// followed a link would copy or delete files outside the selected tree.</summary>
[SupportedOSPlatform("windows")]
internal static class LinkChecks
{
    private const int PrivilegeNotHeld = unchecked((int)0x80070522);

    internal static async Task RunAsync()
    {
        var root = Directory.CreateTempSubdirectory("pSyCo-Links-");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try
        {
            await CheckCopyAsync(root.CreateSubdirectory("copy").FullName, deadline.Token);
            await CheckSymbolicLinksAsync(root.CreateSubdirectory("symbolic").FullName, deadline.Token);
            await CheckMirrorAsync(root.CreateSubdirectory("mirror").FullName, deadline.Token);
            CheckMove(root.CreateSubdirectory("move").FullName);
        }
        finally
        {
            RemoveFolderLinks(root);
            root.Delete(recursive: true);
        }
        Console.WriteLine("PASS: links are copied as links, compared by where they lead, replaced only by a link of the same " +
            "kind, moved and mirrored without touching what they lead to.");
    }

    private static async Task CheckCopyAsync(string root, CancellationToken token)
    {
        var outside = Folder(root, "outside");
        File.WriteAllText(Path.Join(outside, "kept.txt"), "kept");
        var other = Folder(root, "other");
        var from = Folder(root, "from");
        var tree = Folder(from, "tree");
        File.WriteAllText(Path.Join(tree, "file.txt"), "data");
        CreateJunction(Path.Join(tree, "junction"), outside);
        var to = Folder(root, "to");
        var copied = Path.Join(to, "tree", "junction");

        var report = await CopyAsync();
        Check(report is { Stopped: false, Counts.Completed: 3 } && new DirectoryInfo(copied).LinkTarget == outside,
            "A Copy did not copy a junction as a junction.");
        report = await CopyAsync();
        Check(report is { Stopped: false, Counts.AlreadyCurrent: 2 } && new DirectoryInfo(copied).LinkTarget == outside,
            "A second Copy did not call an equal junction current.");

        Directory.Delete(Path.Join(tree, "junction"));
        CreateJunction(Path.Join(tree, "junction"), other);
        report = await CopyAsync();
        Check(report is { Stopped: false, Counts.Completed: 2 } && new DirectoryInfo(copied).LinkTarget == other &&
              File.ReadAllText(Path.Join(outside, "kept.txt")) == "kept" && Directory.GetFileSystemEntries(Path.Join(to, "tree")).Length == 2,
            "A Copy did not replace a junction that led elsewhere, touched its target, or left a temporary link.");

        Directory.Delete(copied);
        File.WriteAllText(copied, "a file");
        report = await CopyAsync();
        Check(report.Details.Any(static item => item is TransferItem.Conflict { Reason: TransferConflict.DifferentKind }) &&
              File.ReadAllText(copied) == "a file", "A junction replaced a file.");

        Task<TransferReport> CopyAsync() => new FileOperations().StartCopy(new TransferSelection(from, to,
            [new FolderEntry("tree", FileAttributes.Directory, null, null)], ExistingFiles.UpdateChanged), token)
            .Completion.WaitAsync(token);
    }

    private static async Task CheckSymbolicLinksAsync(string root, CancellationToken token)
    {
        var from = Folder(root, "from");
        var to = Folder(root, "to");
        var folder = Folder(from, "folder");
        File.WriteAllText(Path.Join(from, "file.txt"), "data");
        try
        {
            File.CreateSymbolicLink(Path.Join(from, "relative"), "file.txt");
            File.CreateSymbolicLink(Path.Join(from, "missing"), @"..\gone.txt");
            Directory.CreateSymbolicLink(Path.Join(from, "absolute"), folder);
        }
        catch (IOException error) when (error.HResult == PrivilegeNotHeld)
        {
            Console.WriteLine("SKIP: Windows denied permission to create the symbolic link fixtures.");
            return;
        }

        var operations = new FileOperations();
        var report = await operations.StartSync(from, to, token).Completion.WaitAsync(token);
        Check(report is { Stopped: false, Counts.Completed: 5, Details.IsEmpty: true } &&
              new FileInfo(Path.Join(to, "relative")).LinkTarget == "file.txt" &&
              new FileInfo(Path.Join(to, "missing")).LinkTarget == @"..\gone.txt" &&
              new DirectoryInfo(Path.Join(to, "absolute")).LinkTarget == folder,
            "Sync did not copy symbolic links with the targets they had.");
        report = await operations.StartSync(from, to, token).Completion.WaitAsync(token);
        Check(report is { Stopped: false, Counts: { Completed: 1, AlreadyCurrent: 4 } }, "A second Sync copied equal links again.");

        File.Delete(Path.Join(from, "relative"));
        File.CreateSymbolicLink(Path.Join(from, "relative"), "folder");
        Directory.Delete(Path.Join(to, "absolute"));
        List<TreeEntry> entries = [];
        await foreach (var step in operations.CompareTreesAsync(from, to, listSame: false, default, token))
        {
            if (step is TreeComparisonStep.Page page)
                entries.AddRange(page.Entries);
        }
        Check(entries.Count == 2 &&
              entries.Any(static entry => entry is { Path: "relative", Difference: TreeDifference.Changed }) &&
              entries.Any(static entry => entry is { Path: "absolute", Difference: TreeDifference.SourceOnly }),
            "The comparison did not list what Sync does with a changed and a missing link.");
    }

    // One link in the source once kept Mirror from deleting anything.
    private static async Task CheckMirrorAsync(string root, CancellationToken token)
    {
        var outside = Folder(root, "outside");
        File.WriteAllText(Path.Join(outside, "kept.txt"), "kept");
        var from = Folder(root, "from");
        File.WriteAllText(Path.Join(from, "file.txt"), "data");
        CreateJunction(Path.Join(from, "junction"), outside);
        var to = Folder(root, "to");
        File.WriteAllText(Path.Join(to, "extra.txt"), "extra");
        CreateJunction(Path.Join(to, "extra junction"), outside);

        var mirror = new FileOperations().StartMirror(from, to, token);
        while (true)
        {
            var observed = mirror.ReadProgress();
            if (observed.Progress.MirrorQuestion is { } question)
            {
                Check(question.Tally is { Files: 1, Folders: 1 }, "Mirror did not count a link as one entry.");
                break;
            }
            Check(!observed.Ended, "Mirror ended without asking about the extra entries.");
            await mirror.WaitForProgressAsync(observed, token);
        }
        Check(mirror.Answer(MirrorDecision.DeleteThem), "Mirror refused the answer.");
        var report = await mirror.Completion.WaitAsync(token);
        Check(report is { Stopped: false, Mirror: { Removed: 2, Refusals.IsEmpty: true, Failure: null } } &&
              new DirectoryInfo(Path.Join(to, "junction")).LinkTarget == outside && Directory.GetFileSystemEntries(to).Length == 2 &&
              File.ReadAllText(Path.Join(outside, "kept.txt")) == "kept",
            "Mirror did not delete the extra entries beside a copied link, or deleted what a link leads to.");
    }

    // The steps of a Move to another volume, which one volume can run.
    private static void CheckMove(string root)
    {
        var outside = Folder(root, "outside");
        File.WriteAllText(Path.Join(outside, "kept.txt"), "kept");
        var from = Folder(root, "from");
        var to = Folder(root, "to");
        CreateJunction(Path.Join(from, "junction"), outside);
        File.WriteAllText(Path.Join(from, "held.txt"), "data");
        using var sourceParent = ((EntryOpen.Opened)EntryHandle.OpenParent(from)).Entry;
        using var targetParent = ((EntryOpen.Opened)EntryHandle.OpenParent(to)).Entry;
        var files = new FileTransfer(TransferAction.Move, new EntryDelete(), default, continues: false);

        Check(Move("junction", files.ApplyLink) is TransferItem.Edit { Outcome: EntryEditOutcome.Applied } &&
              !Path.Exists(Path.Join(from, "junction")) && new DirectoryInfo(Path.Join(to, "junction")).LinkTarget == outside &&
              File.ReadAllText(Path.Join(outside, "kept.txt")) == "kept",
            "A Move of a junction left the source link, or touched its target.");

        CreateJunction(Path.Join(from, "held junction"), outside);
        TransferItem held;
        using (((EntryOpen.Opened)sourceParent.OpenChild("held junction", EntryAccess.ReadData, new(Share: FileShare.Read))).Entry)
            held = Move("held junction", files.ApplyLink);
        if (held is not TransferItem.Copied { RemovalFailure: EntryEditOutcome.Refused { WindowsError: 32 }, Output: { } output })
            throw new InvalidOperationException("A Move did not note the copy of a junction that another program holds.");
        Check(Move("held junction", (source, target, _) => FileTransfer.Commit(source, target, output.Identity, new EntryDelete()))
                  is TransferItem.Edit { Outcome: EntryEditOutcome.Applied } && !Path.Exists(Path.Join(from, "held junction")) &&
              new DirectoryInfo(Path.Join(to, "held junction")).LinkTarget == outside,
            "A Move did not remove a junction once the other program closed it.");

        using (new FileStream(Path.Join(from, "held.txt"), FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            Check(Move("held.txt", files.Apply) is TransferItem.Copied { RemovalFailure: EntryEditOutcome.Refused { WindowsError: 32 } } &&
                  File.Exists(Path.Join(from, "held.txt")) && File.ReadAllText(Path.Join(to, "held.txt")) == "data",
                "A Move did not report that it copied a file whose original another program keeps from being deleted.");
        }
        File.Delete(Path.Join(to, "held.txt"));
        Check(Move("held.txt", files.Apply) is TransferItem.Edit { Outcome: EntryEditOutcome.Applied } &&
              !File.Exists(Path.Join(from, "held.txt")) && File.ReadAllText(Path.Join(to, "held.txt")) == "data",
            "A Move did not move the file once the other program closed it.");

        TransferItem Move(string name, Func<TransferFileSource, TransferFileDestination, FileReplacement?, TransferItem> apply)
        {
            var folder = new EntryEdits.EditParent(from, sourceParent);
            var capture = ((RenamePreparation.Ready)EntryEdits.CaptureRename(folder, name, CancellationToken.None)).Rename;
            try
            {
                Check(capture.ReadTransferEntry(out var entry, out _) == 0, "Could not read the Move source.");
                return apply(new(folder, capture, entry), new(new(to, targetParent), name), null);
            }
            finally
            {
                capture.Close();
            }
        }
    }

    private static string Folder(string parent, string name) => Directory.CreateDirectory(Path.Join(parent, name)).FullName;

    // A recursive delete in .NET throws at a junction, although it removes it.
    private static void RemoveFolderLinks(DirectoryInfo folder)
    {
        foreach (var child in folder.EnumerateDirectories())
        {
            if (child.Attributes.HasFlag(FileAttributes.ReparsePoint))
                child.Delete();
            else
                RemoveFolderLinks(child);
        }
    }

    // .NET has no call that makes a junction, and a junction needs no right that a symbolic link needs.
    private static void CreateJunction(string link, string target)
    {
        var start = new ProcessStartInfo("cmd.exe") { CreateNoWindow = true, RedirectStandardOutput = true };
        foreach (var argument in (string[])["/d", "/c", "mklink", "/J", link, target])
            start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start cmd.exe.");
        process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        Check(process.ExitCode == 0, $"Could not create the junction {link}.");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
