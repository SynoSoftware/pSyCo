using Syno.Files;

/// <summary>A transfer ends when its destination has no room, instead of trying every file that is left.</summary>
internal static class FullDestinationChecks
{
    private const int DiskFull = unchecked((int)0x80070070);
    // More than the copies that can wait for their results at once, so some files are not placed yet when the total arrives.
    private const int FileCount = 300;

    internal static async Task RunAsync()
    {
        var root = Directory.CreateTempSubdirectory("pSyCo-Full-");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        try
        {
            var from = root.CreateSubdirectory("from").FullName;
            var names = Enumerable.Range(0, FileCount).Select(static index => $"{index:D3}.bin").ToArray();
            foreach (var name in names)
                File.WriteAllBytes(Path.Join(from, name), [1, 2, 3]);
            await CheckFullAsync(from, names, root.CreateSubdirectory("full").FullName, deadline.Token);
            await CheckFullFolderAsync(from, root.CreateSubdirectory("folder").FullName, deadline.Token);
            await CheckTooLargeAsync(from, names, root.CreateSubdirectory("large").FullName, deadline.Token);
        }
        finally
        {
            root.Delete(recursive: true);
        }
        Console.WriteLine("PASS: a full destination ends a Copy with one reason, and a total that cannot fit ends it early only " +
            "when nothing is replaced.");
    }

    private static async Task CheckFullAsync(string from, string[] names, string to, CancellationToken token)
    {
        FileCopy.ChunkFinished = static _ => DiskFull;
        try
        {
            var run = new FileOperations().StartCopy(Select(from, to, names, size: 3), token);
            var report = await run.Completion.WaitAsync(token);
            Check(run.ReadProgress().Progress.Failures.Select(static failure => Path.GetFileName(failure.Item.Source)).Order().SequenceEqual(names),
                "A Copy that ended on a full disk did not list every file that it left.");
            Check(report is { Stopped: false, Counts.Completed: 0, CanRetireRecovery: false,
                      DestinationFailure: { Needed: null, Free: null } failure } && failure.Path == to &&
                  report.Details.Length is > 0 and < FileCount && Directory.GetFiles(to).Length == 0,
                "A Copy tried every file on a full disk, or did not say why it ended.");
            var tried = report.Details.Select(static item => item.Source).ToArray();
            Check(!report.IsCoveredBy(new EntryPaths(tried)) && report.IsCoveredBy(new EntryPaths(names.Select(name => Path.Join(from, name)).ToArray())),
                "A retry of the files that a full disk refused ends the record of the files that got no turn.");
        }
        finally
        {
            FileCopy.ChunkFinished = null;
        }
    }

    // Most files of the folder were never tried, so only the folder itself can name them all.
    private static async Task CheckFullFolderAsync(string from, string to, CancellationToken token)
    {
        FileCopy.ChunkFinished = static _ => DiskFull;
        try
        {
            var run = new FileOperations().StartCopy(new(Path.GetDirectoryName(from)!, to,
                [new FolderEntry(Path.GetFileName(from), FileAttributes.Directory, null, null)], ExistingFiles.UpdateNewer), token);
            var report = await run.Completion.WaitAsync(token);
            Check(report.DestinationFailure is not null &&
                  run.ReadProgress().Progress.Failures.Any(failure => failure.Item.Source == from && failure.CanRetry) &&
                  report.IsCoveredBy(new EntryPaths((string[])[from])) && !report.IsCoveredBy(new EntryPaths((string[])[Path.Join(from, "000.bin")])),
                "A Copy that ended on a full disk did not list the folder that it was copying, or a retry of the folder does not end its record.");
        }
        finally
        {
            FileCopy.ChunkFinished = null;
        }
    }

    // The listing claims sizes that no disk has room for. The first copies wait until the operation has the total.
    private static async Task CheckTooLargeAsync(string from, string[] names, string to, CancellationToken token)
    {
        var fresh = Directory.CreateDirectory(Path.Join(to, "fresh")).FullName;
        var report = await CopyAsync(fresh);
        Check(report is { Stopped: false, DestinationFailure: { Needed: { } needed, Free: { } free } } && needed > free &&
              !File.Exists(Path.Join(fresh, names[^1])),
            "A Copy whose total is larger than the free space went on.");

        var existing = Directory.CreateDirectory(Path.Join(to, "existing")).FullName;
        File.WriteAllBytes(Path.Join(existing, names[^1]), [9]);
        report = await CopyAsync(existing);
        Check(report is { Stopped: false, DestinationFailure: null, Counts.Completed: FileCount },
            "A Copy that replaces a file was refused for its total, although replacing can need no more space.");

        async Task<TransferReport> CopyAsync(string destination)
        {
            TransferRun? run = null;
            FileTransfer.ReadBackStarting = _ => SpinWait.SpinUntil(() => token.IsCancellationRequested ||
                Volatile.Read(ref run)?.ReadProgress().Progress.Estimate is not null);
            try
            {
                Volatile.Write(ref run, new FileOperations().StartCopy(Select(from, destination, names, size: 1L << 50) with
                {
                    Verify = true
                }, token));
                return await run!.Completion.WaitAsync(token);
            }
            finally
            {
                FileTransfer.ReadBackStarting = null;
            }
        }
    }

    private static TransferSelection Select(string from, string to, string[] names, long size) => new(from, to,
        [.. names.Select(name => new FolderEntry(name, FileAttributes.Normal, size, null))], ExistingFiles.UpdateChanged);

    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
