using System.Collections.Immutable;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using Syno.Files;

[SupportedOSPlatform("windows")]
internal static class AttributeChecks
{
    private const FileAttributes Four = AttributeChange.Changeable;

    internal static async Task RunAsync()
    {
        var root = Directory.CreateTempSubdirectory("pSyCo-Attributes-");
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await CheckSetAndClearAsync(root.FullName, deadline.Token);
            await CheckReadOnlyDateAsync(root.FullName, deadline.Token);
            await CheckFolderContentsAsync(root.FullName, deadline.Token);
            await CheckStopAsync(root.FullName, deadline.Token);
            await CheckRefusalAsync(root.FullName, deadline.Token);
            await CheckSeveralFoldersAsync(root.FullName, deadline.Token);
        }
        finally
        {
            foreach (var path in Directory.EnumerateFileSystemEntries(root.FullName, "*",
                new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0 }))
                File.SetAttributes(path, File.GetAttributes(path) & ~(FileAttributes.ReadOnly | FileAttributes.System));
            root.Delete(recursive: true);
        }
        Console.WriteLine("PASS: Attributes sets and clears each attribute, dates a read-only file, walks folder contents " +
            "without entering links, stops while queued, reports an entry that refuses, and changes the entries of several " +
            "folders in one operation.");
    }

    /// <summary>Attributes of search results change each file in its own folder, never the file of the same name in
    /// another folder, and a folder that is gone does not stop the others.</summary>
    private static async Task CheckSeveralFoldersAsync(string root, CancellationToken token)
    {
        var first = Directory.CreateDirectory(Path.Join(root, "several", "first")).FullName;
        var second = Directory.CreateDirectory(Path.Join(root, "several", "second")).FullName;
        var untouched = Directory.CreateDirectory(Path.Join(root, "several", "untouched")).FullName;
        var gone = Path.Join(root, "several", "gone");
        var paths = new[] { Path.Join(first, "same.txt"), Path.Join(second, "same.txt"), Path.Join(untouched, "same.txt") };
        foreach (var path in paths)
        {
            File.WriteAllText(path, "same");
            File.SetAttributes(path, FileAttributes.Normal);
        }
        var operations = new FileOperations();
        try
        {
            var report = await operations.StartChangeAttributes(
                [new(new(first), [Row(paths[0])]), new(new(gone), [new("lost.txt", FileAttributes.Normal, null, null)]),
                    new(new(second), [Row(paths[1])])],
                new(FileAttributes.Hidden, 0, null, false), token).Completion.WaitAsync(token);
            Require(report is { Items: 2, Stopped: false, Issues: [{ Path: var refused, Failure: AttributeFailure.Failed }] } &&
                refused == gone && (File.GetAttributes(paths[0]) & FileAttributes.Hidden) != 0 &&
                (File.GetAttributes(paths[1]) & FileAttributes.Hidden) != 0 && (File.GetAttributes(paths[2]) & FileAttributes.Hidden) == 0,
                "Attributes of entries in several folders missed a folder, changed another folder's entry, or stopped at a folder that is gone.");
        }
        finally
        {
            await operations.ShutdownAsync();
        }
    }

    /// <summary>A wrong bit leaves a file hidden, writable or unarchived against the person's choice.</summary>
    private static async Task CheckSetAndClearAsync(string root, CancellationToken token)
    {
        var folder = Directory.CreateDirectory(Path.Join(root, "each")).FullName;
        var path = Path.Join(folder, "a.txt");
        File.WriteAllText(path, "a");
        File.SetAttributes(path, FileAttributes.Normal);
        var operations = new FileOperations();
        try
        {
            foreach (var attribute in new[] { FileAttributes.ReadOnly, FileAttributes.Hidden, FileAttributes.System, FileAttributes.Archive })
            {
                var before = File.GetAttributes(path);
                var set = await Run(operations, folder, [Row(path)], new(attribute, 0, null, false), token);
                Require(set is { Items: 1, Issues.IsEmpty: true, Stopped: false } &&
                    (File.GetAttributes(path) & Four) == ((before | attribute) & Four), $"Attributes did not set {attribute} alone.");
                var cleared = await Run(operations, folder, [Row(path)], new(0, attribute, null, false), token);
                Require(cleared is { Items: 1, Issues.IsEmpty: true } && (File.GetAttributes(path) & attribute) == 0 &&
                    (File.GetAttributes(path) & Four & ~attribute) == (before & Four & ~attribute),
                    $"Attributes did not clear {attribute} alone.");
            }
            await Run(operations, folder, [Row(path)], new(Four, 0, null, false), token);
            Require((File.GetAttributes(path) & Four) == Four, "Attributes did not set all four at once.");
            await Run(operations, folder, [Row(path)], new(0, Four, null, false), token);
            Require((File.GetAttributes(path) & Four) == 0, "Attributes did not clear all four at once.");
        }
        finally
        {
            await operations.ShutdownAsync();
        }
    }

    /// <summary>Read-only protects a file's data, not its dates, so the date must change and the file stay read-only.</summary>
    private static async Task CheckReadOnlyDateAsync(string root, CancellationToken token)
    {
        var folder = Directory.CreateDirectory(Path.Join(root, "dated")).FullName;
        var path = Path.Join(folder, "locked.txt");
        File.WriteAllText(path, "locked");
        File.SetAttributes(path, FileAttributes.ReadOnly);
        var modified = new DateTimeOffset(2001, 2, 3, 4, 5, 0, TimeSpan.Zero);
        var operations = new FileOperations();
        try
        {
            var report = await Run(operations, folder, [Row(path)], new(0, 0, modified, false), token);
            Require(report is { Items: 1, Issues.IsEmpty: true } && File.GetLastWriteTimeUtc(path) == modified.UtcDateTime &&
                (File.GetAttributes(path) & FileAttributes.ReadOnly) != 0 && File.ReadAllText(path) == "locked",
                "Attributes did not date a read-only file or lost its read-only attribute.");
        }
        finally
        {
            await operations.ShutdownAsync();
        }
    }

    /// <summary>Contents change only when asked, and a link inside never carries the change into another tree.</summary>
    private static async Task CheckFolderContentsAsync(string root, CancellationToken token)
    {
        var folder = Directory.CreateDirectory(Path.Join(root, "tree")).FullName;
        var marked = Directory.CreateDirectory(Path.Join(folder, "marked"));
        var inner = marked.CreateSubdirectory("inner");
        var top = Path.Join(marked.FullName, "top.txt");
        var deep = Path.Join(inner.FullName, "deep.txt");
        File.WriteAllText(top, "top");
        File.WriteAllText(deep, "deep");
        var outside = Directory.CreateDirectory(Path.Join(root, "outside"));
        var kept = Path.Join(outside.FullName, "kept.txt");
        File.WriteAllText(kept, "kept");
        var linked = false;
        try
        {
            Directory.CreateSymbolicLink(Path.Join(marked.FullName, "link"), outside.FullName);
            linked = true;
        }
        catch (IOException error) when (error.HResult == unchecked((int)0x80070522))
        {
            Console.WriteLine("SKIP: Windows denied permission to create the Attributes directory link fixture.");
        }

        var operations = new FileOperations();
        try
        {
            var row = new FolderEntry(marked.Name, FileAttributes.Directory, null, null);
            var alone = await Run(operations, folder, [row], new(FileAttributes.Hidden, 0, null, false), token);
            Require(alone is { Items: 1, Issues.IsEmpty: true } && (File.GetAttributes(marked.FullName) & FileAttributes.Hidden) != 0 &&
                (File.GetAttributes(top) & FileAttributes.Hidden) == 0, "Attributes changed folder contents it was not asked to.");

            var modified = new DateTimeOffset(2010, 6, 7, 8, 9, 0, TimeSpan.Zero);
            var report = await Run(operations, folder, [row], new(FileAttributes.ReadOnly, FileAttributes.Hidden, modified, true), token);
            var changed = new[] { marked.FullName, inner.FullName, top, deep };
            Require(report is { Issues.IsEmpty: true, Stopped: false } && report.Items == changed.Length + (linked ? 1 : 0) &&
                changed.All(path => (File.GetAttributes(path) & (FileAttributes.ReadOnly | FileAttributes.Hidden)) == FileAttributes.ReadOnly &&
                    File.GetLastWriteTimeUtc(path) == modified.UtcDateTime),
                "Attributes missed an entry inside the marked folder.");
            Require((File.GetAttributes(kept) & FileAttributes.ReadOnly) == 0 && File.GetLastWriteTimeUtc(kept) != modified.UtcDateTime &&
                (File.GetAttributes(outside.FullName) & FileAttributes.ReadOnly) == 0,
                "Attributes followed a link out of the marked folder.");
        }
        finally
        {
            await operations.ShutdownAsync();
        }
    }

    /// <summary>A stopped change must not touch an entry it had not reached.</summary>
    private static async Task CheckStopAsync(string root, CancellationToken token)
    {
        var folder = Directory.CreateDirectory(Path.Join(root, "stopped")).FullName;
        var path = Path.Join(folder, "waiting.txt");
        File.WriteAllText(path, "waiting");
        File.SetAttributes(path, FileAttributes.Normal);
        using var parent = ((EntryOpen.Opened)EntryHandle.OpenParent(folder)).Entry;
        var volume = OperationVolume.Read(parent) ?? throw new InvalidOperationException("Could not identify the test volume.");
        var queue = new OperationQueue();
        var operations = new FileOperations(queue, deleteWorkers: 1);
        var occupying = queue.Enqueue(OperationLane.Transfers, volume.Devices);
        try
        {
            var waiting = operations.StartChangeAttributes(new(folder), [Row(path)], new(FileAttributes.Hidden, 0, null, false), token);
            while (true)
            {
                var snapshot = operations.ReadQueue();
                if (snapshot.Turns.Any(turn => turn.Id == waiting.Id && turn.Mode == TurnMode.Waiting))
                    break;
                await operations.WaitForQueueChangeAsync(snapshot.Sequence, token);
            }
            await waiting.StopAsync().WaitAsync(token);
            Require(await waiting.Completion.WaitAsync(token) is { Stopped: true, Items: 0 } &&
                (File.GetAttributes(path) & FileAttributes.Hidden) == 0, "A stopped Attributes changed an entry it had not reached.");
        }
        finally
        {
            queue.CompleteWork(occupying);
            await operations.ShutdownAsync();
        }
    }

    /// <summary>One entry that refuses must be reported and must not stop the others.</summary>
    private static async Task CheckRefusalAsync(string root, CancellationToken token)
    {
        var folder = Directory.CreateDirectory(Path.Join(root, "refused")).FullName;
        var refusing = new FileInfo(Path.Join(folder, "refusing.txt"));
        var accepting = Path.Join(folder, "accepting.txt");
        File.WriteAllText(refusing.FullName, "no");
        File.WriteAllText(accepting, "yes");
        var user = WindowsIdentity.GetCurrent().User ?? throw new InvalidOperationException("The test has no user.");
        var deny = new FileSystemAccessRule(user, FileSystemRights.WriteAttributes, AccessControlType.Deny);
        var security = refusing.GetAccessControl();
        security.AddAccessRule(deny);
        refusing.SetAccessControl(security);
        var operations = new FileOperations();
        try
        {
            var report = await Run(operations, folder, [Row(refusing.FullName), Row(accepting)],
                new(FileAttributes.Hidden, 0, null, false), token);
            Require(report is { Items: 1, Stopped: false, Issues: [{ Failure: AttributeFailure.Failed { WindowsError: 5 } } issue] } &&
                issue.Path == refusing.FullName && (File.GetAttributes(accepting) & FileAttributes.Hidden) != 0,
                "Attributes did not report a refusing entry or stopped at it.");
        }
        finally
        {
            security.RemoveAccessRule(deny);
            refusing.SetAccessControl(security);
            await operations.ShutdownAsync();
        }
    }

    private static Task<AttributeReport> Run(FileOperations operations, string folder, ImmutableArray<FolderEntry> entries,
        AttributeChange change, CancellationToken token) =>
        operations.StartChangeAttributes(new(folder), entries, change, token).Completion.WaitAsync(token);

    private static FolderEntry Row(string path) => new(Path.GetFileName(path), File.GetAttributes(path), null, null);

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
