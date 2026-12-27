using System.Security.AccessControl;
using System.Security.Principal;
using Syno.Files;

/// <summary>The tree comparison behind Synchronize folders, on real temporary folders.</summary>
internal static class TreeComparisonChecks
{
    private static readonly DateTime Time = new(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);

    internal static async Task RunAsync()
    {
        await CheckDifferencesAsync();
        await CheckUnreadableFolderAsync();
        await CheckStopAsync();
        await CheckFileMatchAsync();
        await CheckContentTotalAsync();
        await CheckUnreadableContentAsync();
        await CheckComparedSyncAsync();
        await CheckLeftSourceAsync();
        await CheckRetryByContentAsync();
        await CheckContinuedMatchAsync();
        await CheckContinuedCutOffAsync();
        await CheckFolderGoneAfterListingAsync();
        await CheckFailedCopyOutputAsync();
        await CheckDestinationReadFailureAsync();
        await CheckFolderAfterComparisonAsync();
        await CheckCaseRenameAfterComparisonAsync();
        await CheckMirrorIgnoringDatesAsync();
        Console.WriteLine("PASS: tree comparison by Sync's rule, By content with its total, and Ignore date, past an unreadable " +
            "folder or file, its Stop, a Sync that follows it past new folders and case renames and counts listed files that " +
            "left the source, Continue by its rule, Continue with Ignore date " +
            "that reads only the file its record names, and Mirror with Ignore date.");
    }

    private static async Task CheckFileMatchAsync()
    {
        // exFAT keeps 10 ms, HFS+ a second and FAT two seconds, and a copy can round the time up or down.
        var exact = new DateTimeOffset(2025, 3, 1, 12, 0, 3, TimeSpan.Zero).AddTicks(1234567);
        var second = new DateTimeOffset(2025, 3, 1, 12, 0, 3, TimeSpan.Zero);
        FileMatch strict = default;
        var local = new FileMatch() { AllowsHourApart = true };
        Check(strict.IsSameTime(exact, second.AddMilliseconds(120)) && strict.IsSameTime(exact, second.AddMilliseconds(130)) &&
              strict.IsSameTime(exact, second) && strict.IsSameTime(exact, second.AddSeconds(1)) && strict.IsSameTime(exact, second.AddSeconds(-1)),
            "A time that a drive rounded counted as another time.");
        Check(strict.IsSameTime(second.AddMilliseconds(120), exact) && strict.IsSameTime(second.AddSeconds(1), exact),
            "A time that the source's drive rounded counted as another time.");
        Check(!strict.IsSameTime(exact, second.AddMilliseconds(123)) && !strict.IsSameTime(exact, second.AddSeconds(2)) &&
              !strict.IsSameTime(exact, null) && !strict.IsSameTime(exact, second.AddHours(1)),
            "Another time counted as a rounded one.");
        Check(local.IsSameTime(exact, second.AddHours(1)) && local.IsSameTime(exact, exact.AddHours(-1)) && !local.IsSameTime(exact, second.AddHours(2)),
            "A drive that keeps local time was not allowed one hour, or was allowed two.");

        var root = Directory.CreateTempSubdirectory("pSyCo-TreeComparisonMatch-");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            var from = root.CreateSubdirectory("source").FullName;
            var to = root.CreateSubdirectory("destination").FullName;
            WriteBoth(from, to, "bytes.bin", [1, 2, 3], [1, 9, 3], Time);
            Write(new(from), "dated.bin", [4, 5], Time);
            Write(new(to), "dated.bin", [4, 5], Time.AddHours(1));
            WriteBoth(from, to, "same.bin", [6], [6], Time);
            var operations = new FileOperations();

            Check(await DifferencesAsync(operations, from, to, default, deadline.Token) is ["dated.bin"],
                "By size and date, files with other bytes counted as different, or files with other dates as the same.");
            Check(await DifferencesAsync(operations, from, to, new(ByContent: true), deadline.Token) is ["bytes.bin", "dated.bin"],
                "By content did not find files with the same size and date but other bytes.");
            Check(await DifferencesAsync(operations, from, to, new(IgnoreDate: true), deadline.Token) is [],
                "Ignore date still counted files with the same size and other dates as different.");
            Check(await DifferencesAsync(operations, from, to, new(ByContent: true, IgnoreDate: true), deadline.Token) is ["bytes.bin"],
                "By content with Ignore date did not call files with the same bytes and other dates the same.");
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    /// <summary>
    /// By content counts its files beside the comparison, so its progress gets a total while its rows arrive at once. A
    /// file that differs early counts its unread rest as done, so the progress reaches the total, and the count lists nothing.
    /// </summary>
    private static async Task CheckContentTotalAsync()
    {
        var root = Directory.CreateTempSubdirectory("pSyCo-TreeComparisonTotal-");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            var from = root.CreateSubdirectory("source").FullName;
            var to = root.CreateSubdirectory("destination").FullName;
            var bytes = new byte[3 << 20];
            var other = bytes.ToArray();
            other[0] = 1;
            WriteBoth(from, to, "big.bin", bytes, other, Time);
            WriteBoth(from, to, "same.bin", [6], [6], Time);
            Write(new(from), "new.bin", [1], Time);
            Write(new(to), "old.bin", [2], Time);

            // The count waits until the first rows arrive, so they must arrive without it.
            var counting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            TreeComparison.CountStarting = () => counting.Task;
            bool? rowsBeforeTotal = null;
            await foreach (var step in new FileOperations().CompareTreesAsync(from, to, listSame: false, new(ByContent: true), deadline.Token))
            {
                if (step is TreeComparisonStep.Page { Entries.IsEmpty: false } page && rowsBeforeTotal is null)
                {
                    rowsBeforeTotal = page.ContentTotal is null;
                    counting.TrySetResult();
                }
            }
            counting.TrySetResult();
            TreeComparison.CountStarting = null;
            Check(rowsBeforeTotal == true, "By content's first rows waited for its count.");

            // The comparison's content reads wait for the count here, so its last page carries the total.
            TreeComparison.ContentStarting = count => count.Wait(deadline.Token);
            TreeComparisonStep.Page? last = null;
            List<string> listed = [];
            await foreach (var step in new FileOperations().CompareTreesAsync(from, to, listSame: false, new(ByContent: true), deadline.Token))
            {
                if (step is not TreeComparisonStep.Page page)
                    continue;
                listed.AddRange(page.Entries.Select(static entry => entry.Path));
                last = page;
            }
            var total = new ContentTotal(2, (ulong)bytes.Length + 1);
            Check(last is { ContentFiles: 2 } && last.ContentTotal == total && last.ContentBytes == total.Bytes &&
                  listed.Order(StringComparer.Ordinal).SequenceEqual(["big.bin", "new.bin", "old.bin"]),
                "By content's total did not count the files it reads, its progress did not reach the total, " +
                "or its count listed entries a second time.");
        }
        finally
        {
            TreeComparison.CountStarting = null;
            TreeComparison.ContentStarting = null;
            root.Delete(recursive: true);
        }
    }

    private static async Task CheckUnreadableContentAsync()
    {
        var root = Directory.CreateTempSubdirectory("pSyCo-TreeComparisonUnreadable-");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var from = root.CreateSubdirectory("source").FullName;
        var to = root.CreateSubdirectory("destination").FullName;
        WriteBoth(from, to, "locked.bin", [1, 2], [1, 2], Time);
        var locked = new FileInfo(Path.Join(from, "locked.bin"));
        var deny = new FileSystemAccessRule(WindowsIdentity.GetCurrent().User!, FileSystemRights.ReadData, AccessControlType.Deny);
        var security = locked.GetAccessControl();
        try
        {
            security.AddAccessRule(deny);
            locked.SetAccessControl(security);
            var (entries, outcome) = await CompareAsync(new FileOperations(), from, to, listSame: false, deadline.Token,
                new(ByContent: true));
            Check(entries is [{ Path: "locked.bin", Difference: TreeDifference.Changed, Failure: EntryEditOutcome.Refused { WindowsError: 5 } }] &&
                  outcome is TreeComparisonStep.Compared { Totals: { CopyFiles: 1, Unreadable: 1, Same: 0 } },
                "A file By content could not read was not listed as different with its reason and counted.");
        }
        finally
        {
            security.RemoveAccessRule(deny);
            locked.SetAccessControl(security);
            root.Delete(recursive: true);
        }
    }

    private static async Task CheckComparedSyncAsync()
    {
        var root = Directory.CreateTempSubdirectory("pSyCo-TreeComparisonSync-");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            var from = root.CreateSubdirectory("source").FullName;
            var to = root.CreateSubdirectory("destination").FullName;
            WriteBoth(from, to, "bytes.bin", [1, 2, 3], [1, 9, 3], Time);
            Write(new(from), "dated.bin", [4, 5], Time);
            Write(new(to), "dated.bin", [4, 5], Time.AddHours(1));
            WriteBoth(from, to, "seen.bin", [6], [6], Time);
            WriteBoth(from, to, "late.bin", [7], [7], Time);
            // A folder without a difference is not read again.
            Directory.CreateDirectory(Path.Join(from, "same"));
            Directory.CreateDirectory(Path.Join(to, "same"));
            WriteBoth(Path.Join(from, "same"), Path.Join(to, "same"), "inner.bin", [1], [1], Time);
            var operations = new FileOperations();
            var match = new FileMatch(ByContent: true, IgnoreDate: true);
            var (entries, _) = await CompareAsync(operations, from, to, listSame: false, deadline.Token, match);

            // After the comparison, one destination file gets other bytes with its size and date kept, and one source file changes.
            WriteBoth(from, to, "seen.bin", [6], [8], Time);
            Write(new(from), "late.bin", [7, 7], Time.AddHours(2));
            var report = await operations.StartSync(new FolderReference(from), to, new ComparedTrees(match, entries), deadline.Token)
                .Completion.WaitAsync(deadline.Token);
            Check(report is { Stopped: false, Counts: { Completed: 2, AlreadyCurrent: 2 }, ChangedAfterComparison: 1 } &&
                  File.ReadAllBytes(Path.Join(to, "bytes.bin")) is [1, 2, 3] &&
                  File.GetLastWriteTimeUtc(Path.Join(to, "dated.bin")) == Time.AddHours(1) &&
                  File.ReadAllBytes(Path.Join(to, "seen.bin")) is [8] &&
                  File.ReadAllBytes(Path.Join(to, "late.bin")) is [7, 7],
                "Sync did not copy exactly the files its comparison listed, or did not compare again and count a file that changed after it.");
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    /// <summary>A retry of a file that a Sync by content could not copy still compares the content, also after Continue.</summary>
    private static async Task CheckRetryByContentAsync()
    {
        var root = Directory.CreateTempSubdirectory("pSyCo-TreeComparisonRetry-");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        try
        {
            var from = root.CreateSubdirectory("source").FullName;
            var to = root.CreateSubdirectory("destination").FullName;
            WriteBoth(from, to, "bytes.bin", [1, 2, 3], [1, 9, 3], Time);
            var operations = (await FileOperations.OpenAsync(root.CreateSubdirectory("recovery").FullName, cancellationToken: deadline.Token)).Operations;
            var match = new FileMatch(ByContent: true);
            var (entries, _) = await CompareAsync(operations, from, to, listSame: false, deadline.Token, match);
            TransferRun sync, again;
            using (File.Open(Path.Join(from, "bytes.bin"), FileMode.Open, FileAccess.Read, FileShare.None))
            {
                sync = operations.StartSync(new FolderReference(from), to, new ComparedTrees(match, entries), deadline.Token);
                await sync.Completion.WaitAsync(deadline.Token);
                again = operations.Retry(sync, [sync.ReadProgress().Progress.Failures.Single().Item], deadline.Token);
                await again.Completion.WaitAsync(deadline.Token);
            }
            Check(again.ReadProgress().Progress.Failures.Count == 1, "The retry did not list the file that was still open.");
            var saved = (await operations.ReadInterruptedOperationsAsync(deadline.Token)).Operations.Single();
            await operations.ContinueTransfer(saved, deadline.Token).Completion.WaitAsync(deadline.Token);
            Check(File.ReadAllBytes(Path.Join(to, "bytes.bin")) is [1, 2, 3], "Continue called a file with other bytes the same.");

            WriteBoth(from, to, "bytes.bin", [1, 2, 3], [1, 9, 3], Time);
            await operations.Retry(sync, [sync.ReadProgress().Progress.Failures.Single().Item], deadline.Token).Completion.WaitAsync(deadline.Token);
            Check(File.ReadAllBytes(Path.Join(to, "bytes.bin")) is [1, 2, 3], "A retry called a file with other bytes the same.");
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    /// <summary>Listed files that leave the source before the Sync runs are counted, so its notice says what it did not copy.</summary>
    private static async Task CheckLeftSourceAsync()
    {
        var root = Directory.CreateTempSubdirectory("pSyCo-TreeComparisonLeft-");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            var from = root.CreateSubdirectory("source").FullName;
            var to = root.CreateSubdirectory("destination").FullName;
            Write(new(from), "kept.bin", [1], Time);
            Write(new(from), "gone.bin", [2], Time);
            const string sub = "sub";
            WriteBoth(Directory.CreateDirectory(Path.Join(from, sub)).FullName, Directory.CreateDirectory(Path.Join(to, sub)).FullName,
                "a.bin", [1, 2], [9], Time);
            Write(new(Path.Join(from, sub)), "b.bin", [3], Time);
            WriteBoth(Directory.CreateDirectory(Path.Join(from, "folder")).FullName, Directory.CreateDirectory(Path.Join(to, "folder")).FullName,
                "x.bin", [4, 5], [6], Time);
            var operations = new FileOperations();
            var (entries, _) = await CompareAsync(operations, from, to, listSame: false, deadline.Token);

            File.Delete(Path.Join(from, "gone.bin"));
            File.Delete(Path.Join(from, sub, "b.bin"));
            Directory.Delete(Path.Join(from, "folder"), recursive: true);
            var report = await operations.StartSync(new FolderReference(from), to, new ComparedTrees(default, entries), deadline.Token)
                .Completion.WaitAsync(deadline.Token);
            Check(entries.Count == 5 && report is { Stopped: false, LeftSourceAfterComparison: 3, ChangedAfterComparison: 0 } &&
                  File.ReadAllBytes(Path.Join(to, "kept.bin")) is [1] && File.ReadAllBytes(Path.Join(to, sub, "a.bin")) is [1, 2],
                "Sync did not count the listed files that left the source before it ran: a file, a file in a folder, " +
                "and a folder that left whole.");
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    private static async Task CheckContinuedMatchAsync()
    {
        var root = Directory.CreateTempSubdirectory("pSyCo-TreeComparisonContinue-");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            var from = root.CreateSubdirectory("source").FullName;
            var to = root.CreateSubdirectory("destination").FullName;
            var storage = root.CreateSubdirectory("recovery").FullName;
            var operations = (await FileOperations.OpenAsync(storage, cancellationToken: deadline.Token)).Operations;
            var later = Time.AddHours(1);
            // Each case: the saved rule, the destination's bytes and date, and whether Continue keeps the file as the
            // first run would. A record without a rule is the earlier format, so it continues by size and date. A
            // partial copy has the full size and another date, and Continue must read it before keeping it.
            (FileMatch Match, byte[] Bytes, DateTime Modified, bool Kept, string Case)[] cases =
            [
                (new(IgnoreDate: true), [4, 5], later, true, "Ignore date with the same bytes and another date"),
                (default, [4, 5], later, false, "no rule with another date"),
                (new(IgnoreDate: true), [4, 0], later, false, "Ignore date with a partial copy"),
                (new(ByContent: true), [4, 0], Time, false, "By content with other bytes and the same date"),
                (new(IgnoreDate: true), [4, 0], Time, true, "Ignore date with other bytes and the same date")
            ];
            foreach (var (match, bytes, modified, kept, name) in cases)
            {
                Write(new(from), "dated.bin", [4, 5], Time);
                Write(new(to), "dated.bin", bytes, modified);
                SaveInterruptedSync(new OperationRecovery(storage), from, to, match, deadline.Token);
                var saved = (await operations.ReadInterruptedOperationsAsync(deadline.Token)).Operations.Single();
                var report = await operations.ContinueTransfer(saved, deadline.Token).Completion.WaitAsync(deadline.Token);
                Check(report is { Stopped: false, Details.IsEmpty: true } &&
                      report.Counts.AlreadyCurrent == (kept ? 1 : 0) && report.Counts.Completed == (kept ? 0 : 1) &&
                      File.ReadAllBytes(Path.Join(to, "dated.bin")).SequenceEqual(kept ? bytes : new byte[] { 4, 5 }) &&
                      File.GetLastWriteTimeUtc(Path.Join(to, "dated.bin")) == (kept ? modified : Time) &&
                      (await operations.ReadInterruptedOperationsAsync(deadline.Token)).Operations.IsEmpty,
                    $"Continue did not act as the first run of its saved rule would: {name}.");
            }
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    // The destination is listed once, so a folder can go away before the Sync reaches it.
    private static async Task CheckFolderGoneAfterListingAsync()
    {
        var root = Directory.CreateTempSubdirectory("pSyCo-TreeComparisonGone-");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        try
        {
            var from = root.CreateSubdirectory("source");
            var to = root.CreateSubdirectory("destination");
            var storage = root.CreateSubdirectory("recovery").FullName;
            var operations = (await FileOperations.OpenAsync(storage, cancellationToken: deadline.Token)).Operations;
            foreach (var name in new[] { "a", "b" })
            {
                Write(from.CreateSubdirectory(name), "file.bin", [1, 2], Time);
                Write(to.CreateSubdirectory(name), "file.bin", [8, 8], Time.AddHours(1));
            }
            FileTransfer.ContentCompareStarting = _ =>
            {
                if (Directory.Exists(Path.Join(to.FullName, "b")))
                    Directory.Delete(Path.Join(to.FullName, "b"), recursive: true);
            };
            SaveInterruptedSync(new OperationRecovery(storage), from.FullName, to.FullName, new(IgnoreDate: true), deadline.Token);
            var saved = (await operations.ReadInterruptedOperationsAsync(deadline.Token)).Operations.Single();
            var report = await operations.ContinueTransfer(saved, deadline.Token).Completion.WaitAsync(deadline.Token);
            Check(report is { Stopped: false, Details.IsEmpty: true, Counts.Completed: 2 } &&
                  File.ReadAllBytes(Path.Join(to.FullName, "b", "file.bin")) is [1, 2],
                "A Sync did not make a destination folder again that was deleted after it was listed.");
        }
        finally
        {
            FileTransfer.ContentCompareStarting = null;
            root.Delete(recursive: true);
        }
    }

    /// <summary>
    /// A Sync with Ignore date on a destination whose dates all differ. A record that names the cut-off file and ends with
    /// the end marker lets Continue resume that file and keep the others unread; a record without them reads every file.
    /// </summary>
    private static async Task CheckContinuedCutOffAsync()
    {
        var root = Directory.CreateTempSubdirectory("pSyCo-TreeComparisonCutOff-");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        List<string> compared = [];
        FileTransfer.ContentCompareStarting = path =>
        {
            lock (compared)
                compared.Add(Path.GetFileName(path));
        };
        try
        {
            var from = root.CreateSubdirectory("source");
            var to = root.CreateSubdirectory("destination");
            var storage = root.CreateSubdirectory("recovery").FullName;
            var operations = (await FileOperations.OpenAsync(storage, cancellationToken: deadline.Token)).Operations;
            var match = new FileMatch(IgnoreDate: true);
            var later = Time.AddHours(1);
            var bytes = new byte[300 * 1024];
            bytes.AsSpan().Fill(17);
            var cut = bytes.ToArray();
            cut.AsSpan(128 * 1024).Clear();

            foreach (var named in new[] { true, false })
            {
                compared.Clear();
                Write(from, "cut.bin", bytes, Time);
                Write(from, "a.bin", [1, 2], Time);
                Write(from, "b.bin", [3, 4], Time);
                Write(to, "cut.bin", cut, later);
                Write(to, "a.bin", [9, 9], later);
                Write(to, "b.bin", [8, 8], later);
                if (named)
                    SaveStoppedSync(new OperationRecovery(storage), from.FullName, to.FullName, match, "cut.bin", deadline.Token);
                else
                    SaveInterruptedSync(new OperationRecovery(storage), from.FullName, to.FullName, match, deadline.Token);

                var saved = (await operations.ReadInterruptedOperationsAsync(deadline.Token)).Operations.Single();
                var report = await operations.ContinueTransfer(saved, deadline.Token).Completion.WaitAsync(deadline.Token);
                var output = Path.Join(to.FullName, "cut.bin");
                Check(report is { Stopped: false } && File.ReadAllBytes(output).AsSpan().SequenceEqual(bytes) &&
                      File.GetLastWriteTimeUtc(output) == Time &&
                      (await operations.ReadInterruptedOperationsAsync(deadline.Token)).Operations.IsEmpty,
                    $"Continue did not complete the cut-off file or retire its record (named: {named}).");
                if (named)
                    Check(compared.Count == 0 && report.Counts is { Completed: 1, AlreadyCurrent: 2 } &&
                          File.ReadAllBytes(Path.Join(to.FullName, "a.bin")) is [9, 9],
                        $"Continue read files that its record says it did not write: {string.Join(", ", compared)}.");
                else
                    Check(compared.Order(StringComparer.Ordinal).SequenceEqual(["a.bin", "b.bin", "cut.bin"]) &&
                          report.Counts.Completed == 3 && File.ReadAllBytes(Path.Join(to.FullName, "a.bin")) is [1, 2],
                        "A record without the end marker did not take the safe path of reading every file with another date.");
            }

            // A second hard link stops Continue from resuming the named file in place, so Sync's plan reads and replaces it.
            Write(to, "cut.bin", cut, later);
            Check(CreateHardLink(Path.Join(to.FullName, "cut link.bin"), Path.Join(to.FullName, "cut.bin"), 0),
                "Could not link the cut-off file.");
            compared.Clear();
            SaveStoppedSync(new OperationRecovery(storage), from.FullName, to.FullName, match, "cut.bin", deadline.Token);
            var linked = (await operations.ReadInterruptedOperationsAsync(deadline.Token)).Operations.Single();
            var replaced = await operations.ContinueTransfer(linked, deadline.Token).Completion.WaitAsync(deadline.Token);
            Check(replaced is { Stopped: false, Counts.Completed: 1 } &&
                  !replaced.Details.Any(static item => item is TransferItem.Conflict) && compared.Contains("cut.bin") &&
                  File.ReadAllBytes(Path.Join(to.FullName, "cut.bin")).AsSpan().SequenceEqual(bytes),
                "A named cut-off file that Continue could not resume was not compared and replaced by Sync's plan.");

            // A continued run that ends without a clean exit must not leave the earlier run's end marker as its own.
            var recovery = new OperationRecovery(storage);
            SaveStoppedSync(recovery, from.FullName, to.FullName, match, "cut.bin", deadline.Token);
            var id = (await operations.ReadInterruptedOperationsAsync(deadline.Token)).Operations.Single().Id;
            Check(recovery.Claim(id, FileOperationKind.Sync, deadline.Token, out var first) is null &&
                  first!.Intent is OperationRecovery.Saved.Transfer { RunEnded: true }, "The stopped Sync's record lost its end marker.");
            first!.Dispose();
            Check(recovery.Claim(id, FileOperationKind.Sync, deadline.Token, out var second) is null &&
                  second!.Intent is OperationRecovery.Saved.Transfer { RunEnded: false, Fragments.Count: 1 },
                "A continued run that did not end kept the earlier run's end marker, or lost the named file.");
            second!.Dispose();
        }
        finally
        {
            FileTransfer.ContentCompareStarting = null;
            root.Delete(recursive: true);
        }
    }

    /// <summary>
    /// A copy of a Sync with Ignore date fails after its first chunk, and its output survives Windows' delete because
    /// it is read-only. The run ends with the record and its end marker, so the record must name that output.
    /// </summary>
    private static async Task CheckFailedCopyOutputAsync()
    {
        var root = Directory.CreateTempSubdirectory("pSyCo-TreeComparisonFailedCopy-");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var output = Path.Join(root.FullName, "destination", "big.bin");
        FileCopy.ChunkFinished = name =>
        {
            if (name != "big.bin")
                return 0;
            File.SetAttributes(output, FileAttributes.ReadOnly);
            // ERROR_READ_FAULT
            return unchecked((int)0x8007001E);
        };
        try
        {
            var from = root.CreateSubdirectory("source");
            var to = root.CreateSubdirectory("destination");
            var storage = root.CreateSubdirectory("recovery").FullName;
            var operations = (await FileOperations.OpenAsync(storage, cancellationToken: deadline.Token)).Operations;
            var bytes = new byte[8 << 20];
            Random.Shared.NextBytes(bytes);
            Write(from, "big.bin", bytes, Time);
            var match = new FileMatch(IgnoreDate: true);
            var (entries, _) = await CompareAsync(operations, from.FullName, to.FullName, listSame: false, deadline.Token, match);
            var failed = await operations.StartSync(new FolderReference(from.FullName), to.FullName, new ComparedTrees(match, entries),
                deadline.Token).Completion.WaitAsync(deadline.Token);
            FileCopy.ChunkFinished = null;
            Check(failed.Details is [TransferItem.Edit { Outcome: EntryEditOutcome.CopyFailed }] &&
                  new FileInfo(output) is { Exists: true, Length: var length } && length == bytes.Length,
                "The fixture's failed copy did not leave its output at the full size.");
            File.SetAttributes(output, FileAttributes.Normal);

            var saved = (await operations.ReadInterruptedOperationsAsync(deadline.Token)).Operations.Single();
            var report = await operations.ContinueTransfer(saved, deadline.Token).Completion.WaitAsync(deadline.Token);
            Check(report is { Stopped: false, Counts: { Completed: 1, AlreadyCurrent: 0 } } &&
                  File.ReadAllBytes(output).AsSpan().SequenceEqual(bytes),
                "Continue kept the output of a failed copy that its record did not name.");
        }
        finally
        {
            FileCopy.ChunkFinished = null;
            if (File.Exists(output))
                File.SetAttributes(output, FileAttributes.Normal);
            root.Delete(recursive: true);
        }
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", EntryPoint = "CreateHardLinkW",
        CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateHardLink(string fileName, string existingFileName, nint securityAttributes);

    /// <summary>Saves the record that a stopped Sync leaves: its header, the file it cut off, and the end marker.</summary>
    private static void SaveStoppedSync(OperationRecovery recovery, string source, string destination, FileMatch match,
        string cutOff, CancellationToken token)
    {
        using var from = ((EntryOpen.Opened)EntryHandle.OpenParent(source)).Entry;
        using var to = ((EntryOpen.Opened)EntryHandle.OpenParent(destination)).Entry;
        var sourceError = from.ReadIdentity(out var sourceId);
        var destinationError = to.ReadIdentity(out var destinationId);
        Check(sourceError == 0 && destinationError == 0, "Could not identify the fixture folders.");
        var volume = OperationVolume.Read(from) ?? throw new InvalidOperationException("Could not identify the test volume.");
        var scope = new TransferScope(OperationId.Create(), FileOperationKind.Sync, new TransferSource.Folder(source) { Match = match },
            destination);
        using var record = recovery.Prepare(scope, [new(new(source, sourceId), volume.Id, [])], new(destination, destinationId),
            volume.Id, ExistingFiles.UpdateChanged, token);
        Check(record.BeforeChange(token) is null &&
              record.SaveFragment(new(sourceId, cutOff, ReadIdentity(from, cutOff)), new(destinationId, cutOff, ReadIdentity(to, cutOff)))
                  is null,
            "The stopped Sync could not be saved.");
        record.Finish(new TransferReport([], Stopped: true));

        static EntryIdentity ReadIdentity(EntryHandle parent, string name)
        {
            using var entry = ((EntryOpen.Opened)parent.OpenChild(name, EntryAccess.Inspect)).Entry;
            return entry.ReadIdentity(out var identity) == 0 ? identity : throw new InvalidOperationException("Could not identify " + name);
        }
    }

    private static async Task CheckDestinationReadFailureAsync()
    {
        var root = Directory.CreateTempSubdirectory("pSyCo-TreeComparisonLocked-");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            var from = root.CreateSubdirectory("source").FullName;
            var to = root.CreateSubdirectory("destination").FullName;
            WriteBoth(from, to, "locked.bin", [1, 2], [1, 2], Time);
            var locked = Path.Join(to, "locked.bin");
            // The comparison opens the file, and its read of the locked bytes fails.
            using (var holder = new FileStream(locked, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete))
            {
                holder.Lock(0, 2);
                var (entries, _) = await CompareAsync(new FileOperations(), from, to, listSame: false, deadline.Token,
                    new(ByContent: true));
                Check(entries is [{ Difference: TreeDifference.Changed, Failure: EntryEditOutcome.CopyFailed { Path: var path } }] &&
                      path == locked,
                    "A destination file that By content could not read was reported under the source's path.");
                holder.Unlock(0, 2);
            }
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    private static async Task CheckFolderAfterComparisonAsync()
    {
        var root = Directory.CreateTempSubdirectory("pSyCo-TreeComparisonNewFolder-");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            var from = root.CreateSubdirectory("source").FullName;
            var to = root.CreateSubdirectory("destination").FullName;
            Write(Directory.CreateDirectory(Path.Join(to, "X")), "f.bin", [1, 2], Time);
            var operations = new FileOperations();
            var match = new FileMatch(ByContent: true);
            var (entries, _) = await CompareAsync(operations, from, to, listSame: false, deadline.Token, match);

            // The comparison listed X as the destination's alone, so it never read X as a pair.
            Write(Directory.CreateDirectory(Path.Join(from, "X")), "f.bin", [3, 4], Time);
            var report = await operations.StartSync(new FolderReference(from), to, new ComparedTrees(match, entries), deadline.Token)
                .Completion.WaitAsync(deadline.Token);
            Check(entries is [{ Path: "X", Difference: TreeDifference.DestinationOnly }] &&
                  // The merged folder and the replaced file are the two completed items.
                  report is { Counts.Completed: 2, Counts.AlreadyCurrent: 0, ChangedAfterComparison: 1 } &&
                  File.ReadAllBytes(Path.Join(to, "X", "f.bin")) is [3, 4],
                "A source folder that appeared after the comparison was taken as a compared pair: its files were kept unread.");
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    private static async Task CheckCaseRenameAfterComparisonAsync()
    {
        var root = Directory.CreateTempSubdirectory("pSyCo-TreeComparisonCase-");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            var from = root.CreateSubdirectory("source").FullName;
            var to = root.CreateSubdirectory("destination").FullName;
            WriteBoth(Directory.CreateDirectory(Path.Join(from, "Docs")).FullName, Directory.CreateDirectory(Path.Join(to, "Docs")).FullName,
                "a.bin", [1, 2, 3], [1, 9, 3], Time);
            var operations = new FileOperations();
            var match = new FileMatch(ByContent: true);
            var (entries, _) = await CompareAsync(operations, from, to, listSame: false, deadline.Token, match);

            // The destination does not tell names apart by case, so the comparison and Sync match "docs" with "Docs".
            Directory.Move(Path.Join(from, "Docs"), Path.Join(from, "renaming"));
            Directory.Move(Path.Join(from, "renaming"), Path.Join(from, "docs"));
            var report = await operations.StartSync(new FolderReference(from), to, new ComparedTrees(match, entries), deadline.Token)
                .Completion.WaitAsync(deadline.Token);
            Check(entries is [{ Difference: TreeDifference.Changed }] &&
                  report is { Counts.Completed: 2, Counts.AlreadyCurrent: 0, ChangedAfterComparison: 0 } &&
                  File.ReadAllBytes(Path.Join(to, "Docs", "a.bin")) is [1, 2, 3],
                "Sync lost a listed file after its folder's name changed only in case.");
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    private static async Task CheckMirrorIgnoringDatesAsync()
    {
        var root = Directory.CreateTempSubdirectory("pSyCo-TreeComparisonMirror-");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            var from = root.CreateSubdirectory("source").FullName;
            var to = root.CreateSubdirectory("destination").FullName;
            Write(new(from), "dated.bin", [4, 5], Time);
            Write(new(to), "dated.bin", [4, 5], Time.AddHours(1));
            Write(new(to), "extra.bin", [9], Time);
            var operations = new FileOperations();
            var match = new FileMatch(IgnoreDate: true);
            var (entries, _) = await CompareAsync(operations, from, to, listSame: false, deadline.Token, match);
            var mirror = operations.StartMirror(new FolderReference(from), to, new ComparedTrees(match, entries), deadline.Token);
            while (mirror.ReadProgress() is { Progress.MirrorQuestion: null } observed)
            {
                Check(!observed.Ended, "Mirror ended before it asked about the extra file.");
                await mirror.WaitForProgressAsync(observed, deadline.Token);
            }
            Check(mirror.Answer(MirrorDecision.DeleteThem), "Mirror refused the deletion consent.");
            var report = await mirror.Completion.WaitAsync(deadline.Token);
            Check(report is { Stopped: false, Counts.AlreadyCurrent: 1, Mirror: { Removed: 1, Refusals.IsEmpty: true, Failure: null } } &&
                  !File.Exists(Path.Join(to, "extra.bin")) && File.ReadAllBytes(Path.Join(to, "dated.bin")) is [4, 5] &&
                  File.GetLastWriteTimeUtc(Path.Join(to, "dated.bin")) == Time.AddHours(1),
                "A file Sync kept by Ignore date blocked Mirror's deletions, or Mirror deleted more than the extra file.");
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    private static void SaveInterruptedSync(OperationRecovery recovery, string source, string destination, FileMatch match,
        CancellationToken token)
    {
        using var from = ((EntryOpen.Opened)EntryHandle.OpenParent(source)).Entry;
        using var to = ((EntryOpen.Opened)EntryHandle.OpenParent(destination)).Entry;
        var sourceError = from.ReadIdentity(out var sourceId);
        var destinationError = to.ReadIdentity(out var destinationId);
        Check(sourceError == 0 && destinationError == 0, "Could not identify the fixture folders.");
        var volume = OperationVolume.Read(from) ?? throw new InvalidOperationException("Could not identify the test volume.");
        var scope = new TransferScope(OperationId.Create(), FileOperationKind.Sync, new TransferSource.Folder(source) { Match = match },
            destination);
        using var record = recovery.Prepare(scope, [new(new(source, sourceId), volume.Id, [])], new(destination, destinationId),
            volume.Id, ExistingFiles.UpdateChanged, token);
        Check(record.BeforeChange(token) is null, "The interrupted Sync could not be saved.");
    }

    private static async Task<string[]> DifferencesAsync(FileOperations operations, string source, string destination,
        FileMatch match, CancellationToken token)
    {
        var (entries, outcome) = await CompareAsync(operations, source, destination, listSame: false, token, match);
        Check(outcome is TreeComparisonStep.Compared, "The comparison did not complete.");
        return [.. entries.Select(static entry => entry.Path).Order(StringComparer.Ordinal)];
    }

    private static void WriteBoth(string source, string destination, string name, byte[] sourceBytes, byte[] destinationBytes,
        DateTime modified)
    {
        Write(new(source), name, sourceBytes, modified);
        Write(new(destination), name, destinationBytes, modified);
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
            Write(to, "time.txt", [1], Time.AddSeconds(2));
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
        string source, string destination, bool listSame, CancellationToken token, FileMatch match = default)
    {
        List<TreeEntry> entries = [];
        TreeComparisonStep? outcome = null;
        await foreach (var step in operations.CompareTreesAsync(source, destination, listSame, match, token))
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
