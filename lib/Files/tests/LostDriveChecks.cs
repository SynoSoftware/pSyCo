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
        try
        {
            await CheckGoesOnAsync(root.CreateSubdirectory("back").FullName, deadline.Token);
            await CheckStopAsync(root.CreateSubdirectory("stop").FullName, deadline.Token);
            await CheckBrokenFileAsync(root.CreateSubdirectory("file").FullName, deadline.Token);
        }
        finally
        {
            FileCopy.ChunkFinished = null;
            TransferReach.IsReached = null;
            root.Delete(recursive: true);
        }
        Console.WriteLine("PASS: a Copy waits for a drive that went away and then finishes, Stop ends the wait, and one file that " +
            "cannot be written on a drive that is there still fails.");
    }

    private static async Task CheckGoesOnAsync(string root, CancellationToken token)
    {
        var (from, to, names, operations) = await PrepareAsync(root, token);
        var isThere = true;
        var written = 0;
        FileCopy.ChunkFinished = _ =>
        {
            if (Interlocked.Increment(ref written) == FileCount / 2)
                Volatile.Write(ref isThere, false);
            return Volatile.Read(ref isThere) ? 0 : NotReady;
        };
        TransferReach.IsReached = _ => Volatile.Read(ref isThere);
        var run = operations.StartCopy(Select(from, to, names), token);
        string? missing = null;
        while (run.ReadProgress() is { Ended: false } progress)
        {
            if (progress.Progress.Unreachable is { } name)
            {
                missing = name;
                Volatile.Write(ref isThere, true);
            }
            await run.WaitForProgressAsync(progress, token);
        }
        var report = await run.Completion;
        Check(report is { Stopped: false, RecoveryId: null, Counts: var counts } && !report.Details.Any(static item => item.HasFailed) &&
              counts.Completed + counts.AlreadyCurrent == FileCount && Directory.GetFiles(to).Length == FileCount,
            $"A Copy did not finish after its drive came back: {report}.");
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

    private static TransferSelection Select(string from, string to, string[] names) => new(from, to,
        [.. names.Select(static name => new FolderEntry(name, FileAttributes.Normal, 3, null))], ExistingFiles.UpdateChanged);

    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
