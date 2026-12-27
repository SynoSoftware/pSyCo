using System.Diagnostics;
using System.Security.AccessControl;
using System.Security.Principal;
using Syno.Files;

/// <summary>How many files a copy moves at once on each kind of drive, and that no file is lost while many are on the way.</summary>
internal static class CopySpeedChecks
{
    private const long MiB = 1L << 20;

    internal static async Task RunAsync()
    {
        CheckNumbers();
        CheckSearch();
        await CheckCrewAsync();
        await CheckSelectedFilesAsync();
        CheckRenamedFolders();
        await CheckMoveBetweenVolumesAsync();
    }

    /// <summary>A copy reads the path of a folder once, and someone can rename the folder before the next file.</summary>
    private static void CheckRenamedFolders()
    {
        var root = Directory.CreateTempSubdirectory("pSyCo-Renamed-");
        try
        {
            var (from, to) = (Path.Join(root.FullName, "from"), Path.Join(root.FullName, "to"));
            Directory.CreateDirectory(from);
            Directory.CreateDirectory(to);
            File.WriteAllText(Path.Join(from, "a.txt"), "a");
            File.WriteAllText(Path.Join(from, "b.txt"), "b");
            File.WriteAllText(Path.Join(from, "c.txt"), "c");
            using var source = ((EntryOpen.Opened)EntryHandle.OpenParent(from)).Entry;
            using var target = ((EntryOpen.Opened)EntryHandle.OpenParent(to)).Entry;
            var isCopied = Copies("a.txt");
            Directory.Move(from, from + " renamed");
            Directory.Move(to, to + " renamed");
            Check(isCopied && Copies("b.txt") && File.ReadAllText(Path.Join(to + " renamed", "b.txt")) == "b",
                "A copy did not follow a folder that was renamed.");
            // Another folder takes the old name, and it has a file of the same name.
            Directory.Move(from + " renamed", from + " again");
            File.WriteAllText(Path.Join(Directory.CreateDirectory(from + " renamed").FullName, "c.txt"), "other");
            Check(Copies("c.txt") && File.ReadAllText(Path.Join(to + " renamed", "c.txt")) == "c", "A copy took the file of another folder that has the old name.");

            bool Copies(string name)
            {
                var folder = new EntryEdits.EditParent(from, source);
                var capture = ((RenamePreparation.Ready)EntryEdits.CaptureRename(folder, name, CancellationToken.None)).Rename;
                try
                {
                    Check(capture.ReadTransferEntry(out var entry, out _) == 0, "The file could not be read.");
                    return new FileTransfer(TransferAction.Copy, new EntryDelete(), default, continues: false)
                        .Apply(new(folder, capture, entry), new(new(to, target), name)) is TransferItem.Edit { Outcome: EntryEditOutcome.Applied };
                }
                finally
                {
                    capture.Close();
                }
            }
        }
        finally
        {
            root.Delete(recursive: true);
        }
        Console.WriteLine("PASS: a copy goes on in a folder that is renamed meanwhile.");
    }

    private static async Task CheckSelectedFilesAsync()
    {
        const int count = 300;
        var root = Directory.CreateTempSubdirectory("pSyCo-Selected-");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var most = TransferOperation.MostOpenFiles;
        try
        {
            var from = root.CreateSubdirectory("from").FullName;
            var to = root.CreateSubdirectory("to").FullName;
            for (var index = 0; index < count; index++)
            {
                File.WriteAllText(Path.Join(from, $"{index}.txt"), "old");
                File.Copy(Path.Join(from, $"{index}.txt"), Path.Join(to, $"{index}.txt"));
            }
            FolderEntry[] selected = [.. new DirectoryInfo(from).GetFiles()
                .Select(static file => new FolderEntry(file.Name, file.Attributes, file.Length, file.LastWriteTimeUtc))];

            // Another copy brings new versions between the click and the start of this one.
            foreach (var path in Directory.GetFiles(from))
            {
                File.WriteAllText(path, "newer");
                File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddHours(1));
            }
            var report = await CopyAsync(ExistingFiles.UpdateNewer);
            Check(report.Counts.Completed == count && Directory.GetFiles(to).All(static path => File.ReadAllText(path) == "newer"),
                $"A Copy kept old files by rows that were read at the selection: {report.Counts}.");

            // The crew closes every file whose name is taken, and the walk decides about it once, not again and again.
            TransferOperation.MostOpenFiles = 0;
            report = await CopyAsync(ExistingFiles.KeepBoth);
            Check(report.Counts.Completed == count && Directory.GetFiles(to).Length == 2 * count,
                $"A Copy lost files whose names are taken: {report.Counts}.");

            await CheckContinuedMoveAsync(root, deadline.Token);

            async Task<TransferReport> CopyAsync(ExistingFiles policy) => await new FileOperations()
                .StartCopy(new(from, to, [.. selected], policy), deadline.Token).Completion.WaitAsync(deadline.Token);
        }
        finally
        {
            TransferOperation.MostOpenFiles = most;
            root.Delete(recursive: true);
        }
        Console.WriteLine("PASS: selected files are judged as they are when the copy starts, and none is lost when too many are open.");
    }

    /// <summary>A Move that goes on finds another file under a selected name. Its report names the file, also when too many are open.</summary>
    private static async Task CheckContinuedMoveAsync(DirectoryInfo root, CancellationToken token)
    {
        var from = root.CreateSubdirectory("moved").FullName;
        var to = root.CreateSubdirectory("arrived").FullName;
        var storage = Path.Join(root.FullName, "recovery");
        var changed = Path.Join(from, "changed.txt");
        File.WriteAllText(Path.Join(from, "first.txt"), "first");
        File.WriteAllText(changed, "old");
        File.WriteAllText(Path.Join(to, "changed.txt"), "there");
        await using var listing = await new Folders(index: null).RefreshAsync(from, token);
        FolderEntry[] rows = [.. listing.ReadPage(0, FolderListing.PageLimit).Rows.ToArray().Select(static row => row.Entry).Where(static entry => !entry.IsDirectory)];
        var session = (await FileOperations.OpenAsync(storage, cancellationToken: token)).Operations;
        var move = session.StartMove(new(from, to, [.. rows], ExistingFiles.Ask), token);
        while (move.ReadProgress() is { Progress: not { Counts.Completed: 1, Questions.Count: 1 }, Ended: false } seen)
            await move.WaitForProgressAsync(seen, token);
        Check(await session.ShutdownAsync().WaitAsync(token), "Exit did not settle a Move that asks.");

        // A program that saves writes a new file and gives it the old name.
        File.WriteAllText(changed + ".new", "new");
        File.Move(changed + ".new", changed, overwrite: true);
        var reopened = await FileOperations.OpenAsync(storage, cancellationToken: token);
        try
        {
            var report = await reopened.Operations.ContinueTransfer(reopened.Interrupted.Operations.Single(), token).Completion.WaitAsync(token);
            Check(File.Exists(changed) && report.Details.Any(item => item is TransferItem.Edit { HasFailed: true } && item.Source == changed),
                $"A Move that went on did not say that it left a file: {string.Join("; ", report.Details)}.");
        }
        finally
        {
            await reopened.Operations.ShutdownAsync();
        }
    }

    private static OperationVolume Drive(StorageClass storage, string? device = null) =>
        new(new(storage.ToString()), [new DeviceId(device ?? storage.ToString())], storage: storage);

    private static CopyNumbers Between(StorageClass from, StorageClass to) => CopyNumbers.Between([Drive(from)], Drive(to, "to"));

    private static void CheckNumbers()
    {
        var hardDisk = Between(StorageClass.HardDisk, StorageClass.HardDisk);
        var ssd = Between(StorageClass.Ssd, StorageClass.Ssd);
        var toShare = Between(StorageClass.Ssd, StorageClass.Share);
        Check(hardDisk is { Small: 4, Large: 1, LargeFrom: 4 * MiB, LargeAlone: true, IsSearched: false, FlushesLargeAlone: true } &&
              Between(StorageClass.Unknown, StorageClass.Ssd) is { Small: 16, Large: 1, LargeAlone: true, IsSearched: true } &&
              Between(StorageClass.Ssd, StorageClass.Usb) is { Small: 2, Large: 1, LargeAlone: false } &&
              ssd is { Large: 2, LargeFrom: 32 * MiB, LargeAlone: false, IsSearched: false, Flushes: 4 } &&
              toShare is { Small: 16, Large: 2, LargeFrom: 4 * MiB, LargeAlone: false, IsSearched: true, HasShare: true, Flushes: 16 },
            "A kind of drive gets another number of files at once than was measured as the fastest.");
        Check(Between(StorageClass.HardDisk, StorageClass.Share) is { Small: 16, Large: 1, LargeAlone: true } &&
              Between(StorageClass.Share, StorageClass.Usb) is { Small: 2, Large: 2, LargeAlone: false } &&
              Between(StorageClass.Share, StorageClass.Ssd).Flushes == 4,
            "The faster end of a copy did not limit it.");
        Check(toShare.PlanFor(1L << 40).Mode == CopyMode.Buffered && ssd.PlanFor(32 * MiB - 1).Mode == CopyMode.Buffered &&
              ssd.PlanFor(32 * MiB) is { Mode: CopyMode.Unbuffered, Piece: 0 } && hardDisk.PlanFor(64 * MiB).Piece == 0 &&
              CopyNumbers.Between([Drive(StorageClass.HardDisk, "to")], Drive(StorageClass.HardDisk, "to")).PlanFor(64 * MiB + 1)
                  is { Mode: CopyMode.Unbuffered, Piece: 22 << 20 } &&
              CopyNumbers.EvenPiece(33 * MiB) == 17 << 20,
            "A large file is not copied past the cache, or not in equal pieces within one hard disk.");
        Console.WriteLine("PASS: each kind of drive gets its own number of files at once, and the slower end of a copy decides.");
    }

    /// <summary>Copies files with a drive that finishes <paramref name="rate"/> files a second at a number of files at once.</summary>
    /// <returns>The number at the end.</returns>
    private static int Copied(CopyPace pace, CopyLane lane, long bytes, Func<int, double> rate)
    {
        var now = 0L;
        var number = pace.First(lane);
        for (var file = 0; file < 5000; file++)
        {
            now += (long)(Stopwatch.Frequency / rate(number));
            number = pace.Ended(lane, bytes, now);
        }
        return number;
    }

    private static void CheckSearch()
    {
        CopyPace Pace(StorageClass from, StorageClass to, DriveMemory? drives = null) =>
            new(Between(from, to), drives ?? new(), [Drive(from)], Drive(to, "to"));
        int Unknown(Func<int, double> rate) => Copied(Pace(StorageClass.Ssd, StorageClass.Unknown), CopyLane.Small, MiB, rate);
        int Share(Func<int, double> rate) => Copied(Pace(StorageClass.Ssd, StorageClass.Share), CopyLane.Small, MiB, rate);
        static DriveName Name(string device) => Devices.NameOf(new DeviceId(device));
        double OneIsBest(int number) => number == 1 ? 100 : 60;

        Check(Unknown(OneIsBest) == 1 && Unknown(static number => 50.0 * Math.Min(number, 4)) == 16 &&
              Unknown(static number => 400.0 / Math.Max(number, 4)) == 4 && Unknown(static _ => 100) == 16,
            "The search did not find the fastest number, or changed a number that does not matter.");
        Check(Share(static number => 20.0 * number) == 64 && Share(static number => 400.0 / number) == 1 &&
              Share(static number => 20.0 * Math.Min(number, 32)) == 32,
            "The search did not find that a share is faster with more files, or with one.");

        var drives = new DriveMemory();
        _ = Copied(Pace(StorageClass.Ssd, StorageClass.Share, drives), CopyLane.Small, MiB, OneIsBest);
        Check(Pace(StorageClass.Ssd, StorageClass.Share, drives).First(CopyLane.Small) == 1 &&
              Pace(StorageClass.HardDisk, StorageClass.Share, drives).First(CopyLane.Small) == 1,
            "The next copy did not start with the number of the drive.");
        drives = new();
        _ = Copied(Pace(StorageClass.Share, StorageClass.Usb, drives), CopyLane.Small, MiB, OneIsBest);
        Check(drives.Find(Name("Share"), CopyLane.Small) is null && drives.Find(Name("to"), CopyLane.Small) is null,
            "A copy between two slow drives kept a number for one of them.");

        // The person's number holds at once in a copy that runs, and it limits the copy where the other end is the slow one.
        drives = new();
        var running = Pace(StorageClass.Ssd, StorageClass.HardDisk, drives);
        Check(running.First(CopyLane.Small) == 4 && running.Ended(CopyLane.Small, 1, 1) == 4, "A hard disk did not start with 4 files at once.");
        drives.Choose(new("to"), 16);
        Check(running.Ended(CopyLane.Small, 1, 2) == 16 && running.Ended(CopyLane.Large, 1, 2) == 1,
            "A copy that runs did not follow the person's number.");
        // Another number than the usual one, which is not kept.
        var fewer = CopyNumbers.SmallOf(StorageClass.Ssd) == 2 ? 3 : 2;
        drives.Choose(new("Ssd"), fewer);
        Check(running.Passed(CopyLane.Small) == fewer, "The number of the faster drive did not limit the copy, or only once a file was copied.");
        drives.Choose(new("Ssd"), CopyNumbers.SmallOf(StorageClass.Ssd));
        drives.Detect(new("to"));
        Check(Copied(running, CopyLane.Small, MiB, OneIsBest) == 1 && drives.AtOnceOf(new("to")) == new AtOnce(1, 4, AtOnceOrigin.Detected),
            "Detect did not measure the drive in the copy that runs.");

        // Small files are slower beside a large one, which made a higher number look faster.
        drives = new();
        var pace = Pace(StorageClass.Ssd, StorageClass.Share, drives);
        var now = 0L;
        for (var file = 0; file < 8000; file++)
        {
            var isBeside = file is < 150 or >= 1200 and < 1400;
            now += Stopwatch.Frequency / (isBeside ? 100 : 500);
            pace.RunsBesideLarge(isBeside);
            pace.Ended(CopyLane.Small, MiB, now);
        }
        Check(drives.Find(Name("to"), CopyLane.Small) == 16, "A large file beside the small ones decided their number.");

        pace = Pace(StorageClass.Ssd, StorageClass.Share);
        now = 0;
        for (var file = 0; file < 200; file++)
        {
            now += Stopwatch.Frequency / 25;
            pace.Ended(CopyLane.Small, 1, now);
            Check(pace.Ended(CopyLane.Large, 8 * MiB, now) == 2, "Large files were measured while the small ones had no number yet.");
        }
        Console.WriteLine("PASS: a copy finds the fastest number of files at once for a share and for a drive that does not say what it is.");
    }

    private sealed class Work(Action<CopyTurn> run) : CopyWork
    {
        protected override void Run(CopyTurn turn) => run(turn);
    }

    private static async Task CheckCrewAsync()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using (var crew = new CopyCrew(Between(StorageClass.HardDisk, StorageClass.HardDisk)))
        {
            var gate = new Lock();
            var (small, large, most) = (0, 0, 0);
            var (wasMixed, order) = (false, new List<long>());
            CopyWork File(CopyLane lane, long bytes) => new Work(_ =>
            {
                lock (gate)
                {
                    Count(1);
                    most = Math.Max(most, small);
                    wasMixed |= large > 1 || large == 1 && small != 0;
                    if (lane == CopyLane.Large)
                        order.Add(bytes);
                }
                Thread.Yield();
                lock (gate)
                    Count(-1);

                void Count(int change)
                {
                    if (lane == CopyLane.Large)
                        large += change;
                    else
                        small += change;
                }
            }) { Lane = lane, Bytes = bytes };

            var files = Enumerable.Range(0, 300).Select(index => index % 30 == 7 ? File(CopyLane.Large, index) : File(CopyLane.Small, 1)).ToArray();
            foreach (var file in files)
                crew.Add(file);
            await Task.WhenAll(files.Select(static file => file.Done)).WaitAsync(deadline.Token);
            await crew.WaitForRoomAsync().WaitAsync(deadline.Token);
            Check(!wasMixed && most is > 0 and <= 4 && order.Count == 10,
                "On a hard disk, a large file was not alone, or more small files ran at once than the disk takes.");
        }

        // The next large file is copied while the disk writes the one before it.
        using (var crew = new CopyCrew(Between(StorageClass.HardDisk, StorageClass.HardDisk)))
        {
            using var written = new ManualResetEventSlim();
            var first = new Work(turn => turn.Flush(8 * MiB, () =>
            {
                written.Wait(deadline.Token);
                return 0;
            })) { Lane = CopyLane.Large, Bytes = 8 * MiB };
            var second = new Work(static _ => { }) { Lane = CopyLane.Large, Bytes = 4 * MiB };
            crew.Add(first);
            crew.Add(second);
            await second.Done.WaitAsync(deadline.Token);
            Check(!first.Done.IsCompleted, "The first file did not wait for the disk.");
            written.Set();
            await first.Done.WaitAsync(deadline.Token);

            var broken = new Work(static _ => throw new InvalidOperationException("broken")) { Lane = CopyLane.Small };
            var after = new Work(static _ => { }) { Lane = CopyLane.Small };
            crew.Add(broken);
            crew.Add(after);
            await after.Done.WaitAsync(deadline.Token);
            await ((Task)broken.Done).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            Check(broken.Done.IsFaulted, "A defect in a copy was not reported.");
        }
        Console.WriteLine("PASS: a large file is alone on a disk that seeks, and the next one starts while the disk writes the one before.");
    }

    // A listing can skip files when others are removed meanwhile, and a Move of this many files removes while it lists.
    // A folder that cannot be read is met once, however often the Move lists its parent. Stop leaves the drives free.
    private static async Task CheckMoveThatDoesNotFinishAsync(string from, string to, CancellationToken token)
    {
        var operations = new FileOperations();
        var tree = Directory.CreateDirectory(Path.Join(from, "partly"));
        for (var index = 0; index < 5000; index++)
            File.WriteAllBytes(Path.Join(tree.FullName, $"file{index:D4}.bin"), [1]);
        var closed = tree.CreateSubdirectory("later closed");
        var security = closed.GetAccessControl();
        var deny = new FileSystemAccessRule(WindowsIdentity.GetCurrent().User!, FileSystemRights.ListDirectory, AccessControlType.Deny);
        security.AddAccessRule(deny);
        closed.SetAccessControl(security);
        try
        {
            var report = await Move("partly").Completion.WaitAsync(token);
            Check(report is { Stopped: false, Counts.Completed: 5000 } && report.Details.Count(static item => item.HasFailed) == 1 &&
                  Directory.GetDirectories(Path.Join(to, "partly")).Length <= 1 && tree.GetFiles().Length == 0,
                $"A Move met a folder that it cannot read more than once: {report.Counts}, {Directory.GetDirectories(Path.Join(to, "partly")).Length} folders.");
        }
        finally
        {
            security.RemoveAccessRule(deny);
            closed.SetAccessControl(security);
        }

        const int folders = 60;
        const int files = 40;
        tree = Directory.CreateDirectory(Path.Join(from, "stopped"));
        for (var folder = 0; folder < folders; folder++)
        {
            var parent = tree.CreateSubdirectory($"folder{folder:D2}").FullName;
            for (var index = 0; index < files; index++)
                File.WriteAllBytes(Path.Join(parent, $"file{index:D2}.bin"), [2]);
        }
        foreach (var least in new[] { 1, 400, 1200 })
        {
            var run = Move("stopped");
            while (run.ReadProgress() is { Ended: false } progress && progress.Progress.Counts.Completed < least)
                await run.WaitForProgressAsync(progress, token);
            await run.StopAsync();
            await run.Completion.WaitAsync(token);
        }
        var last = await Move("stopped").Completion.WaitAsync(token);
        Check(!last.Stopped && !Directory.Exists(tree.FullName) && Directory.GetFiles(Path.Join(to, "stopped"), "*", SearchOption.AllDirectories).Length == folders * files,
            $"A Move after three that were stopped did not finish: {last.Counts}.");

        TransferRun Move(string name) => operations.StartMove(new(from, to,
            [new FolderEntry(name, FileAttributes.Directory, Size: null, Modified: null)], ExistingFiles.UpdateNewer), token);
    }

    private static async Task CheckMoveBetweenVolumesAsync()
    {
        const int count = 4600;
        var here = Environment.CurrentDirectory;
        if (Path.GetPathRoot(here) == Path.GetPathRoot(Path.GetTempPath()))
        {
            Console.WriteLine("NOT RUN: a Move of many files between two volumes, because the project is on the volume of the temporary folder.");
            return;
        }
        var from = Directory.CreateTempSubdirectory("pSyCo-MoveFrom-");
        var to = Directory.CreateDirectory(Path.Join(here, "pSyCo-MoveTo-" + Guid.NewGuid().ToString("N")));
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        try
        {
            var tree = from.CreateSubdirectory("tree");
            var old = to.CreateSubdirectory("tree");
            for (var index = 0; index < count; index++)
                File.WriteAllBytes(Path.Join(tree.FullName, $"file{index:D4}.bin"), BitConverter.GetBytes(index));
            tree.CreateSubdirectory("deep");
            File.WriteAllText(Path.Join(tree.FullName, "deep", "inner.txt"), "inner");
            // One file in ten replaces an older one.
            for (var index = 0; index < count; index += 10)
            {
                var path = Path.Join(old.FullName, $"file{index:D4}.bin");
                File.WriteAllText(path, "older");
                File.SetLastWriteTimeUtc(path, new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc));
            }

            var started = Stopwatch.GetTimestamp();
            var report = await new FileOperations().StartMove(new(from.FullName, to.FullName, [new FolderEntry("tree", FileAttributes.Directory,
                Size: null, Modified: null)], ExistingFiles.UpdateNewer), deadline.Token).Completion.WaitAsync(deadline.Token);
            var moved = Directory.GetFiles(old.FullName);
            Check(report is { Stopped: false } && report.Counts.Completed == count + 3 && !Directory.Exists(tree.FullName) &&
                  moved.Length == count && moved.All(static path =>
                      BitConverter.ToInt32(File.ReadAllBytes(path)) == int.Parse(Path.GetFileNameWithoutExtension(path)[4..])) &&
                  File.ReadAllText(Path.Join(old.FullName, "deep", "inner.txt")) == "inner",
                $"A Move of many files to another volume left files behind or lost one: {report.Counts}, {moved.Length} files.");
            Console.WriteLine($"PASS: a Move of {count} files to another volume moves each once, in {Stopwatch.GetElapsedTime(started).TotalSeconds:F1} s.");
            await CheckMoveThatDoesNotFinishAsync(from.FullName, to.FullName, deadline.Token);
            Console.WriteLine("PASS: a Move to another volume meets a folder that it cannot read once, and Stop leaves the drives to the next one.");
        }
        finally
        {
            from.Delete(recursive: true);
            to.Delete(recursive: true);
        }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
