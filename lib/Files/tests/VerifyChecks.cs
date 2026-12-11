using System.Runtime.Versioning;
using Syno.Files;

/// <summary>Copy and Move that read each copy back and compare it with the source, on real temporary folders.</summary>
[SupportedOSPlatform("windows")]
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
        }
        finally
        {
            root.Delete(recursive: true);
        }
        Console.WriteLine("PASS: Verify reads each copy back past the file cache, and reports and keeps a copy that differs.");
    }

    private static FolderEntry Entry(string name) => new(name, FileAttributes.Normal, null, null);

    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
