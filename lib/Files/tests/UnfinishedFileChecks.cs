using Syno.Files;

/// <summary>A copy that ends early never costs the person the old file, and what it leaves is known as unfinished.</summary>
internal static class UnfinishedFileChecks
{
    private const int DeviceFailure = unchecked((int)0x8007001F);
    private static readonly DateTime Mark = UnfinishedFile.Mark.UtcDateTime;

    internal static async Task RunAsync()
    {
        var root = Directory.CreateTempSubdirectory("pSyCo-Unfinished-");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        try
        {
            await CheckMarkAsync(root.CreateSubdirectory("mark").FullName, deadline.Token);
            foreach (var policy in Enum.GetValues<ExistingFiles>())
                await CheckMarkedFileIsReplacedAsync(root.CreateSubdirectory("policy-" + policy).FullName, policy, deadline.Token);
            foreach (var policy in Enum.GetValues<ExistingFiles>())
                await CheckMarkedInListedFolderAsync(root.CreateSubdirectory("listed-" + policy).FullName, policy, deadline.Token);
            await CheckLargeReplaceAsync(root.CreateSubdirectory("large").FullName, deadline.Token);
        }
        finally
        {
            root.Delete(recursive: true);
        }
        Console.WriteLine("PASS: a long copy marks its output until it is whole, every rule replaces a marked file without a question, " +
            "and a large Replace that fails leaves the old file.");
    }

    private static async Task CheckMarkAsync(string root, CancellationToken token)
    {
        const string name = "long.bin";
        var (from, to) = Folders(root);
        var source = Path.Join(from, name);
        var output = Path.Join(to, name);
        File.WriteAllBytes(source, new byte[8 << 20]);
        File.SetLastWriteTimeUtc(source, new DateTime(2025, 3, 1, 12, 0, 0, DateTimeKind.Utc));
        var chunks = 0;
        var during = default(DateTime);
        FileCopy.ChunkFinished = _ =>
        {
            // The first chunk takes longer than a copy may run without the mark; the next one sees it.
            if (++chunks == 1)
                Thread.Sleep(UnfinishedFile.MarkAfter);
            else if (chunks == 2)
                during = File.GetLastWriteTimeUtc(output);
            return 0;
        };
        try
        {
            var report = await CopyAsync(from, to, name, ExistingFiles.Ask, token);
            Check(chunks > 1 && during == Mark, $"A copy that took more than a second did not mark its output ({chunks} chunks, {during:O}).");
            Check(report.Counts.Completed == 1 && File.GetLastWriteTimeUtc(output) == File.GetLastWriteTimeUtc(source),
                "A whole copy kept the date of an unfinished file.");
        }
        finally
        {
            FileCopy.ChunkFinished = null;
        }
    }

    private static async Task CheckMarkedFileIsReplacedAsync(string root, ExistingFiles policy, CancellationToken token)
    {
        const string name = "cut.txt";
        var (from, to) = Folders(root);
        var output = Path.Join(to, name);
        File.WriteAllText(Path.Join(from, name), "whole");
        // The source is older than the mark, so its date alone would keep the unfinished file under "newer".
        File.SetLastWriteTimeUtc(Path.Join(from, name), new DateTime(1979, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        foreach (var date in new[] { Mark, Mark.AddHours(1), Mark.AddHours(-1) })
        {
            File.WriteAllText(output, "who\0\0");
            File.SetLastWriteTimeUtc(output, date);
            var report = await CopyAsync(from, to, name, policy, token);
            Check(report.Counts.Completed == 1 && File.ReadAllText(output) == "whole" && Directory.GetFiles(to).Length == 1,
                $"{policy} did not replace an unfinished file dated {date:O}.");
        }
    }

    // So many selected files are judged by the listing of the destination, before any file is opened.
    private static async Task CheckMarkedInListedFolderAsync(string root, ExistingFiles policy, CancellationToken token)
    {
        const int count = 20;
        var (from, to) = Folders(root);
        for (var index = 0; index < count; index++)
        {
            File.WriteAllText(Path.Join(from, $"{index}.txt"), "whole");
            File.WriteAllText(Path.Join(to, $"{index}.txt"), "who\0\0");
            File.SetLastWriteTimeUtc(Path.Join(to, $"{index}.txt"), Mark);
        }
        var report = await new FileOperations().StartCopy(new(from, to, [.. new DirectoryInfo(from).GetFiles()
            .Select(static file => new FolderEntry(file.Name, file.Attributes, file.Length, file.LastWriteTimeUtc))], policy), token)
            .Completion.WaitAsync(token);
        Check(report.Counts.Completed == count && Directory.GetFiles(to).Length == count &&
              Directory.GetFiles(to).All(static path => File.ReadAllText(path) == "whole"),
            $"{policy} left unfinished files that the listing of the destination showed.");
    }

    private static async Task CheckLargeReplaceAsync(string root, CancellationToken token)
    {
        const string name = "large.bin";
        var (from, to) = Folders(root);
        var output = Path.Join(to, name);
        var part = Path.Join(to, UnfinishedFile.PartName(name));
        using (var source = File.Create(Path.Join(from, name)))
        {
            source.SetLength(UnfinishedFile.BesideFrom);
            source.WriteByte(7);
        }
        File.WriteAllText(output, "old");

        var written = "";
        FileCopy.ChunkFinished = copied =>
        {
            written = copied;
            return DeviceFailure;
        };
        try
        {
            var failed = await CopyAsync(from, to, name, ExistingFiles.UpdateChanged, token);
            Check(failed.Details is [TransferItem.Edit { Outcome: EntryEditOutcome.CopyFailed { HResult: DeviceFailure } }] &&
                  written == Path.GetFileName(part) && File.ReadAllText(output) == "old" && !File.Exists(part),
                "A large Replace that failed changed the old file, or left its own.");
        }
        finally
        {
            FileCopy.ChunkFinished = null;
        }

        // What an earlier run left at the name of the part gives way.
        File.WriteAllText(part, "left");
        File.SetAttributes(part, FileAttributes.ReadOnly | FileAttributes.Hidden);
        var report = await CopyAsync(from, to, name, ExistingFiles.UpdateChanged, token);
        using var replaced = File.OpenRead(output);
        Check(report.Counts.Completed == 1 && replaced.Length == UnfinishedFile.BesideFrom && replaced.ReadByte() == 7 &&
              Directory.GetFiles(to) is [var only] && only == output && File.GetLastWriteTimeUtc(output) ==
              File.GetLastWriteTimeUtc(Path.Join(from, name)),
            "A large Replace did not put the whole copy in the place of the old file.");
    }

    private static (string From, string To) Folders(string root) => (Directory.CreateDirectory(Path.Join(root, "from")).FullName,
        Directory.CreateDirectory(Path.Join(root, "to")).FullName);

    private static Task<TransferReport> CopyAsync(string from, string to, string name, ExistingFiles policy, CancellationToken token) =>
        new FileOperations().StartCopy(new(from, to, [new FolderEntry(name, FileAttributes.Normal, null, null)], policy), token)
            .Completion.WaitAsync(token);

    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
