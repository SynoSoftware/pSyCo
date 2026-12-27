using System.Collections.Immutable;
using System.ComponentModel;
using System.Diagnostics;
using Syno.Files;

/// <summary>A retry as administrator. This process takes the place of the second one, so Windows asks nothing.</summary>
internal static class AdministratorChecks
{
    internal static async Task RunAsync()
    {
        CheckMessages();
        // Only an administrator can open the pipe.
        if (!Environment.IsPrivilegedProcess)
        {
            Console.WriteLine("SKIPPED: a retry as administrator needs a run as administrator.");
            return;
        }
        var root = Directory.CreateTempSubdirectory("pSyCo-Administrator-");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        try
        {
            await CheckCopyAsync(root.CreateSubdirectory("copy").FullName, deadline.Token);
            await CheckMoveAsync(root.CreateSubdirectory("move").FullName, deadline.Token);
            await CheckSameNamesAsync(root.CreateSubdirectory("names").FullName, deadline.Token);
            await CheckNamesOfNextSessionAsync(root.CreateSubdirectory("next").FullName, deadline.Token);
            await CheckRecordAsync(root.CreateSubdirectory("record").FullName, deadline.Token);
            await CheckRefusedAsync(root.CreateSubdirectory("refused").FullName, deadline.Token);
            await CheckDeleteAsync(root.CreateSubdirectory("delete").FullName, deadline.Token);
        }
        finally
        {
            root.Delete(recursive: true);
        }
        Console.WriteLine("PASS: a retry as administrator does only its own files, asks, pauses and ends as any other, and changes nothing after a No.");
    }

    // The source of a moved file is deleted only when it is the file that was copied, down to its last field.
    private static void CheckMessages()
    {
        var written = new DateTimeOffset(2026, 12, 24, 13, 57, 46, TimeSpan.Zero).AddTicks(7);
        TransferItem copied = new TransferItem.Copied(@"C:\a", @"D:\a", new EntryEditOutcome.Refused(@"C:\a", 5))
        {
            Leftover = new(1, 2, ulong.MaxValue),
            Output = new(new(3, 4, 5), new("a", TransferKind.FileLink, 6, written)
            {
                Identity = new(7, 8, 9), Tag = new(FileAttributes.ReadOnly, 10), Arrived = written, Link = new(11, "target", IsRelative: true)
            })
        };
        Check(copied == Administrator.Messages.Parse<TransferItem>(Administrator.Messages.Write(copied)), "A copied file lost part of what it is on its way to the second process.");
        TransferItem kept = new TransferItem.Kept("a", AlreadyCurrent: false) { Existing = new("b", new(1, written), new(null, null), IsSameDate: true) };
        Check(kept == Administrator.Messages.Parse<TransferItem>(Administrator.Messages.Write(kept)), "A kept file lost the file that it was kept for.");
    }

    private static async Task CheckCopyAsync(string root, CancellationToken token)
    {
        var from = Directory.CreateDirectory(Path.Join(root, "from")).FullName;
        var to = Directory.CreateDirectory(Path.Join(root, "to")).FullName;
        foreach (var name in new[] { "a.txt", "b.txt", "c.txt" })
            File.WriteAllText(Path.Join(from, name), "new " + name);
        var queue = new OperationQueue();
        var operations = new FileOperations(queue, deleteWorkers: 1);
        TransferRun copy;
        using (Hold(from, "a.txt"))
        using (Hold(from, "b.txt"))
        {
            copy = operations.StartCopy(new(from, to, [Entry("a.txt"), Entry("b.txt"), Entry("c.txt")], ExistingFiles.Ask), token);
            await copy.Completion.WaitAsync(token);
        }
        var failures = copy.ReadProgress().Progress.Failures;
        Check(failures.Count == 2, "The fixture did not leave two files.");

        // Another program made both names meanwhile, so the second process asks about them.
        File.WriteAllText(Path.Join(to, "a.txt"), "old");
        File.WriteAllText(Path.Join(to, "b.txt"), "old");
        File.WriteAllText(Path.Join(from, "c.txt"), "later");
        var retry = operations.Retry(copy, [.. failures.Select(static failure => failure.Item)], token, asAdministrator: Serve);
        var progress = await ProgressAsync(retry, static progress => progress.Questions.Count == 2, token);
        Check(!progress.AwaitsPermission, "A retry still waited for permission after it got it.");
        await TurnAsync(queue, retry.Id, static turn => turn.Mode == TurnMode.SetAside, token);
        var question = progress.Questions.Values.Single(static question => question.Source.EndsWith("a.txt", StringComparison.Ordinal));
        Check(retry.Answer(question.QuestionId, TransferDecision.Replace), "The answer was refused.");
        await ProgressAsync(retry, static progress => progress.Questions.Count == 1 && progress.Counts.Completed == 1, token);
        Check(File.ReadAllText(Path.Join(to, "a.txt")) == "new a.txt" && File.ReadAllText(Path.Join(to, "b.txt")) == "old",
            "The second process did another file than the answered one.");

        // A pause while the second question waits: its answer is carried out only after Resume.
        await TurnAsync(queue, retry.Id, static turn => turn.Mode == TurnMode.SetAside, token);
        Check(queue.SetPaused(retry.Id, true) && retry.Answer(progress.Questions.Keys.Single(id => id != question.QuestionId), TransferDecision.Replace),
            "The retry could not be paused or answered.");
        await TurnAsync(queue, retry.Id, static turn => turn is { Mode: TurnMode.Yielded, IsPaused: true }, token);
        Check(File.ReadAllText(Path.Join(to, "b.txt")) == "old" && queue.SetPaused(retry.Id, false), "A paused retry went on.");
        var report = await retry.Completion.WaitAsync(token);
        Check(report is { Stopped: false, PreparationFailure: null, Counts.Completed: 2 } && File.ReadAllText(Path.Join(to, "b.txt")) == "new b.txt" &&
              File.ReadAllText(Path.Join(to, "c.txt")) == "new c.txt" && retry.ReadProgress().Progress.Handled.Count >= 2,
            "The retry did not do its two files, did another one, or did not say what it did.");
    }

    // A Move within one volume needs no turn elsewhere. Here the turn tells the window that only answers are missing. All answers
    // come at once, and more of them than a pipe takes while nobody reads.
    private static async Task CheckMoveAsync(string root, CancellationToken token)
    {
        const int files = 200;
        var from = Directory.CreateDirectory(Path.Join(root, "from")).FullName;
        var to = Directory.CreateDirectory(Path.Join(root, "to")).FullName;
        string[] names = [.. Enumerable.Range(0, files).Select(static index => $"{index}.txt")];
        foreach (var name in names)
            File.WriteAllText(Path.Join(from, name), "new " + name);
        var queue = new OperationQueue();
        var operations = new FileOperations(queue, deleteWorkers: 1);
        TransferRun move;
        FileStream[] held = [.. names.Select(name => Hold(from, name))];
        try
        {
            move = operations.StartMove(new(from, to, [.. names.Select(static name => Entry(name))], ExistingFiles.Ask), token);
            await move.Completion.WaitAsync(token);
        }
        finally
        {
            foreach (var file in held)
                file.Dispose();
        }
        foreach (var name in names)
            File.WriteAllText(Path.Join(to, name), "old");
        var retry = operations.Retry(move, [.. move.ReadProgress().Progress.Failures.Select(static failure => failure.Item)], token, asAdministrator: Serve);
        var progress = await ProgressAsync(retry, static progress => progress.Questions.Count == files, token);
        await TurnAsync(queue, retry.Id, static turn => turn.Mode == TurnMode.SetAside, token);
        Check(progress.Questions.Keys.All(question => retry.Answer(question, TransferDecision.Replace)), "An answer was refused.");
        var report = await retry.Completion.WaitAsync(token);
        Check(report is { Stopped: false, Counts.Completed: files } && names.All(name => File.ReadAllText(Path.Join(to, name)) == "new " + name) &&
              !Directory.EnumerateFileSystemEntries(from).Any(), "A Move as administrator did not move its files after the answers.");
    }

    // Two entries want one name. The second one goes first, as administrator, and the other one then finds it there.
    private static async Task CheckSameNamesAsync(string root, CancellationToken token)
    {
        var folders = new[] { "first", "second" }.Select(name => Path.Join(root, name)).ToArray();
        var to = Directory.CreateDirectory(Path.Join(root, "to")).FullName;
        var operations = new FileOperations();
        // Both folders are away, so neither file gets a name at the destination.
        var move = operations.StartMove(new TransferSelection([.. folders.Select(static folder => new SourceFolder(new FolderReference(folder), [Entry("same.txt")]))],
            new TransferDestination.Folder(to), ExistingFiles.UpdateChanged), token);
        await move.Completion.WaitAsync(token);
        foreach (var folder in folders)
            File.WriteAllText(Path.Join(Directory.CreateDirectory(folder).FullName, "same.txt"), Path.GetFileName(folder));
        var failures = move.ReadProgress().Progress.Failures;
        Check(failures.Count == 2, "The fixture did not leave both files.");
        TransferItem Of(string folder) => failures.Single(failure => failure.Item.Source == Path.Join(folder, "same.txt")).Item;
        var refused = await operations.Retry(move, [Of(folders[1])], token, asAdministrator: static _ => null).Completion.WaitAsync(token);
        Check(refused.PreparationFailure is not null && File.Exists(Path.Join(folders[1], "same.txt")), "A process that did not start moved a file.");
        await operations.Retry(move, [Of(folders[1])], token, asAdministrator: Serve).Completion.WaitAsync(token);
        Check(File.ReadAllText(Path.Join(to, "same.txt")) == "second", "The Move as administrator did not give its file the free name.");
        await operations.Retry(move, [Of(folders[0])], token).Completion.WaitAsync(token);
        Check(File.ReadAllText(Path.Join(to, "same.txt")) == "second" && File.ReadAllText(Path.Join(to, "same (2).txt")) == "first",
            "A retry replaced the only copy of a file that a Move as administrator brought.");
    }

    // The record of the Move does not say which name the file got that the administrator process moved.
    private static async Task CheckNamesOfNextSessionAsync(string root, CancellationToken token)
    {
        var folders = new[] { "first", "second" }.Select(name => Directory.CreateDirectory(Path.Join(root, name)).FullName).ToArray();
        var to = Directory.CreateDirectory(Path.Join(root, "to")).FullName;
        var recovery = Path.Join(root, "recovery");
        foreach (var folder in folders)
            File.WriteAllText(Path.Join(folder, "same.txt"), Path.GetFileName(folder));
        File.WriteAllText(Path.Join(folders[1], "other.txt"), "other");
        var session = await FileOperations.OpenAsync(recovery, cancellationToken: token);
        using (Hold(folders[0], "same.txt"))
        {
            TransferRun move;
            using (Hold(folders[1], "same.txt"))
            {
                move = session.Operations.StartMove(new TransferSelection([new(new FolderReference(folders[0]), [Entry("same.txt")]),
                    new(new FolderReference(folders[1]), [Entry("same.txt"), Entry("other.txt")])], new TransferDestination.Folder(to), ExistingFiles.UpdateChanged), token);
                await move.Completion.WaitAsync(token);
            }
            var second = move.ReadProgress().Progress.Failures.Single(failure => failure.Item.Source == Path.Join(folders[1], "same.txt")).Item;
            await session.Operations.Retry(move, [second], token, asAdministrator: Serve).Completion.WaitAsync(token);
        }
        await session.Operations.ShutdownAsync();
        Check(!File.Exists(Path.Join(folders[1], "same.txt")) && File.Exists(Path.Join(folders[0], "same.txt")), "The fixture did not leave only the first file.");
        var next = await FileOperations.OpenAsync(recovery, cancellationToken: token);
        await next.Operations.ContinueTransfer(next.Interrupted.Operations.Single(), token).Completion.WaitAsync(token);
        await next.Operations.ShutdownAsync();
        Check(Directory.GetFiles(to).Select(File.ReadAllText).Order(StringComparer.Ordinal).SequenceEqual(["first", "other", "second"]),
            "A Move that went on in the next session replaced the only copy of a file.");
    }

    // The retry has no recovery record, so the one of the copy says what is left of both.
    private static async Task CheckRecordAsync(string root, CancellationToken token)
    {
        var from = Directory.CreateDirectory(Path.Join(root, "from")).FullName;
        var to = Directory.CreateDirectory(Path.Join(root, "to")).FullName;
        var recovery = Path.Join(root, "recovery");
        foreach (var name in new[] { "a.txt", "b.txt", "c.txt" })
            File.WriteAllText(Path.Join(from, name), name);
        var session = await FileOperations.OpenAsync(recovery, cancellationToken: token);
        TransferRun copy, retry;
        using (Hold(from, "b.txt"))
        {
            using (Hold(from, "a.txt"))
            {
                copy = session.Operations.StartCopy(new(from, to, [Entry("a.txt"), Entry("b.txt"), Entry("c.txt")], ExistingFiles.Ask), token);
                await copy.Completion.WaitAsync(token);
            }
            retry = session.Operations.Retry(copy, [.. copy.ReadProgress().Progress.Failures.Select(static failure => failure.Item)], token, asAdministrator: Serve);
            await retry.Completion.WaitAsync(token);
        }
        var left = retry.ReadProgress().Progress.Failures.Single().Item.Source;
        Check(File.Exists(Path.Join(to, "a.txt")) && left == Path.Join(from, "b.txt"), "The fixture did not leave one file.");
        await session.Operations.ShutdownAsync();
        session.Operations.SaveLeft([new(copy, static _ => false), new(retry, static _ => true)]);
        var next = await FileOperations.OpenAsync(recovery, cancellationToken: token);
        Check(next.Interrupted.Operations.Length == 1 && next.Left.IsEmpty, "A file that is left after a retry was not offered once.");
        await next.Operations.ShutdownAsync();

        session.Operations.Release(retry, [left]);
        next = await FileOperations.OpenAsync(recovery, cancellationToken: token);
        Check(next.Interrupted.Operations.IsEmpty, "A copy without anything left was offered again.");
        await next.Operations.ShutdownAsync();
    }

    private static async Task CheckRefusedAsync(string root, CancellationToken token)
    {
        var from = Directory.CreateDirectory(Path.Join(root, "from")).FullName;
        var to = Directory.CreateDirectory(Path.Join(root, "to")).FullName;
        File.WriteAllText(Path.Join(from, "a.txt"), "a");
        var operations = new FileOperations();
        TransferRun copy;
        using (Hold(from, "a.txt"))
        {
            copy = operations.StartCopy(new(from, to, [Entry("a.txt")], ExistingFiles.Ask), token);
            await copy.Completion.WaitAsync(token);
        }
        TransferItem[] items = [.. copy.ReadProgress().Progress.Failures.Select(static failure => failure.Item)];
        var report = await operations.Retry(copy, items, token, asAdministrator: static _ => throw new Win32Exception(1223)).Completion.WaitAsync(token);
        Check(report is { Stopped: true, PreparationFailure: null } && !File.Exists(Path.Join(to, "a.txt")), "A No did not end the retry quietly.");

        // The key holds the hash of the orders, so orders of another program never run.
        var served = Task.FromResult(0);
        report = await operations.Retry(copy, items, token, asAdministrator: key =>
        {
            served = Administrator.ServeAsync(key[..^1] + (key[^1] == '0' ? '1' : '0'));
            return Process.GetCurrentProcess();
        }).Completion.WaitAsync(token);
        Check(await served.WaitAsync(token) == 13 && report is { Stopped: false, PreparationFailure: not null } && !File.Exists(Path.Join(to, "a.txt")), "Orders ran that the command line did not name.");

        report = await operations.Retry(copy, items, token, asAdministrator: Serve).Completion.WaitAsync(token);
        Check(report is { Stopped: false, Counts.Completed: 1 } && File.ReadAllText(Path.Join(to, "a.txt")) == "a", "The file could not be tried again after a No.");
    }

    private static async Task CheckDeleteAsync(string root, CancellationToken token)
    {
        var folder = Directory.CreateDirectory(Path.Join(root, "folder")).FullName;
        File.WriteAllText(Path.Join(folder, "held.txt"), "held");
        var operations = new FileOperations();
        DeleteReport report;
        using (Hold(folder, "held.txt"))
            report = await operations.StartDelete(root, [Entry("folder", FileAttributes.Directory)], token).Completion.WaitAsync(token);
        File.WriteAllText(Path.Join(folder, "later.txt"), "later");
        var entries = report.Blocked;
        report = await operations.FinishDelete(report, entries, token, Serve).Completion.WaitAsync(token);
        Check(!File.Exists(Path.Join(folder, "held.txt")) && File.Exists(Path.Join(folder, "later.txt")) &&
              report.Finished.SequenceEqual([Path.Join(folder, "held.txt")]),
            "The second process deleted another file than the one that was left, or did not say what it deleted.");
    }

    private static Process Serve(string key)
    {
        _ = Administrator.ServeAsync(key);
        return Process.GetCurrentProcess();
    }

    private static async Task<TransferProgress> ProgressAsync(TransferRun run, Func<TransferProgress, bool> isReached, CancellationToken token)
    {
        while (true)
        {
            var snapshot = run.ReadProgress();
            if (isReached(snapshot.Progress))
                return snapshot.Progress;
            Check(!snapshot.Ended, "The run ended early.");
            await run.WaitForProgressAsync(snapshot, token);
        }
    }

    private static async Task TurnAsync(OperationQueue queue, OperationId id, Func<TurnStatus, bool> isReached, CancellationToken token)
    {
        while (queue.Snapshot() is var snapshot && !snapshot.Turns.Any(turn => turn.Turn == id && isReached(turn)))
            await queue.WaitForChangeAsync(snapshot.Sequence, token);
    }

    private static FileStream Hold(string folder, string name) => new(Path.Join(folder, name), FileMode.Open, FileAccess.Read, FileShare.None);

    private static FolderEntry Entry(string name, FileAttributes attributes = FileAttributes.Normal) => new(name, attributes, null, null);

    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
