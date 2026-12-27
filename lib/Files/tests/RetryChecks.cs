using System.Collections.Immutable;
using Syno.Files;

/// <summary>Items that a Copy could not do: they are known while the Copy still waits for an answer, they can run again
/// before it ends, and once they are done or given up the next session does not offer to continue the Copy.</summary>
internal static class RetryChecks
{
    internal static async Task RunAsync()
    {
        var root = Directory.CreateTempSubdirectory("pSyCo-Retry-");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        try
        {
            await CheckRetryAsync(root.CreateSubdirectory("retry").FullName, deadline.Token);
            await CheckGiveUpAsync(root.CreateSubdirectory("skip").FullName, deadline.Token);
            await CheckSameNamesAsync(root.CreateSubdirectory("names").FullName, deadline.Token);
            await CheckFolderBesideItselfAsync(root.CreateSubdirectory("beside").FullName, deadline.Token);
            await CheckContinuedNamesAsync(root.CreateSubdirectory("continued").FullName, retries: false, deadline.Token);
            await CheckContinuedNamesAsync(root.CreateSubdirectory("retried").FullName, retries: true, deadline.Token);
            await CheckRetriedBeforeRestartAsync(root.CreateSubdirectory("moved").FullName, isFirstRetried: false, deadline.Token);
            await CheckRetriedBeforeRestartAsync(root.CreateSubdirectory("recorded").FullName, isFirstRetried: true, deadline.Token);
            await CheckNumberedBeforeRestartAsync(root.CreateSubdirectory("numbered").FullName, deadline.Token);
            await CheckNumberOfAnswerAsync(root.CreateSubdirectory("answered").FullName, deadline.Token);
            CheckNamesOfRetry();
            await CheckContinuedFolderAsync(root.CreateSubdirectory("folders").FullName, deadline.Token);
            await CheckKeptAsync(root.CreateSubdirectory("kept").FullName, deadline.Token);
            CheckCoverage();
            CheckFailures();
        }
        finally
        {
            root.Delete(recursive: true);
        }
        Console.WriteLine("PASS: a failed file of a Copy runs again while the Copy waits for an answer, touches nothing else, and " +
            "leaves nothing to continue; so does one that is given up. A retry, and Continue after a restart, keep the names that the first run gave.");
    }

    private static async Task CheckRetryAsync(string root, CancellationToken token)
    {
        var (from, to, records) = Prepare(root);
        var held = Path.Join(from, "folder", "held.txt");
        var operations = (await FileOperations.OpenAsync(records, cancellationToken: token)).Operations;
        TransferRun copy;
        TransferProgress waiting;
        using (new FileStream(held, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            copy = operations.StartCopy(Select(from, to), token);
            waiting = await WaitAsync(copy, static progress => progress is { Questions.Count: 1, Failures.Count: 1 }, token);
        }
        var failure = waiting.Failures[0];
        var question = waiting.Questions.Values.Single();
        Check(failure is { Reason: TransferFailureReason.InUse, CanRetry: true } && failure.Item.Source == held && copy.CanRetry,
            "A Copy that waits for an answer did not name the file that was open.");
        Check(question is { SourceVersion.Size: 3, ExistingVersion.Size: 5 }, "The question did not carry both files' sizes.");

        // The person changed this copy meanwhile, and the retry must not touch it.
        var free = Path.Join(to, "folder", "free.txt");
        File.WriteAllText(free, "mine");
        var retry = operations.Retry(copy, [failure.Item], token);
        var retried = await retry.Completion.WaitAsync(token);
        Check(retried is { Stopped: false, CanRetireRecovery: true } && File.ReadAllText(Path.Join(to, "folder", "held.txt")) == "held" &&
              File.ReadAllText(free) == "mine", "The retry did not copy the released file, or touched another one.");
        Check(retry.ReadProgress().Progress.Handled is [var done] && done == held, "The retry did not say that it finished its file.");

        var gone = operations.Retry(copy, [new TransferItem.Edit(Path.Join(from, "folder", "gone.txt"), new EntryEditOutcome.UnresolvedPath(from))], token);
        await gone.Completion.WaitAsync(token);
        Check(gone.ReadProgress().Progress.Handled.IsEmpty, "A retry said that it finished a file that is no longer there.");

        Check(copy.Answer(question.QuestionId, TransferDecision.Skip), "The waiting Copy did not take its answer.");
        await copy.Completion.WaitAsync(token);
        Check(copy.ReadProgress().Progress.Handled.Contains(question.Source), "The Copy did not say that it carried out its answer.");
        await CheckNothingLeftAsync(operations, records, token);
    }

    private static async Task CheckGiveUpAsync(string root, CancellationToken token)
    {
        var (from, to, records) = Prepare(root);
        var held = Path.Join(from, "folder", "held.txt");
        var operations = (await FileOperations.OpenAsync(records, cancellationToken: token)).Operations;
        TransferRun copy;
        using (new FileStream(held, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            copy = operations.StartCopy(Select(from, to), token);
            var waiting = await WaitAsync(copy, static progress => progress is { Questions.Count: 1, Failures.Count: 1 }, token);
            copy.Answer(waiting.Questions.Keys.Single(), TransferDecision.Skip);
            await copy.Completion.WaitAsync(token);
        }
        operations.Release(copy, [held]);
        await CheckNothingLeftAsync(operations, records, token);
    }

    // "Replace older files" keeps a file that is not older and lists it, and the person can still take the source.
    private static async Task CheckKeptAsync(string root, CancellationToken token)
    {
        var from = Directory.CreateDirectory(Path.Join(root, "from", "folder")).FullName;
        var to = Directory.CreateDirectory(Path.Join(root, "to", "folder")).FullName;
        var date = new DateTime(2025, 3, 1, 12, 0, 0, DateTimeKind.Utc);
        foreach (var (name, days) in new[] { ("newer.txt", 1), ("older.txt", -1), ("same.txt", 0), ("both.txt", 1), ("saved.txt", 1) })
        {
            File.WriteAllText(Path.Join(from, name), "source");
            File.SetLastWriteTimeUtc(Path.Join(from, name), date);
            File.WriteAllText(Path.Join(to, name), "destination");
            File.SetLastWriteTimeUtc(Path.Join(to, name), date.AddDays(days));
        }
        foreach (var folder in new[] { from, to })
        {
            File.WriteAllText(Path.Join(folder, "equal.txt"), "equal");
            File.SetLastWriteTimeUtc(Path.Join(folder, "equal.txt"), date);
        }
        var operations = new FileOperations();
        var copy = operations.StartCopy(new(Path.GetDirectoryName(from)!, Path.GetDirectoryName(to)!,
            [new("folder", FileAttributes.Directory, null, null)], ExistingFiles.UpdateNewer), token);
        var report = await copy.Completion.WaitAsync(token);
        var kept = copy.ReadProgress().Progress.Failures;
        Check(report.Counts is { Completed: 1, AlreadyCurrent: 1, Skipped: 4 } && File.ReadAllText(Path.Join(to, "older.txt")) == "source" &&
              File.ReadAllText(Path.Join(to, "newer.txt")) == "destination" && kept.Count == 4 && kept.All(static item => item.Kept is not null && !item.CanRetry) &&
              Find("newer.txt") is { Reason: TransferFailureReason.KeptNewer } newer && newer.Kept!.Path == Path.Join(to, "newer.txt") &&
              Find("same.txt").Reason == TransferFailureReason.KeptSameDate,
            "A Copy did not list exactly the files that it kept because they are not older.");

        var replaced = operations.Retry(copy, [Find("newer.txt").Item, Find("same.txt").Item], token, ExistingFiles.UpdateChanged);
        await replaced.Completion.WaitAsync(token);
        var beside = operations.Retry(copy, [Find("both.txt").Item], token, ExistingFiles.KeepBoth);
        await beside.Completion.WaitAsync(token);
        Check(File.ReadAllText(Path.Join(to, "newer.txt")) == "source" && File.ReadAllText(Path.Join(to, "same.txt")) == "source" &&
              File.ReadAllText(Path.Join(to, "both.txt")) == "destination" && File.ReadAllText(Path.Join(to, "both (2).txt")) == "source" &&
              Directory.GetFiles(to).Length == 7 && replaced.ReadProgress().Progress.Handled.Count == 2,
            "Replace or Keep both did not finish exactly the kept files that the person chose.");

        File.WriteAllText(Path.Join(to, "saved.txt"), "saved since");
        var late = operations.Retry(copy, [Find("saved.txt").Item], token, ExistingFiles.UpdateChanged);
        await late.Completion.WaitAsync(token);
        Check(File.ReadAllText(Path.Join(to, "saved.txt")) == "saved since" &&
              late.ReadProgress().Progress.Failures is [{ Item: TransferItem.Edit { Outcome: EntryEditOutcome.DestinationChanged } }],
            "Replace overwrote a kept file that was saved after the list showed it.");

        TransferFailure Find(string name) => kept.Single(item => Path.GetFileName(item.Item.Source) == name);
    }

    // A retry holds only the entries that failed, and the file it finds under their name is the only copy of another one.
    private static async Task CheckSameNamesAsync(string root, CancellationToken token)
    {
        var first = Directory.CreateDirectory(Path.Join(root, "first")).FullName;
        var second = Directory.CreateDirectory(Path.Join(root, "second")).FullName;
        var missing = Path.Join(root, "missing");
        var late = Path.Join(missing, "same.txt");
        var to = Directory.CreateDirectory(Path.Join(root, "to")).FullName;
        File.WriteAllText(Path.Join(first, "same.txt"), "first");
        var held = Path.Join(second, "same.txt");
        File.WriteAllText(held, "second file");
        ImmutableArray<SourceFolder> sources = [.. new[] { first, second, missing }.Select(static folder =>
            new SourceFolder(new FolderReference(folder), [new("same.txt", FileAttributes.Normal, null, null)]))];

        var operations = new FileOperations();
        TransferRun move;
        using (new FileStream(held, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            move = operations.StartMove(new TransferSelection(sources, new TransferDestination.Folder(to), ExistingFiles.UpdateChanged), token);
            await move.Completion.WaitAsync(token);
        }
        var failures = move.ReadProgress().Progress.Failures;
        Check(failures.Select(static failure => failure.Item.Source).Order().SequenceEqual(new[] { late, held }.Order()) &&
              File.ReadAllText(Path.Join(to, "same.txt")) == "first", "The Move did not name the open file and the one in the missing folder.");

        Directory.CreateDirectory(missing);
        File.WriteAllText(late, "the third file");
        foreach (var source in new[] { held, late })
        {
            var item = failures.Single(failure => failure.Item.Source == source).Item;
            await operations.Retry(move, [item], token).Completion.WaitAsync(token);
        }
        Check(File.ReadAllText(Path.Join(to, "same.txt")) == "first" && File.ReadAllText(Path.Join(to, "same (2).txt")) == "second file" &&
              File.ReadAllText(Path.Join(to, "same (3).txt")) == "the third file" && !File.Exists(held),
            "A retry of a Move replaced the only copy of another file with the same name.");
    }

    private static async Task CheckFolderBesideItselfAsync(string root, CancellationToken token)
    {
        var folder = Directory.CreateDirectory(Path.Join(root, "folder")).FullName;
        var held = Path.Join(folder, "held.txt");
        File.WriteAllText(held, "held");
        File.WriteAllText(Path.Join(folder, "free.txt"), "free");
        var operations = new FileOperations();
        TransferRun copy;
        using (new FileStream(held, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            copy = operations.StartCopy(new TransferSelection(root, root, [new("folder", FileAttributes.Directory, null, null)],
                ExistingFiles.UpdateChanged), token);
            await copy.Completion.WaitAsync(token);
        }
        await operations.Retry(copy, [copy.ReadProgress().Progress.Failures.Single().Item], token).Completion.WaitAsync(token);
        Check(File.ReadAllText(Path.Join(root, "folder (2)", "held.txt")) == "held" &&
              File.ReadAllText(Path.Join(root, "folder (2)", "free.txt")) == "free" && Directory.GetDirectories(root).Length == 2,
            "A retry did not put the file into the numbered folder that the Copy made.");
    }

    // The first entry's file was moved, so after a restart only its order or the saved name says whose file is there.
    private static async Task CheckContinuedNamesAsync(string root, bool retries, CancellationToken token)
    {
        var first = Directory.CreateDirectory(Path.Join(root, "first")).FullName;
        var second = Directory.CreateDirectory(Path.Join(root, "second")).FullName;
        var to = Directory.CreateDirectory(Path.Join(root, "to")).FullName;
        var records = Directory.CreateDirectory(Path.Join(root, "records")).FullName;
        File.WriteAllText(Path.Join(first, "same.txt"), "first");
        var held = Path.Join(second, "same.txt");
        var other = Path.Join(second, "other.txt");
        File.WriteAllText(held, "second file");
        File.WriteAllText(other, "other");
        ImmutableArray<SourceFolder> sources = [await ReadFolderAsync(first, token), await ReadFolderAsync(second, token)];

        var operations = (await FileOperations.OpenAsync(records, cancellationToken: token)).Operations;
        using (new FileStream(held, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            TransferRun move;
            using (new FileStream(other, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                move = operations.StartMove(new TransferSelection(sources, new TransferDestination.Folder(to), ExistingFiles.UpdateChanged), token);
                await move.Completion.WaitAsync(token);
            }
            // The record of this retry lists only the second folder.
            if (retries)
                await operations.Retry(move, [.. move.ReadProgress().Progress.Failures.Select(static failure => failure.Item)], token)
                    .Completion.WaitAsync(token);
        }
        Check(File.ReadAllText(Path.Join(to, "same.txt")) == "first" && File.Exists(held) && File.Exists(other) != retries,
            "The Move did not leave exactly the files that were open.");
        await operations.ShutdownAsync().WaitAsync(token);
        // The two ends that a power loss leaves: zeros, and a name whose write was cut off.
        using (var torn = new BinaryWriter(new FileStream(Directory.GetFiles(records, "*.transfer").Single(), FileMode.Append)))
        {
            if (retries)
                torn.Write(new byte[64]);
            else
            {
                torn.Write(-5);
                torn.Write(128);
                torn.Write(new byte[22]);
            }
        }

        await ContinueAsync(records, token);
        Check(File.ReadAllText(Path.Join(to, "same.txt")) == "first" && File.ReadAllText(Path.Join(to, "same (2).txt")) == "second file" &&
              File.ReadAllText(Path.Join(to, "other.txt")) == "other" && !File.Exists(held),
            $"Continue of a Move replaced the only copy of another file with the same name (after a retry: {retries}).");
    }

    // A retry moves the second file and the second folder to the names that the first ones want too. No record says so, and Continue
    // must not replace the only copies.
    private static async Task CheckRetriedBeforeRestartAsync(string root, bool isFirstRetried, CancellationToken token)
    {
        var from = new[] { "first", "second" }.Select(name => Directory.CreateDirectory(Path.Join(root, name)).FullName).ToArray();
        var to = Directory.CreateDirectory(Path.Join(root, "to")).FullName;
        var records = Directory.CreateDirectory(Path.Join(root, "records")).FullName;
        foreach (var folder in from)
        {
            var name = Path.GetFileName(folder);
            Directory.CreateDirectory(Path.Join(folder, "sub"));
            foreach (var file in Files(folder))
                File.WriteAllText(file, name + Path.GetFileName(file));
        }
        var extra = Path.Join(from[0], "extra.txt");
        File.WriteAllText(extra, "extra");
        ImmutableArray<SourceFolder> sources = [await ReadFolderAsync(from[0], token), await ReadFolderAsync(from[1], token)];

        var operations = (await FileOperations.OpenAsync(records, cancellationToken: token)).Operations;
        TransferRun move;
        var first = Files(from[0]).Select(Hold).ToArray();
        var second = Files(from[1]).Append(extra).Select(Hold).ToArray();
        try
        {
            move = operations.StartMove(new TransferSelection(sources, new TransferDestination.Folder(to), ExistingFiles.UpdateChanged), token);
            await move.Completion.WaitAsync(token);
            Array.ForEach(second, static file => file.Dispose());
            // The first entries fail again, and the other file gives this retry a record that lists only them.
            if (isFirstRetried)
                await RetryAsync(from[0]);
            await RetryAsync(from[1]);
        }
        finally
        {
            Array.ForEach([.. first, .. second], static file => file.Dispose());
        }
        await operations.ShutdownAsync().WaitAsync(token);
        Check(Files(from[0]).All(File.Exists) && !Files(from[1]).Any(File.Exists), "The fixture did not leave exactly the first file and folder.");

        var next = await FileOperations.OpenAsync(records, cancellationToken: token);
        foreach (var interrupted in next.Interrupted.Operations)
            await next.Operations.ContinueTransfer(interrupted, token).Completion.WaitAsync(token);
        await next.Operations.ShutdownAsync().WaitAsync(token);
        string[] texts = [.. Directory.GetFiles(to, "*", SearchOption.AllDirectories).Select(File.ReadAllText).Order(StringComparer.Ordinal)];
        Check(texts.SequenceEqual(["extra", "firstdeep.txt", "firstsame.txt", "seconddeep.txt", "secondsame.txt"]),
            $"Continue replaced the only copy of a file that a retry had moved (the first was retried too: {isFirstRetried}): {string.Join(", ", texts)}.");

        async Task RetryAsync(string folder) => await operations.Retry(move, [.. move.ReadProgress().Progress.Failures
            .Select(static failure => failure.Item).Where(item => item.Source.StartsWith(folder + @"\", StringComparison.OrdinalIgnoreCase))], token)
            .Completion.WaitAsync(token);

        static string[] Files(string folder) => [Path.Join(folder, "same.txt"), Path.Join(folder, "sub", "deep.txt")];

        static FileStream Hold(string file) => new(file, FileMode.Open, FileAccess.Read, FileShare.Read);
    }

    // The number that a retry adds makes the very name that another selected file wants.
    private static async Task CheckNumberedBeforeRestartAsync(string root, CancellationToken token)
    {
        var from = new[] { "first", "second" }.Select(name => Directory.CreateDirectory(Path.Join(root, name)).FullName).ToArray();
        var to = Directory.CreateDirectory(Path.Join(root, "to")).FullName;
        var records = Directory.CreateDirectory(Path.Join(root, "records")).FullName;
        var (wants, numbered) = (Path.Join(from[0], "a (2).txt"), Path.Join(from[1], "a.txt"));
        File.WriteAllText(Path.Join(from[0], "a.txt"), "first");
        File.WriteAllText(wants, "wants");
        File.WriteAllText(numbered, "numbered");
        ImmutableArray<SourceFolder> sources = [await ReadFolderAsync(from[0], token), await ReadFolderAsync(from[1], token)];
        var operations = (await FileOperations.OpenAsync(records, cancellationToken: token)).Operations;
        using (new FileStream(wants, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            TransferRun move;
            using (new FileStream(numbered, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                move = operations.StartMove(new TransferSelection(sources, new TransferDestination.Folder(to), ExistingFiles.UpdateChanged), token);
                await move.Completion.WaitAsync(token);
            }
            var item = move.ReadProgress().Progress.Failures.Single(failure => failure.Item.Source == numbered).Item;
            await operations.Retry(move, [item], token).Completion.WaitAsync(token);
        }
        await operations.ShutdownAsync().WaitAsync(token);
        Check(File.Exists(wants) && File.ReadAllText(Path.Join(to, "a (2).txt")) == "numbered", "The fixture did not give the number that another file has.");
        await ContinueAsync(records, token);
        Check(Directory.GetFiles(to).Select(File.ReadAllText).Order(StringComparer.Ordinal).SequenceEqual(["first", "numbered", "wants"]),
            "Continue replaced the only copy of a file that had got a number.");
    }

    // The person answers Keep both, and another selected file already has the name that the number makes.
    private static async Task CheckNumberOfAnswerAsync(string root, CancellationToken token)
    {
        var from = Directory.CreateDirectory(Path.Join(root, "from")).FullName;
        var to = Directory.CreateDirectory(Path.Join(root, "to")).FullName;
        var wants = Path.Join(from, "a (2).txt");
        File.WriteAllText(Path.Join(from, "a.txt"), "answered");
        File.WriteAllText(wants, "wants");
        var old = Path.Join(to, "a.txt");
        File.WriteAllText(old, "old");
        File.SetAttributes(old, FileAttributes.ReadOnly);
        try
        {
            await AnswerAndRetryAsync();
        }
        finally
        {
            File.SetAttributes(old, FileAttributes.Normal);
        }
        Check(Directory.GetFiles(to).Select(File.ReadAllText).Order(StringComparer.Ordinal).SequenceEqual(["answered", "old", "wants"]),
            "A retry replaced the only copy of a file that an answer had given a number.");

        async Task AnswerAndRetryAsync()
        {
            var operations = new FileOperations();
            TransferRun move;
            using (new FileStream(wants, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                move = operations.StartMove(new TransferSelection([await ReadFolderAsync(from, token)], new TransferDestination.Folder(to),
                    ExistingFiles.UpdateChanged), token);
                var question = (await WaitAsync(move, static progress => progress is { Questions.Count: 1, Failures.Count: 1 }, token)).Questions.Keys.Single();
                Check(move.Answer(question, TransferDecision.KeepBoth), "The Move did not take its answer.");
                await move.Completion.WaitAsync(token);
            }
            Check(!File.Exists(Path.Join(from, "a.txt")) && File.Exists(wants), "The fixture did not leave only the file that was open.");
            await operations.Retry(move, [move.ReadProgress().Progress.Failures.Single().Item], token).Completion.WaitAsync(token);
        }
    }

    // The last name in a record counts, so a path that nobody has yet is named once.
    private static void CheckNamesOfRetry()
    {
        ImmutableArray<FolderEntry> sub = [new("sub", FileAttributes.Directory, null, null)], plain = [new("plain", FileAttributes.Directory, null, null)];
        var names = new SelectedNames(new TransferSource.Selections([new(@"C:\x", [.. sub, .. plain]), new(@"C:\y", sub)]));
        Check(names.NamesFor([(@"C:\x", [.. sub, .. plain]), (@"C:\y", sub)], @"D:\to").ToArray() is
            [{ Source: @"C:\x\sub", Path: @"D:\to\sub", IsNumberedFolder: false }], "A retry that has not started gave a name to the wrong entry.");
        Check(WindowsPath.WithoutNumber("a (2).txt") == "a.txt" && WindowsPath.WithoutNumber("v1.2 (13)") == "v1.2" &&
              WindowsPath.WithoutNumber("a (b).txt") is null && WindowsPath.WithoutNumber("a.txt") is null && WindowsPath.WithoutNumber("a (1).txt") is null && WindowsPath.WithoutNumber("a ().txt") is null,
            "A number in a name was not found, or something else was.");
    }

    private static async Task CheckContinuedFolderAsync(string root, CancellationToken token)
    {
        var first = Directory.CreateDirectory(Path.Join(root, "first")).FullName;
        var second = Directory.CreateDirectory(Path.Join(root, "second")).FullName;
        var to = Directory.CreateDirectory(Path.Join(root, "to")).FullName;
        var records = Directory.CreateDirectory(Path.Join(root, "records")).FullName;
        File.WriteAllText(Path.Join(Directory.CreateDirectory(Path.Join(first, "sub")).FullName, "first.txt"), "first");
        var folder = Directory.CreateDirectory(Path.Join(second, "sub")).FullName;
        File.WriteAllText(Path.Join(folder, "free.txt"), "free");
        var held = Path.Join(folder, "held.txt");
        File.WriteAllText(held, "held");
        ImmutableArray<SourceFolder> sources = [await ReadFolderAsync(first, token), await ReadFolderAsync(second, token)];

        var operations = (await FileOperations.OpenAsync(records, cancellationToken: token)).Operations;
        using (new FileStream(held, FileMode.Open, FileAccess.Read, FileShare.None))
            await operations.StartCopy(new TransferSelection(sources, new TransferDestination.Folder(to), ExistingFiles.UpdateChanged), token)
                .Completion.WaitAsync(token);
        await operations.ShutdownAsync().WaitAsync(token);

        await ContinueAsync(records, token);
        Check(File.ReadAllText(Path.Join(to, "sub (2)", "held.txt")) == "held" && File.Exists(Path.Join(to, "sub (2)", "free.txt")) &&
              Directory.GetFiles(Path.Join(to, "sub")) is [var only] && Path.GetFileName(only) == "first.txt" &&
              Directory.GetDirectories(to).Length == 2,
            "Continue did not put the file into the numbered folder that the Copy made.");
    }

    private static async Task ContinueAsync(string records, CancellationToken token)
    {
        var reopened = await FileOperations.OpenAsync(records, cancellationToken: token);
        await reopened.Operations.ContinueTransfer(reopened.Interrupted.Operations.Single(), token).Completion.WaitAsync(token);
        await reopened.Operations.ShutdownAsync().WaitAsync(token);
    }

    /// <summary>The folder with its entries as a panel selects them: Continue needs the identities that the listing gives.</summary>
    private static async Task<SourceFolder> ReadFolderAsync(string path, CancellationToken token)
    {
        await using var listing = await new Folders(index: null).OpenAsync(path, token);
        return new(new FolderReference(path),
            [.. listing.ReadPage(0, FolderListing.PageLimit).Rows.ToArray().Select(static row => row.Entry)]);
    }

    private static void CheckCoverage()
    {
        const string folder = @"C:\from\folder";
        const string held = @"C:\from\folder\held.txt";
        var report = new TransferReport([new TransferItem.Edit(held, new EntryEditOutcome.Refused(held, 32)),
            new TransferItem.Edit(folder, new EntryEditOutcome.Refused(folder, 64))], Stopped: false);
        Check(!report.IsCoveredBy(new EntryPaths((string[])[held])) && report.IsCoveredBy(new EntryPaths((string[])[folder])),
            "A folder that could not be read to its end counted as done with one file inside it.");
    }

    private static void CheckFailures()
    {
        const string source = @"C:\from\a.txt";
        const string target = @"D:\to\a.txt";
        Check(TransferFailure.From(new TransferItem.Copied(source, target, new EntryEditOutcome.Interrupted(source)), size: 1) is null &&
              TransferFailure.From(new TransferItem.Copied(source, target, new EntryEditOutcome.Refused(source, 32)), size: 1) is not null,
            "A file whose Move was stopped before its source went was listed as failed, or one that another program holds was not.");
        var incomplete = new EntryEditOutcome.ReplacementIncomplete(target, new EntryEditOutcome.Refused(target, 32));
        Check(TransferFailure.From(new TransferItem.Edit(source, incomplete), size: 1) is { Blocked: { IsInUse: true, Path: target } },
            "A replacement that another program blocked did not say which file is in use.");
    }

    // "same.txt" exists at the destination with another size, so the Copy asks about it.
    private static (string From, string To, string Records) Prepare(string root)
    {
        var from = Directory.CreateDirectory(Path.Join(root, "from")).FullName;
        var to = Directory.CreateDirectory(Path.Join(root, "to")).FullName;
        Directory.CreateDirectory(Path.Join(from, "folder"));
        File.WriteAllText(Path.Join(from, "folder", "held.txt"), "held");
        File.WriteAllText(Path.Join(from, "folder", "free.txt"), "free");
        File.WriteAllText(Path.Join(from, "same.txt"), "new");
        File.WriteAllText(Path.Join(to, "same.txt"), "older");
        return (from, to, Directory.CreateDirectory(Path.Join(root, "records")).FullName);
    }

    private static TransferSelection Select(string from, string to) => new(from, to,
        [new("folder", FileAttributes.Directory, null, null), new("same.txt", FileAttributes.Normal, null, null)], ExistingFiles.Ask);

    private static async Task CheckNothingLeftAsync(FileOperations operations, string records, CancellationToken token)
    {
        await operations.ShutdownAsync().WaitAsync(token);
        var reopened = await FileOperations.OpenAsync(records, cancellationToken: token);
        Check(reopened.Interrupted.Operations.IsEmpty, "The next session offered to continue a Copy with nothing left to do.");
        await reopened.Operations.ShutdownAsync().WaitAsync(token);
    }

    private static async Task<TransferProgress> WaitAsync(TransferRun run, Func<TransferProgress, bool> isReached, CancellationToken token)
    {
        while (true)
        {
            var snapshot = run.ReadProgress();
            if (isReached(snapshot.Progress))
                return snapshot.Progress;
            Check(!snapshot.Ended, "The Copy ended before it reached the expected state.");
            await run.WaitForProgressAsync(snapshot, token);
        }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
