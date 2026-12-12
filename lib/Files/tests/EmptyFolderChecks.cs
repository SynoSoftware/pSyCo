using System.Runtime.Versioning;
using Syno.Files;

/// <summary>The copy filter's "**\": a destination folder is decided and created when its first entry arrives.</summary>
[SupportedOSPlatform("windows")]
internal static class EmptyFolderChecks
{
    private static readonly NameMask SkipsEmpty = NameMask.Parse(@"*.jpg|**\")!;

    internal static async Task RunAsync()
    {
        var root = Directory.CreateTempSubdirectory("pSyCo-EmptyFolders-");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try
        {
            await CheckKeptPathAsync(root, deadline.Token);
            await CheckUnplacedAsync(root, deadline.Token);
            await CheckSameNameAsync(root, deadline.Token);
            await CheckNumberedAsync(root, deadline.Token);
            await CheckMoveAsync(root, deadline.Token);
        }
        finally
        {
            root.Delete(recursive: true);
        }
        Console.WriteLine("PASS: skipped empty folders: a kept path merges an existing folder and continues, a folder named " +
            "like a file is one conflict, a link creates no folder, a folder never created takes no name, a waiting folder gets " +
            "a numbered name after a subfolder was entered, and a Move merges a waiting folder.");
    }

    // The existing "p\sel" merges, and Continue opens it again instead of refusing it.
    private static async Task CheckKeptPathAsync(DirectoryInfo root, CancellationToken token)
    {
        var below = root.CreateSubdirectory("kept-base").FullName;
        var source = Directory.CreateDirectory(Path.Join(below, "p")).FullName;
        var selected = Directory.CreateDirectory(Path.Join(source, "sel")).FullName;
        Write(selected, "x.jpg", [1]);
        Write(selected, "y.txt", [2]);
        Write(source, "conflict.jpg", [3]);
        var to = root.CreateSubdirectory("kept-to").FullName;
        var existing = Directory.CreateDirectory(Path.Join(to, "p", "sel")).FullName;
        Write(existing, "old.txt", [5]);
        Write(Path.Join(to, "p"), "conflict.jpg", [4]);

        var storage = Path.Join(root.FullName, "kept-recovery");
        var original = (await FileOperations.OpenAsync(storage, cancellationToken: token)).Operations;
        var restarted = (await FileOperations.OpenAsync(storage, cancellationToken: token)).Operations;
        var copy = original.StartCopy(new TransferSelection(
            [new SourceFolder(new FolderReference(source), [Subfolder("sel"), File("conflict.jpg")])],
            new TransferDestination.Folder(to), ExistingFiles.Ask) { RelativeBase = below, Filter = SkipsEmpty }, token);
        await WaitForAsync(copy, static progress => progress.Questions.Count == 1, token);
        await copy.StopAsync();
        var stopped = await copy.Completion.WaitAsync(token);
        Check(stopped.Stopped && Read(existing, "x.jpg") is [1] && Read(existing, "old.txt") is [5] && Read(existing, "y.txt") is null &&
              !stopped.Details.Any(static item => item is TransferItem.Edit { Outcome: not EntryEditOutcome.Applied }),
            "A kept-path Copy that skips empty folders refused an existing destination folder instead of merging it.");

        var saved = (await restarted.ReadInterruptedOperationsAsync(token)).Operations.Single();
        var resumed = restarted.ContinueTransfer(saved, token);
        var waiting = await WaitForAsync(resumed, static progress => progress.Questions.Count == 1, token);
        Check(resumed.Answer(waiting.Questions.Keys.Single(), TransferDecision.KeepBoth), "The continued kept-path Copy lost its question.");
        var done = await resumed.Completion.WaitAsync(token);
        Check(done is { Stopped: false, Counts.AlreadyCurrent: 1 } &&
              !done.Details.Any(static item => item is TransferItem.Edit { Outcome: not EntryEditOutcome.Applied }) &&
              Read(Path.Join(to, "p"), "conflict (2).jpg") is [3] &&
              (await restarted.ReadInterruptedOperationsAsync(token)).Operations.IsEmpty,
            "Continue of a kept-path Copy that skips empty folders did not finish in the folders the first run made.");
    }

    // "G" is a file at the destination: one conflict for the folder, as without the form. "L" holds only a link, which
    // a Copy does not take, so "L" is not created.
    private static async Task CheckUnplacedAsync(DirectoryInfo root, CancellationToken token)
    {
        var source = root.CreateSubdirectory("unplaced-from").FullName;
        Write(Directory.CreateDirectory(Path.Join(source, "G")).FullName, "x.jpg", [1]);
        var linkFolder = Directory.CreateDirectory(Path.Join(source, "L")).FullName;
        var linked = true;
        try
        {
            Directory.CreateSymbolicLink(Path.Join(linkFolder, "link"), root.CreateSubdirectory("unplaced-outside").FullName);
        }
        catch (IOException error) when (error.HResult == unchecked((int)0x80070522))
        {
            linked = false;
            Console.WriteLine("SKIP: Windows denied permission to create the skipped-folder link fixture.");
        }
        var to = root.CreateSubdirectory("unplaced-to").FullName;
        Write(to, "G", [9]);

        var report = await new FileOperations().StartCopy(new TransferSelection(source, to, [Subfolder("G"), Subfolder("L")],
            ExistingFiles.UpdateChanged) { Filter = SkipsEmpty }, token).Completion.WaitAsync(token);
        Check(report is { Stopped: false, PreparationFailure: null } &&
              report.Details.Count(static item => item is TransferItem.Conflict { Reason: TransferConflict.DifferentKind }) == 1 &&
              Read(to, "G") is [9],
            "A waiting folder whose name is a file at the destination did not give one conflict.");
        Check(!linked || !Directory.Exists(Path.Join(to, "L")) &&
              report.Details.Any(static item => item is TransferItem.Edit { Outcome: EntryEditOutcome.UnsupportedEntry }),
            "A link that a Copy does not take created its waiting folder.");
    }

    // Both folders hold "G"; the first holds no match, so the second gets the name "G".
    private static async Task CheckSameNameAsync(DirectoryInfo root, CancellationToken token)
    {
        var first = root.CreateSubdirectory("same-one").FullName;
        var second = root.CreateSubdirectory("same-two").FullName;
        Write(Directory.CreateDirectory(Path.Join(first, "G")).FullName, "a.txt", [1]);
        Write(Directory.CreateDirectory(Path.Join(second, "G")).FullName, "b.jpg", [2]);
        var to = root.CreateSubdirectory("same-to").FullName;
        var report = await new FileOperations().StartCopy(new TransferSelection(
        [
            new SourceFolder(new FolderReference(first), [Subfolder("G")]),
            new SourceFolder(new FolderReference(second), [Subfolder("G")])
        ], new TransferDestination.Folder(to), ExistingFiles.UpdateChanged) { Filter = SkipsEmpty }, token).Completion.WaitAsync(token);
        Check(report is { Stopped: false } && Read(Path.Join(to, "G"), "b.jpg") is [2] && !Directory.Exists(Path.Join(to, "G (2)")),
            "A folder that was never created kept its name from a folder of another source that has a match.");
    }

    // A Copy of "A" into its own folder numbers it. "sub" is entered while "A" waits, and its file then decides "A"'s name.
    private static async Task CheckNumberedAsync(DirectoryInfo root, CancellationToken token)
    {
        var folder = root.CreateSubdirectory("numbered").FullName;
        var selected = Directory.CreateDirectory(Path.Join(folder, "A")).FullName;
        Write(selected, "b.txt", [1]);
        Write(Directory.CreateDirectory(Path.Join(selected, "sub")).FullName, "x.jpg", [2]);
        Directory.CreateDirectory(Path.Join(selected, "empty"));

        var report = await new FileOperations().StartCopy(new TransferSelection(folder, folder, [Subfolder("A")],
            ExistingFiles.UpdateChanged) { Filter = SkipsEmpty }, token).Completion.WaitAsync(token);
        var copies = Directory.GetDirectories(folder).Where(path => path != selected).ToArray();
        Check(report is { Stopped: false, Counts: { Completed: 3, LeftOut: 2 } } && copies is [var copy] &&
              Read(Path.Join(copy, "sub"), "x.jpg") is [2] && Read(copy, "b.txt") is null && !Directory.Exists(Path.Join(copy, "empty")) &&
              report.Details.All(item => item is TransferItem.Folder { Completed: true } done && string.Equals(done.Destination, copy, StringComparison.OrdinalIgnoreCase)),
            "A waiting folder that gets a numbered name lost a file below a subfolder entered before the name was decided.");
    }

    // A Move into an existing "W" merges it when "x.jpg" arrives; "W" keeps "y.txt" and "E" at the source.
    private static async Task CheckMoveAsync(DirectoryInfo root, CancellationToken token)
    {
        var source = root.CreateSubdirectory("move-from").FullName;
        var moved = Directory.CreateDirectory(Path.Join(source, "W")).FullName;
        Write(moved, "x.jpg", [1]);
        Write(moved, "y.txt", [2]);
        Directory.CreateDirectory(Path.Join(moved, "E"));
        var to = root.CreateSubdirectory("move-to").FullName;
        var existing = Directory.CreateDirectory(Path.Join(to, "w")).FullName;
        Write(existing, "kept.txt", [3]);

        var report = await new FileOperations().StartMove(new TransferSelection(source, to, [Subfolder("W")],
            ExistingFiles.UpdateChanged) { Filter = SkipsEmpty }, token).Completion.WaitAsync(token);
        Check(report is { Stopped: false, Counts: { Completed: 2, LeftOut: 2 } } &&
              Read(existing, "x.jpg") is [1] && Read(existing, "kept.txt") is [3] && !Directory.Exists(Path.Join(existing, "E")) &&
              Read(moved, "x.jpg") is null && Read(moved, "y.txt") is [2] && Directory.Exists(Path.Join(moved, "E")),
            "A Move that skips empty folders did not merge its waiting folder, or removed a source folder it left out.");
    }

    private static async Task<TransferProgress> WaitForAsync(TransferRun operation, Func<TransferProgress, bool> ready,
        CancellationToken token)
    {
        while (true)
        {
            var observed = operation.ReadProgress();
            if (ready(observed.Progress))
                return observed.Progress;
            Check(!observed.Ended, "The operation ended before it published the expected progress.");
            await operation.WaitForProgressAsync(observed, token);
        }
    }

    private static FolderEntry File(string name) => new(name, FileAttributes.Normal, null, null);

    private static FolderEntry Subfolder(string name) => new(name, FileAttributes.Directory, null, null);

    private static void Write(string folder, string name, byte[] content) => System.IO.File.WriteAllBytes(Path.Join(folder, name), content);

    private static byte[]? Read(string folder, string name)
    {
        var path = Path.Join(folder, name);
        return System.IO.File.Exists(path) ? System.IO.File.ReadAllBytes(path) : null;
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
