using System.Runtime.Versioning;
using Syno.Files;

/// <summary>What a Copy keeps of a folder, and how it handles a file that another program holds, on real temporary
/// folders.</summary>
[SupportedOSPlatform("windows")]
internal static class CopiedFolderChecks
{
    private const int SharingViolation = unchecked((int)0x80070020);
    private const FileAttributes Kept = FileAttributes.ReadOnly | FileAttributes.Hidden | FileAttributes.System;
    private static readonly DateTime TreeDate = new(2019, 3, 4, 5, 6, 7, DateTimeKind.Utc);
    private static readonly DateTime SubfolderDate = new(2020, 4, 5, 6, 7, 8, DateTimeKind.Utc);

    internal static async Task RunAsync()
    {
        var root = Directory.CreateTempSubdirectory("pSyCo-CopiedFolders-");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try
        {
            await CheckFolderAsync(root.CreateSubdirectory("folder").FullName, deadline.Token);
            await CheckHeldFileAsync(root.CreateSubdirectory("held").FullName, deadline.Token);
        }
        finally
        {
            // Windows does not delete a read-only folder.
            foreach (var folder in root.EnumerateDirectories("*", new EnumerationOptions
            {
                RecurseSubdirectories = true,
                AttributesToSkip = 0
            }))
                folder.Attributes = FileAttributes.Directory;
            root.Delete(recursive: true);
        }
        Console.WriteLine("PASS: a copied folder keeps its attributes and date, an existing folder keeps its own, and a file held " +
            "for a moment is copied after the others.");
    }

    private static async Task CheckFolderAsync(string root, CancellationToken token)
    {
        var (from, to) = CreateTree(root);
        var tree = new DirectoryInfo(Path.Join(from, "tree"));
        tree.Attributes |= Kept;
        tree.LastWriteTimeUtc = TreeDate;

        var report = await CopyAsync(from, to, token);
        var copy = new DirectoryInfo(Path.Join(to, "tree"));
        Check(report is { Stopped: false, Counts.Completed: 4 } && (copy.Attributes & Kept) == Kept &&
              copy.LastWriteTimeUtc == TreeDate &&
              new DirectoryInfo(Path.Join(copy.FullName, "sub")).LastWriteTimeUtc == SubfolderDate,
            "A copied folder lost its attributes or its date.");

        var existing = Directory.CreateDirectory(Path.Join(root, "existing")).FullName;
        var merged = Directory.CreateDirectory(Path.Join(existing, "tree"));
        await CopyAsync(from, existing, token);
        merged.Refresh();
        Check((merged.Attributes & Kept) == 0 && merged.LastWriteTimeUtc != TreeDate,
            "A Copy into an existing folder changed that folder's own attributes or date.");
    }

    private static async Task CheckHeldFileAsync(string root, CancellationToken token)
    {
        var (from, to) = CreateTree(root);
        var held = Path.Join(from, "tree", "a.txt");
        var holder = new FileStream(held, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        try
        {
            // The other file's copy releases the held one, as a scanner does while the Copy goes on.
            FileCopy.ChunkFinished = name =>
            {
                if (name == "last.bin")
                    holder.Dispose();
                return 0;
            };
            var report = await CopyAsync(from, to, token);
            Check(report is { Stopped: false, Counts.Completed: 4, Details: [TransferItem.Folder { Completed: true }] } &&
                  File.ReadAllText(Path.Join(to, "tree", "a.txt")) == "held" &&
                  Directory.GetLastWriteTimeUtc(Path.Join(to, "tree")) == TreeDate,
                "A file that was held for a moment was not copied, or its late copy changed the folder's date.");
        }
        finally
        {
            FileCopy.ChunkFinished = null;
            holder.Dispose();
        }

        var again = Directory.CreateDirectory(Path.Join(root, "again")).FullName;
        using (new FileStream(held, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var report = await CopyAsync(from, again, token);
            Check(report is { Stopped: false, Counts.Completed: 2 } &&
                  report.Details.Count(static item => item is
                      TransferItem.Edit { Outcome: EntryEditOutcome.CopyFailed { HResult: SharingViolation } }) == 1 &&
                  report.Details.Any(static item => item is TransferItem.Folder { Completed: false }) &&
                  File.Exists(Path.Join(again, "tree", "sub", "last.bin")) && !File.Exists(Path.Join(again, "tree", "a.txt")),
                "A file that stays held was not reported once, or it kept another file from being copied.");
        }
    }

    private static (string From, string To) CreateTree(string root)
    {
        var from = Directory.CreateDirectory(Path.Join(root, "from")).FullName;
        var subfolder = Directory.CreateDirectory(Path.Join(from, "tree", "sub"));
        File.WriteAllText(Path.Join(from, "tree", "a.txt"), "held");
        File.WriteAllBytes(Path.Join(subfolder.FullName, "last.bin"), [1, 2, 3]);
        subfolder.LastWriteTimeUtc = SubfolderDate;
        Directory.SetLastWriteTimeUtc(Path.Join(from, "tree"), TreeDate);
        return (from, Directory.CreateDirectory(Path.Join(root, "to")).FullName);
    }

    private static Task<TransferReport> CopyAsync(string from, string to, CancellationToken token) => new FileOperations()
        .StartCopy(new TransferSelection(from, to, [new FolderEntry("tree", FileAttributes.Directory, null, null)],
            ExistingFiles.UpdateChanged), token).Completion.WaitAsync(token);

    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
