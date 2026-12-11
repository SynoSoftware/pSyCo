using System.Collections.Immutable;
using System.Runtime.Versioning;
using Syno.Files;

/// <summary>Copy, Move and Delete of entries from several folders as one operation, on real temporary folders.</summary>
[SupportedOSPlatform("windows")]
internal static class SourceFoldersChecks
{
    internal static async Task RunAsync()
    {
        await CheckCopyAsync();
        await CheckSameNamesAsync();
        await CheckMoveAsync();
        await CheckDeleteAsync();
        await CheckTransferRecoveryAsync();
        await CheckDeleteRecoveryAsync();
        await CheckRelativePathsAsync();
        Console.WriteLine("PASS: Copy, Move and Delete of entries from several folders as one operation, " +
            "with same names, missing entries, the copy filter, kept folder paths and Continue.");
    }

    private static async Task CheckRelativePathsAsync()
    {
        var root = Directory.CreateTempSubdirectory("pSyCo-SourceFolders-Relative-");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        try
        {
            var below = Folder(root, "base");
            var first = Directory.CreateDirectory(Path.Join(below, "a")).FullName;
            var second = Directory.CreateDirectory(Path.Join(first, "b")).FullName;
            var third = Directory.CreateDirectory(Path.Join(below, "c")).FullName;
            var outside = Folder(root, "outside");
            var to = Folder(root, "destination");
            var storage = Path.Join(root.FullName, "recovery");
            Write(below, "top.txt", [0]);
            Write(first, "same.txt", [1]);
            Write(second, "same.txt", [2]);
            Write(third, "three.txt", [3]);
            Write(outside, "lost.txt", [4]);
            Directory.CreateDirectory(Path.Join(to, "c"));
            Write(Path.Join(to, "c"), "three.txt", [9]);

            ImmutableArray<SourceFolder> sources =
            [
                Source(below, File("top.txt")),
                Source(first, File("same.txt")),
                Source(second, File("same.txt")),
                Source(outside, File("lost.txt")),
                Source(third, File("three.txt"))
            ];
            var original = (await FileOperations.OpenAsync(storage, cancellationToken: deadline.Token)).Operations;
            var restarted = (await FileOperations.OpenAsync(storage, cancellationToken: deadline.Token)).Operations;
            // The existing "c\three.txt" asks, so the Copy waits there and can be stopped and continued.
            var copy = original.StartCopy(new TransferSelection(sources, new TransferDestination.Folder(to), ExistingFiles.Ask)
            {
                RelativeBase = below
            }, deadline.Token);
            await WaitForAsync(copy, static progress => progress is { Counts.Completed: 3, Questions.Count: 1 }, deadline.Token);
            await copy.StopAsync();
            var stopped = await copy.Completion.WaitAsync(deadline.Token);
            Check(stopped.Stopped && Read(to, "top.txt") is [0] && Read(Path.Join(to, "a"), "same.txt") is [1] &&
                  Read(Path.Join(to, "a", "b"), "same.txt") is [2] && !System.IO.File.Exists(Path.Join(to, "same (2).txt")) &&
                  !System.IO.File.Exists(Path.Join(to, "lost.txt")) &&
                  stopped.Details.Single(item => item.Source == Path.Join(outside, "lost.txt")) is
                      TransferItem.Edit { Outcome: EntryEditOutcome.OutsideBase },
                "A Copy that keeps folder paths put an entry in the wrong folder or placed an entry from outside the base.");

            var saved = (await restarted.ReadInterruptedOperationsAsync(deadline.Token)).Operations.Single();
            var resumed = restarted.ContinueTransfer(saved, deadline.Token);
            var waiting = await WaitForAsync(resumed, static progress => progress.Questions.Count == 1, deadline.Token);
            Check(resumed.Answer(waiting.Questions.Keys.Single(), TransferDecision.KeepBoth), "Continue did not ask about the existing file.");
            var done = await resumed.Completion.WaitAsync(deadline.Token);
            Check(done is { Stopped: false } && Read(Path.Join(to, "c"), "three.txt") is [9] &&
                  Read(Path.Join(to, "c"), "three (2).txt") is [3] && !System.IO.File.Exists(Path.Join(to, "three (2).txt")),
                "Continue lost the base folder of a Copy that keeps folder paths.");
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    private static async Task CheckCopyAsync()
    {
        var root = Directory.CreateTempSubdirectory("pSyCo-SourceFolders-Copy-");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        try
        {
            var first = Folder(root, "first");
            var second = Folder(root, "second");
            var third = Folder(root, "third");
            var to = Folder(root, "destination");
            Write(first, "one.txt", [1]);
            Write(first, "left.bin", [9]);
            Write(second, "two.txt", [2, 2]);
            var tree = Directory.CreateDirectory(Path.Join(third, "tree")).FullName;
            Write(tree, "inner.txt", [3]);
            Write(tree, "inner.bin", [4]);

            var copy = new FileOperations().StartCopy(new TransferSelection(
            [
                Source(first, File("one.txt"), File("left.bin")),
                Source(second, File("two.txt"), File("missing.txt")),
                Source(third, Subfolder("tree"))
            ], new TransferDestination.Folder(to), ExistingFiles.Ask) { Filter = NameMask.Parse("*.txt") }, deadline.Token);
            var report = await copy.Completion.WaitAsync(deadline.Token);

            Check(report is { Stopped: false, PreparationFailure: null, Counts: { Completed: 4, LeftOut: 2 } } &&
                  report.Details.Single(item => item.Source == Path.Join(second, "missing.txt")) is
                      TransferItem.Edit { Outcome: not EntryEditOutcome.Applied } &&
                  Read(to, "one.txt") is [1] && Read(to, "two.txt") is [2, 2] && Read(Path.Join(to, "tree"), "inner.txt") is [3] &&
                  !System.IO.File.Exists(Path.Join(to, "left.bin")) && !System.IO.File.Exists(Path.Join(to, "tree", "inner.bin")),
                "A Copy from three folders lost an entry, skipped the missing entry silently or ignored the filter.");
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    private static async Task CheckSameNamesAsync()
    {
        var root = Directory.CreateTempSubdirectory("pSyCo-SourceFolders-Names-");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        try
        {
            ImmutableArray<SourceFolder> sources = [.. new[] { "first", "second", "third" }.Select((name, index) =>
            {
                var folder = Folder(root, name);
                Write(folder, "same.txt", [(byte)(index + 1)]);
                Write(Directory.CreateDirectory(Path.Join(folder, "docs")).FullName, "note.txt", [(byte)(index + 1)]);
                return Source(folder, File("same.txt"), Subfolder("docs"));
            })];

            // Ask must not ask: the second and third file of one name are kept with a number.
            foreach (var policy in new[] { ExistingFiles.UpdateChanged, ExistingFiles.Ask })
            {
                var to = Folder(root, "to-" + policy);
                var report = await new FileOperations().StartCopy(new TransferSelection(sources, new TransferDestination.Folder(to), policy),
                    deadline.Token).Completion.WaitAsync(deadline.Token);
                Check(report is { Stopped: false, Counts.Skipped: 0 } &&
                      Read(to, "same.txt") is [1] && Read(to, "same (2).txt") is [2] && Read(to, "same (3).txt") is [3] &&
                      Read(Path.Join(to, "docs"), "note.txt") is [1] && Read(Path.Join(to, "docs (2)"), "note.txt") is [2] &&
                      Read(Path.Join(to, "docs (3)"), "note.txt") is [3],
                    $"Entries of one name from several folders overwrote each other with {policy}.");
            }

            var skipped = Folder(root, "to-skip");
            var skip = await new FileOperations().StartCopy(new TransferSelection(sources, new TransferDestination.Folder(skipped),
                ExistingFiles.Skip), deadline.Token).Completion.WaitAsync(deadline.Token);
            Check(skip is { Stopped: false, Counts.Skipped: 4 } && Read(skipped, "same.txt") is [1] &&
                  !System.IO.File.Exists(Path.Join(skipped, "same (2).txt")) && !Directory.Exists(Path.Join(skipped, "docs (2)")),
                "Skip did not keep the first entry of a name and skip the others.");
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    private static async Task CheckMoveAsync()
    {
        var root = Directory.CreateTempSubdirectory("pSyCo-SourceFolders-Move-");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        try
        {
            var first = Folder(root, "first");
            var second = Folder(root, "second");
            var third = Folder(root, "third");
            var gone = Path.Join(root.FullName, "gone");
            var to = Folder(root, "destination");
            Write(first, "one.txt", [1]);
            Write(second, "two.txt", [2]);
            Write(third, "three.txt", [3]);

            var move = new FileOperations().StartMove(new TransferSelection(
            [
                Source(first, File("one.txt")),
                Source(gone, File("lost.txt")),
                Source(second, File("two.txt")),
                Source(third, File("three.txt"), File("missing.txt"))
            ], new TransferDestination.Folder(to), ExistingFiles.Ask), deadline.Token);
            var taken = await move.DetachTakenAsync().WaitAsync(deadline.Token);
            var report = await move.Completion.WaitAsync(deadline.Token);

            Check(taken is not null && taken.Folders.Select(static folder => folder.Folder.Path).SequenceEqual([first, gone, second, third]),
                "The Move did not hand off the entries it takes from every folder.");
            Check(report is { Stopped: false, PreparationFailure: null, Counts.Completed: 3 } &&
                  report.Details.Single(item => item.Source == gone) is TransferItem.Edit { Outcome: not EntryEditOutcome.Applied } &&
                  report.Details.Single(item => item.Source == Path.Join(third, "missing.txt")) is
                      TransferItem.Edit { Outcome: not EntryEditOutcome.Applied } &&
                  Read(to, "one.txt") is [1] && Read(to, "two.txt") is [2] && Read(to, "three.txt") is [3] &&
                  !System.IO.File.Exists(Path.Join(first, "one.txt")) && !System.IO.File.Exists(Path.Join(third, "three.txt")),
                "A Move from several folders stopped at a missing folder or entry, or left a moved source.");
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    private static async Task CheckDeleteAsync()
    {
        var root = Directory.CreateTempSubdirectory("pSyCo-SourceFolders-Delete-");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        try
        {
            var first = Folder(root, "first");
            var second = Folder(root, "second");
            var third = Folder(root, "third");
            Write(first, "one.txt", [1]);
            Write(first, "kept.txt", [1]);
            Write(second, "two.txt", [2]);
            var inner = Directory.CreateDirectory(Path.Join(third, "inner")).FullName;
            Write(inner, "three.txt", [3]);

            var delete = new FileOperations().StartDelete(
            [
                Source(first, File("one.txt")),
                Source(second, File("two.txt"), File("missing.txt")),
                Source(third, Subfolder("inner"))
            ], deadline.Token);
            var taken = await delete.DetachTakenAsync().WaitAsync(deadline.Token);
            var report = await delete.Completion.WaitAsync(deadline.Token);

            Check(taken?.Folders.Length == 3 && report is { Stopped: false, Failure: null, Items: 4 } &&
                  report.Issues is [{ Outcome: DeleteOutcome.Failed } issue] && issue.Path == Path.Join(second, "missing.txt") &&
                  !System.IO.File.Exists(Path.Join(first, "one.txt")) && System.IO.File.Exists(Path.Join(first, "kept.txt")) &&
                  !System.IO.File.Exists(Path.Join(second, "two.txt")) && !Directory.Exists(inner),
                "A Delete from three folders kept a selected entry, removed another or did not name the missing entry by its path.");
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    private static async Task CheckTransferRecoveryAsync()
    {
        var root = Directory.CreateTempSubdirectory("pSyCo-SourceFolders-Recovery-");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        try
        {
            var first = Folder(root, "first");
            var second = Folder(root, "second");
            var third = Folder(root, "third");
            var to = Folder(root, "destination");
            var storage = Path.Join(root.FullName, "recovery");
            Write(first, "one.txt", [1]);
            Write(first, "skip.log", [5]);
            Write(second, "two.txt", [2]);
            Write(third, "conflict.txt", [3]);
            Write(to, "conflict.txt", [4]);
            var original = (await FileOperations.OpenAsync(storage, cancellationToken: deadline.Token)).Operations;
            var restarted = (await FileOperations.OpenAsync(storage, cancellationToken: deadline.Token)).Operations;

            var copy = original.StartCopy(new TransferSelection(
            [
                Source(first, File("one.txt"), File("skip.log")),
                Source(second, File("two.txt")),
                Source(third, File("conflict.txt"))
            ], new TransferDestination.Folder(to), ExistingFiles.Ask) { Filter = NameMask.Parse("*.txt") }, deadline.Token);
            await WaitForAsync(copy, static progress => progress is { Counts.Completed: 2, Questions.Count: 1 }, deadline.Token);
            await copy.StopAsync();
            Check((await copy.Completion.WaitAsync(deadline.Token)).Stopped, "The Copy from several folders did not stop.");

            var saved = (await restarted.ReadInterruptedOperationsAsync(deadline.Token)).Operations.Single();
            Check(saved.Kind == FileOperationKind.Copy && saved.Source == root.FullName && saved.Destination == to,
                "The recovery record of a Copy from several folders did not name the folder that holds them.");
            var resumed = restarted.ContinueTransfer(saved, deadline.Token);
            var waiting = await WaitForAsync(resumed, static progress => progress.Questions.Count == 1, deadline.Token);
            Check(resumed.Answer(waiting.Questions.Keys.Single(), TransferDecision.KeepBoth), "Continue did not ask about the existing file.");
            var done = await resumed.Completion.WaitAsync(deadline.Token);
            Check(done is { Stopped: false, Counts: { Completed: 1, AlreadyCurrent: 2, LeftOut: 1 } } &&
                  Read(to, "conflict.txt") is [4] && Read(to, "conflict (2).txt") is [3] &&
                  !System.IO.File.Exists(Path.Join(to, "skip.log")) &&
                  (await restarted.ReadInterruptedOperationsAsync(deadline.Token)).Operations.IsEmpty,
                "Continue in a second engine lost a folder, the filter or a captured entry, or kept its record.");
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    private static async Task CheckDeleteRecoveryAsync()
    {
        var root = Directory.CreateTempSubdirectory("pSyCo-SourceFolders-DeleteRecovery-");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        try
        {
            var first = Folder(root, "first");
            var second = Folder(root, "second");
            var storage = Folder(root, "recovery");
            Write(first, "one.txt", [1]);
            Write(second, "two.txt", [2]);

            // An engine that closed after it saved the record and before it removed anything.
            var recovery = new OperationRecovery(storage);
            using (var record = recovery.PrepareDelete(new([Saved(first, "one.txt"), Saved(second, "two.txt")]), deadline.Token))
                Check(record.BeforeChange(deadline.Token) is null, "The Delete record of two folders could not be saved.");

            var opened = await FileOperations.OpenAsync(storage, cancellationToken: deadline.Token);
            var saved = opened.Interrupted.Operations.Single();
            Check(saved.Kind == FileOperationKind.Delete && saved.Source == root.FullName,
                "The Delete record of two folders did not load or did not name the folder that holds them.");
            var continued = opened.Operations.ContinueDelete(saved, deadline.Token);
            var taken = await continued.DetachTakenAsync().WaitAsync(deadline.Token);
            var report = await continued.Completion.WaitAsync(deadline.Token);
            Check(taken?.Folders.Length == 2 && report is { Stopped: false, Failure: null, Items: 2, Issues.Count: 0 } &&
                  !System.IO.File.Exists(Path.Join(first, "one.txt")) && !System.IO.File.Exists(Path.Join(second, "two.txt")) &&
                  (await opened.Operations.ReadInterruptedOperationsAsync(deadline.Token)).Operations.IsEmpty,
                "Continue did not delete the saved entries of both folders or kept the record.");
        }
        finally
        {
            root.Delete(recursive: true);
        }

        static OperationRecovery.SavedDeleteFolder Saved(string folder, string name)
        {
            using var parent = ((EntryOpen.Opened)EntryHandle.OpenParent(folder)).Entry;
            using var child = ((EntryOpen.Opened)parent.OpenChild(name, EntryAccess.Inspect)).Entry;
            Check(parent.ReadIdentity(out var folderIdentity) == 0, "Could not identify a saved Delete folder.");
            Check(child.ReadIdentity(out var identity) == 0, "Could not identify a saved Delete entry.");
            var volume = OperationVolume.Read(parent) ?? throw new InvalidOperationException("Unknown volume.");
            return new(new(folder, folderIdentity), volume.Id, [new DeleteRoot(File(name), identity)]);
        }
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

    private static SourceFolder Source(string folder, params FolderEntry[] entries) => new(new FolderReference(folder), [.. entries]);

    private static FolderEntry File(string name) => new(name, FileAttributes.Normal, null, null);

    private static FolderEntry Subfolder(string name) => new(name, FileAttributes.Directory, null, null);

    private static string Folder(DirectoryInfo root, string name) => root.CreateSubdirectory(name).FullName;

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
