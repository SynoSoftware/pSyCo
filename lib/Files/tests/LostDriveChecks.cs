using Syno.Files;

/// <summary>A transfer whose drive or share goes away waits for it and then does the rest, without a failed file.</summary>
internal static class LostDriveChecks
{
    private const int NotReady = unchecked((int)0x80070015);
    private const int FileCount = 40;

    internal static async Task RunAsync()
    {
        var root = Directory.CreateTempSubdirectory("pSyCo-Lost-");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        TransferReach.WaitScale = 0.1;
        try
        {
            foreach (var policy in new[] { ExistingFiles.UpdateNewer, ExistingFiles.Ask, ExistingFiles.Skip, ExistingFiles.KeepBoth })
            {
                // The files of the first run count as written once, and once as possibly cut.
                TransferReach.UnwrittenFor = TimeSpan.FromMinutes(-1);
                await CheckGoesOnAsync(root.CreateSubdirectory("written-" + policy).FullName, policy, isWritten: true, deadline.Token);
                TransferReach.UnwrittenFor = null;
                await CheckGoesOnAsync(root.CreateSubdirectory("back-" + policy).FullName, policy, isWritten: false, deadline.Token);
            }
            await CheckStopAsync(root.CreateSubdirectory("stop").FullName, deadline.Token);
            await CheckBrokenFileAsync(root.CreateSubdirectory("file").FullName, deadline.Token);
            await CheckResetsAsync(root.CreateSubdirectory("reset").FullName, deadline.Token);
        }
        finally
        {
            FileCopy.ChunkFinished = null;
            TransferReach.IsReached = null;
            TransferReach.KeepsFolders = null;
            TransferReach.UnwrittenFor = null;
            TransferReach.WaitScale = 1;
            root.Delete(recursive: true);
        }
        Console.WriteLine("PASS: a Copy waits for a drive that went away and then finishes, and copies again what the drive can have lost. " +
            "Stop ends the wait, and one file that cannot be written or that resets the drive does not hold the others.");
    }

    private static async Task CheckGoesOnAsync(string root, ExistingFiles policy, bool isWritten, CancellationToken token)
    {
        var (from, to, names, operations) = await PrepareAsync(root, token);
        // The person's own copy of the last file, which the first run does not reach. Ask would ask about it.
        var hasOwn = policy != ExistingFiles.Ask;
        if (hasOwn)
        {
            File.Copy(Path.Join(from, names[^1]), Path.Join(to, names[^1]));
            await Task.Delay(300, token);
        }
        // A download has a second stream, so its copy cannot be compared by its data alone.
        File.WriteAllText(Path.Join(from, names[0]) + ":Zone.Identifier", "[ZoneTransfer]");
        var isThere = true;
        var written = 0;
        FileCopy.ChunkFinished = _ =>
        {
            if (Interlocked.Increment(ref written) == FileCount / 2)
                Volatile.Write(ref isThere, false);
            return Volatile.Read(ref isThere) ? 0 : NotReady;
        };
        TransferReach.IsReached = _ => Volatile.Read(ref isThere);
        var run = operations.StartCopy(Select(from, to, names, policy), token);
        string? missing = null;
        var transferred = 0UL;
        var neverFell = true;
        while (run.ReadProgress() is { Ended: false } progress)
        {
            neverFell &= progress.Progress.BytesTransferred >= transferred;
            transferred = progress.Progress.BytesTransferred;
            if (progress.Progress.Unreachable is { } name)
            {
                missing = name;
                // The drive lost the data of the file that was copied first.
                var first = Path.Join(to, names[0]);
                var date = File.GetLastWriteTimeUtc(first);
                using (var lost = new FileStream(first, FileMode.Open, FileAccess.Write))
                    lost.Write(new byte[3]);
                File.SetLastWriteTimeUtc(first, date);
                Volatile.Write(ref isThere, true);
            }
            await run.WaitForProgressAsync(progress, token);
        }
        var report = await run.Completion;
        var own = hasOwn ? 1 : 0;
        Check(report is { Stopped: false, RecoveryId: null } && report.Counts.Completed == FileCount - own &&
              report.Counts.AlreadyCurrent + report.Counts.Skipped == own && !report.Details.Any(static item => item.HasFailed) && Directory.GetFiles(to).Length == FileCount && neverFell,
            $"A Copy under {policy} did not finish after its drive came back: {report}.");
        Check(File.ReadAllBytes(Path.Join(to, names[0])) is [0, 0, 0] == isWritten &&
              names.Skip(1).All(name => File.ReadAllBytes(Path.Join(to, name)) is [1, 2, 3]),
            $"A Copy under {policy} did not copy again what the drive can have lost, or read what it had written.");
        Check(missing == Path.TrimEndingDirectorySeparator(Path.GetPathRoot(to)!) && run.ReadProgress().Progress.Unreachable is null,
            $"The Copy did not say which drive it waits for ({missing}).");
        Check((await operations.ReadInterruptedOperationsAsync(token)).Operations.Length == 0, "The finished Copy left a record to continue.");
    }

    private static async Task CheckStopAsync(string root, CancellationToken token)
    {
        var (from, to, names, operations) = await PrepareAsync(root, token);
        FileCopy.ChunkFinished = static _ => NotReady;
        TransferReach.IsReached = static _ => false;
        var run = operations.StartCopy(Select(from, to, names), token);
        while (run.ReadProgress() is { Ended: false, Progress.Unreachable: null } progress)
            await run.WaitForProgressAsync(progress, token);
        await run.StopAsync();
        var report = await run.Completion.WaitAsync(token);
        Check(report.Stopped && !report.Details.Any(static item => item.HasFailed), "Stop did not end a Copy that waited for its drive.");
    }

    private static async Task CheckBrokenFileAsync(string root, CancellationToken token)
    {
        var (from, to, names, operations) = await PrepareAsync(root, token);
        FileCopy.ChunkFinished = name => name == names[3] ? NotReady : 0;
        TransferReach.IsReached = static _ => true;
        var report = await operations.StartCopy(Select(from, to, names), token).Completion.WaitAsync(token);
        Check(report is { Stopped: false, Counts.Completed: FileCount - 1 } &&
              report.Details.Where(static item => item.HasFailed).ToArray() is [TransferItem.Edit { Outcome: EntryEditOutcome.CopyFailed }],
            "A file that failed on a drive that is there was not reported, or held the others.");
    }

    private static async Task CheckResetsAsync(string root, CancellationToken token)
    {
        var (from, to, names, operations) = await PrepareAsync(root, token);
        FileCopy.ChunkFinished = name => name == names[3] ? NotReady : 0;
        TransferReach.IsReached = static _ => true;
        TransferReach.KeepsFolders = static () => false;
        var report = await operations.StartCopy(Select(from, to, names), token).Completion.WaitAsync(token);
        TransferReach.KeepsFolders = null;
        Check(report is { Stopped: false, Counts.Completed: FileCount - 1 } &&
              report.Details.Where(static item => item.HasFailed).ToArray() is [TransferItem.Edit { Outcome: EntryEditOutcome.CopyFailed } broken] &&
              Path.GetFileName(broken.Source) == names[3],
            "A file that resets its drive each time was not reported, or held the others.");
    }

    private static async Task<(string From, string To, string[] Names, FileOperations Operations)> PrepareAsync(string root,
        CancellationToken token)
    {
        var from = Directory.CreateDirectory(Path.Join(root, "from")).FullName;
        var to = Directory.CreateDirectory(Path.Join(root, "to")).FullName;
        var names = Enumerable.Range(0, FileCount).Select(static index => $"{index:D3}.bin").ToArray();
        foreach (var name in names)
            File.WriteAllBytes(Path.Join(from, name), [1, 2, 3]);
        var records = Directory.CreateDirectory(Path.Join(root, "records")).FullName;
        return (from, to, names, (await FileOperations.OpenAsync(records, cancellationToken: token)).Operations);
    }

    private static TransferSelection Select(string from, string to, string[] names, ExistingFiles policy = ExistingFiles.UpdateChanged) =>
        new(from, to, [.. names.Select(static name => new FolderEntry(name, FileAttributes.Normal, 3, null))], policy);

    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
