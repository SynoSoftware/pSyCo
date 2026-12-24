using Syno.Files;

/// <summary>Copy and Move that read each copy back and compare it with the source, on real temporary folders.</summary>
internal static class VerifyChecks
{
    internal static async Task RunAsync()
    {
        var root = Directory.CreateTempSubdirectory("pSyCo-Verify-");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        try
        {
            var from = root.CreateSubdirectory("from").FullName;
            var large = new byte[(3 << 20) + 123];
            Random.Shared.NextBytes(large);
            File.WriteAllBytes(Path.Join(from, "large.bin"), large);
            File.WriteAllBytes(Path.Join(from, "changed.bin"), [1, 2, 3, 4, 5]);
            File.WriteAllBytes(Path.Join(from, "empty.bin"), []);
            FolderEntry[] entries = [Entry("large.bin"), Entry("changed.bin"), Entry("empty.bin")];

            // The read-back handle bypasses the file cache exactly when Windows refuses a read that is not sector-aligned.
            using (var folder = ((EntryOpen.Opened)EntryHandle.OpenParent(from)).Entry)
            using (var unbuffered = ((EntryOpen.Opened)folder.OpenChild("large.bin", EntryAccess.ReadData | EntryAccess.Synchronize,
                new(Unbuffered: true))).Entry)
            {
                var refused = false;
                try
                {
                    unbuffered.ReadAt(new byte[10], 1);
                }
                catch (Exception error) when (error is IOException or ArgumentException)
                {
                    refused = true;
                }
                Check(refused, "The read-back handle read through the file cache.");
            }

            var good = root.CreateSubdirectory("good").FullName;
            var copy = new FileOperations().StartCopy(new TransferSelection(from, good, [.. entries], ExistingFiles.Ask)
            {
                Verify = true
            }, deadline.Token);
            var report = await copy.Completion.WaitAsync(deadline.Token);
            var progress = copy.ReadProgress().Progress;
            Check(report is { Stopped: false, Counts.Completed: 3 } &&
                  report.Details.All(static item => item is TransferItem.Edit { Outcome: EntryEditOutcome.Applied }) &&
                  File.ReadAllBytes(Path.Join(good, "large.bin")).AsSpan().SequenceEqual(large) &&
                  progress is { Verifies: true } && progress.BytesVerified == progress.BytesSettled && progress.BytesSettled != 0,
                "A verified Copy of good files reported a problem, or its read-back did not reach the copied amount.");

            // The hook changes one copy after it is written and before it is read back, as a failing disk would.
            FileTransfer.ReadBackStarting = path =>
            {
                if (Path.GetFileName(path) != "changed.bin")
                    return;
                using var written = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
                written.WriteByte(9);
                written.Flush(flushToDisk: true);
            };
            try
            {
                var bad = root.CreateSubdirectory("bad").FullName;
                var failed = await new FileOperations().StartCopy(new TransferSelection(from, bad, [.. entries], ExistingFiles.Ask)
                {
                    Verify = true
                }, deadline.Token).Completion.WaitAsync(deadline.Token);
                Check(failed is { Stopped: false, Counts.Completed: 2 } &&
                      failed.Details.Single(static item => item is not TransferItem.Edit { Outcome: EntryEditOutcome.Applied })
                          is TransferItem.Edit { Outcome: EntryEditOutcome.CopyDiffers differs } &&
                      differs.Path == Path.Join(bad, "changed.bin") && File.ReadAllBytes(differs.Path) is [9, 2, 3, 4, 5],
                    "A Copy whose copy changed before the read-back did not report it, or removed the copy.");
            }
            finally
            {
                FileTransfer.ReadBackStarting = null;
            }
            await CheckResumedAsync(root.CreateSubdirectory("resumed").FullName, deadline.Token);
            foreach (var policy in new[] { ExistingFiles.Ask, ExistingFiles.UpdateChanged, ExistingFiles.UpdateNewer, ExistingFiles.Skip,
                         ExistingFiles.KeepBoth })
                await CheckRetryAsync(from, root.CreateSubdirectory("retry-" + policy).FullName, policy, deadline.Token);
        }
        finally
        {
            root.Delete(recursive: true);
        }
        Console.WriteLine("PASS: Verify reads each copy back past the file cache, also a file that Continue resumes, " +
            "reports and keeps a copy that differs, and replaces that copy on Retry.");
    }

    /// <summary>The copy that differs has the size and the date of its source, as after a disk fault, so only the first run
    /// knows that it is bad.</summary>
    private static async Task CheckRetryAsync(string from, string to, ExistingFiles policy, CancellationToken token)
    {
        const string name = "changed.bin";
        var source = Path.Join(from, name);
        var output = Path.Join(to, name);
        var operations = new FileOperations();
        TransferRun copy;
        FileTransfer.ReadBackStarting = path =>
        {
            using (var written = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete))
                written.WriteByte(9);
            File.SetLastWriteTimeUtc(path, File.GetLastWriteTimeUtc(source));
        };
        try
        {
            copy = operations.StartCopy(new TransferSelection(from, to, [Entry(name)], policy) { Verify = true }, token);
            await copy.Completion.WaitAsync(token);
        }
        finally
        {
            FileTransfer.ReadBackStarting = null;
        }
        Check(copy.ReadProgress().Progress.Failures is [{ CanRetry: true }] && File.ReadAllBytes(output)[0] == 9,
            "A Copy did not offer Retry for a copy that differs.");

        var report = await operations.Retry(copy, [copy.ReadProgress().Progress.Failures[0].Item], token).Completion.WaitAsync(token);
        Check(report is { Counts.Completed: 1, CanRetireRecovery: true } && Directory.GetFiles(to) is [var only] && only == output &&
              File.ReadAllBytes(output).AsSpan().SequenceEqual(File.ReadAllBytes(source)),
            $"Retry counted a copy that differs as done, or left it beside a new one ({policy}).");
    }

    /// <summary>Continue resumes a cut-off copy of a verified Copy, and the hook changes its tail before the read-back.</summary>
    private static async Task CheckResumedAsync(string root, CancellationToken token)
    {
        const int block = 128 * 1024;
        const string name = "resumed.bin";
        var source = Directory.CreateDirectory(Path.Join(root, "source")).FullName;
        var destination = Directory.CreateDirectory(Path.Join(root, "destination")).FullName;
        var storage = Directory.CreateDirectory(Path.Join(root, "recovery")).FullName;
        var bytes = new byte[3 * block + 5];
        bytes.AsSpan().Fill(17);
        File.WriteAllBytes(Path.Join(source, name), bytes);
        var output = Path.Join(destination, name);
        File.WriteAllBytes(output, bytes.AsSpan(0, block));

        var recovery = new OperationRecovery(storage);
        var scope = new TransferScope(OperationId.Create(), FileOperationKind.Copy,
            new TransferSource.Selection(source, [Entry(name)]) { Verify = true }, destination);
        using (var from = ((EntryOpen.Opened)EntryHandle.OpenParent(source)).Entry)
        using (var to = ((EntryOpen.Opened)EntryHandle.OpenParent(destination)).Entry)
        {
            var sourceError = from.ReadIdentity(out var sourceId);
            var destinationError = to.ReadIdentity(out var destinationId);
            Check(sourceError == 0 && destinationError == 0, "Could not identify the fixture folders.");
            var volume = OperationVolume.Read(from) ?? throw new InvalidOperationException("Unknown test volume.");
            using var record = recovery.Prepare(scope, [new(new(source, sourceId), volume.Id, [Entry(name)])],
                new(destination, destinationId), volume.Id, ExistingFiles.Ask, token);
            var input = ReadIdentity(from, name);
            Check(record.BeforeChange(token, new OperationRecovery.Capture(0, input)) is null &&
                  record.SaveFragment(new(sourceId, name, input), new(destinationId, name, ReadIdentity(to, name))) is null,
                "Could not save the interrupted verified Copy.");
        }

        var operations = (await FileOperations.OpenAsync(storage, cancellationToken: token)).Operations;
        var saved = (await operations.ReadInterruptedOperationsAsync(token)).Operations.Single();
        FileTransfer.ReadBackStarting = path =>
        {
            using var written = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
            written.Position = written.Length - 1;
            written.WriteByte(9);
            written.Flush(flushToDisk: true);
        };
        try
        {
            var report = await operations.ContinueTransfer(saved, token).Completion.WaitAsync(token);
            Check(report.Details is [TransferItem.Edit { Outcome: EntryEditOutcome.CopyDiffers differs }] && differs.Path == output &&
                  File.ReadAllBytes(output)[^1] == 9,
                "Verify did not read back a file that Continue resumed, or did not report its changed tail.");
        }
        finally
        {
            FileTransfer.ReadBackStarting = null;
            await operations.ShutdownAsync();
        }

        static EntryIdentity ReadIdentity(EntryHandle parent, string child)
        {
            using var entry = ((EntryOpen.Opened)parent.OpenChild(child, EntryAccess.Inspect)).Entry;
            return entry.ReadIdentity(out var identity) == 0 ? identity : throw new InvalidOperationException("Could not identify " + child);
        }
    }

    private static FolderEntry Entry(string name) => new(name, FileAttributes.Normal, null, null);

    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
