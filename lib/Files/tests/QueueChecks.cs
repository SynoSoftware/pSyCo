using System.Buffers.Binary;
using Syno.Files;

internal static class QueueChecks
{
    private static readonly DeviceId A = new("a");
    private static readonly DeviceId B = new("b");

    internal static async Task RunAsync()
    {
        CheckLanes();
        CheckPriority();
        CheckReplacedTurn();
        CheckNestedMoves();
        CheckHeldDevices();
        CheckUsedFiles();
        await CheckDispatchAsync();
        await CheckDeleteWaitingForTransferAsync();
        await CheckStalledTransferAsync();
        await CheckStalledCopyWorkersAsync();
        await CheckRestAsync();
        CheckVolumeDevices();
        if (OperatingSystem.IsWindows())
            CheckLocalVolume();
        Console.WriteLine("PASS: separate device lanes, atomic grants, copies that share files one after the other, priority yields, pause between and inside files, and Stop.");
    }

    private static async Task CheckStalledTransferAsync()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var finish = new TaskCompletionSource<TransferReport>(TaskCreationOptions.RunContinuationsAsynchronously);
        var operation = new Operation<TransferProgress, TransferReport>((_, token) => finish.Task.WaitAsync(token), deadline.Token);
        var queue = new OperationQueue();
        var blocked = queue.Enqueue(OperationLane.Transfers, [A, B], operation.Id);
        var next = queue.Enqueue(OperationLane.Transfers, [A]);
        var location = new TransferLocations(@"\\nas\files", @"D:\copy");
        var clock = new TestClock();
        using var watch = new TransferStallWatch(new(queue, blocked), clock, operation);
        Check(await queue.WaitForReadAsync(blocked, deadline.Token), "The admitted turn refused its companion read.");
        Check(await queue.EnterWorkAsync(blocked, deadline.Token), "The first transfer did not start.");
        var initialGrant = Grant(queue, blocked);
        using (watch.Begin(location))
        {
            var first = watch.BeginCopy("first.bin");
            Check(operation.ReadProgress().Progress is
                { CurrentFile: { Name: "first.bin", BytesReady: 0, TotalBytes: null }, BytesTransferred: 0 },
                "A copy waiting for its first byte did not publish its source name.");
            first.Transferred(new(0, Total: 12));
            Check(operation.ReadProgress().Progress is { CurrentFile: { BytesReady: 0, TotalBytes: 12 }, BytesTransferred: 0 },
                "Learning the file size did not establish a meter at zero bytes.");
            clock.Advance(TimeSpan.FromSeconds(2));
            first.Transferred(new(4, Total: 12));
            clock.Advance(TimeSpan.FromSeconds(1));
            Check(State(queue, next).Mode == TurnMode.Waiting, "A transfer making progress released its slot.");
            first.Transferred(new(4, Total: 12));
            clock.Advance(TimeSpan.FromSeconds(2));
            Check(State(queue, blocked) is { Mode: TurnMode.SetAside, Grant: null, StalledTransfer: var waitingFor } &&
                  waitingFor == location && State(queue, next).Mode == TurnMode.Running &&
                  operation.ReadProgress().Progress is
                      { CurrentFile: { Name: "first.bin", BytesReady: 4, TotalBytes: 12 }, BytesTransferred: 4 },
                "A stalled call kept a device or lost its current file, locations, or bytes.");
            Check(queue.SetPaused(blocked, true), "A stalled transfer rejected a manual pause.");
            first.End();
        }
        Check(operation.ReadProgress().Progress is { CurrentFile: null, BytesTransferred: 4, BytesInFlight: 4 },
            "The returned call left its previous file visible or dropped its unsettled bytes.");

        queue.LeaveWork(blocked);
        Finish(queue, next);
        Check(State(queue, blocked) is { Mode: TurnMode.Yielded, IsPaused: true, Grant: null, StalledTransfer: null },
            "A returning call cleared a manual pause or kept stale stall state.");
        Check(queue.SetPaused(blocked, false) && Grant(queue, blocked) != initialGrant &&
              await queue.EnterWorkAsync(blocked, deadline.Token), "A returning transfer failed to acquire a new grant.");

        var later = queue.Enqueue(OperationLane.Transfers, [B]);
        using (watch.Begin(location))
        {
            var second = watch.BeginCopy("second.bin");
            second.Transferred(new(0, Total: 30, Reused: 7));
            Check(operation.ReadProgress().Progress is
                { CurrentFile: { Name: "second.bin", BytesReady: 7, TotalBytes: 30 }, BytesTransferred: 4 },
                "A continued copy did not display its verified prefix independently of its new writes.");
            second.Transferred(new(2, Total: 30, Reused: 7));
            Check(operation.ReadProgress().Progress is { CurrentFile.BytesReady: 9, BytesTransferred: 6 },
                "The continued copy did not add its new writes to both counters.");
            Check(queue.Stop(blocked) && State(queue, later).Mode == TurnMode.Waiting,
                "Stop released a device before a progressing call drained.");
            clock.Advance(TimeSpan.FromSeconds(3));
            Check(State(queue, blocked) is { Mode: TurnMode.Stopping, Grant: null } &&
                  State(queue, later).Mode == TurnMode.Running && !await queue.EnterWorkAsync(blocked, deadline.Token),
                "A stopped, stalled transfer held the queue or accepted another worker.");
            second.End();
        }
        queue.LeaveWork(blocked);
        queue.CompleteWork(blocked);
        Finish(queue, later);
        finish.SetResult(new TransferReport([], Stopped: true));
        await operation.Completion.WaitAsync(deadline.Token);
        Check(operation.ReadProgress() is { Ended: true, Progress: { CurrentFile: null, BytesTransferred: 6 } },
            "The ended operation still named an active file.");
    }

    // Several copy workers hold the turn's work while the walk waits outside it, as a Copy to a USB stick does.
    private static async Task CheckStalledCopyWorkersAsync()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var finish = new TaskCompletionSource<TransferReport>(TaskCreationOptions.RunContinuationsAsynchronously);
        var operation = new Operation<TransferProgress, TransferReport>((_, token) => finish.Task.WaitAsync(token), deadline.Token);
        var queue = new OperationQueue();
        var copying = queue.Enqueue(OperationLane.Transfers, [A, B], operation.Id);
        var next = queue.Enqueue(OperationLane.Transfers, [B]);
        var walkFolder = new TransferLocations(@"C:\from", @"E:\to");
        var copyFolder = new TransferLocations(@"C:\from\sub", @"E:\to\sub");
        var clock = new TestClock();
        using var watch = new TransferStallWatch(new(queue, copying), clock, operation);
        var amounts = new List<ulong>();
        void ReadAmount()
        {
            var progress = operation.ReadProgress().Progress;
            amounts.Add(progress.BytesSettled + progress.BytesInFlight);
        }

        Check(await queue.EnterWorkAsync(copying, deadline.Token) && await queue.EnterWorkAsync(copying, deadline.Token) &&
              await queue.EnterWorkAsync(copying, deadline.Token), "The copy workers did not start.");
        var firstGrant = Grant(queue, copying);
        var walking = watch.Begin(walkFolder);
        var large = watch.BeginCopy("large.bin");
        var firstWorker = watch.Begin(copyFolder);
        var small = watch.BeginCopy("small.bin");
        var secondWorker = watch.Begin(copyFolder);
        large.Transferred(new(1500, Total: 2000));
        ReadAmount();
        small.Transferred(new(10, Total: 100));
        ReadAmount();
        large.Transferred(new(1600, Total: 2000));
        ReadAmount();
        Check(operation.ReadProgress().Progress is
                { CurrentFile: { Name: "small.bin", BytesReady: 10 }, BytesInFlight: 1610, BytesTransferred: 1610 },
            "Another copy's bytes replaced the current file, or the bytes in flight lost a copy.");
        walking.Dispose();
        queue.LeaveWork(copying);
        ReadAmount();
        Check(operation.ReadProgress().Progress is { CurrentFile.Name: "small.bin", BytesInFlight: 1610 },
            "The end of a walk step cleared the current file or the bytes of the running copies.");

        clock.Advance(TimeSpan.FromSeconds(2));
        large.Transferred(new(1700, Total: 2000));
        clock.Advance(TimeSpan.FromSeconds(2));
        Check(State(queue, copying).Mode == TurnMode.Running && State(queue, next).Mode == TurnMode.Waiting,
            "Copy workers that made progress released the turn's devices.");
        clock.Advance(TimeSpan.FromSeconds(1));
        Check(State(queue, copying) is { Mode: TurnMode.SetAside, Grant: null, StalledTransfer: var waitingFor } &&
              waitingFor == copyFolder && State(queue, next).Mode == TurnMode.Running,
            "Two stalled copy workers kept the turn's devices while the walk waited outside the turn's work.");

        large.End();
        firstWorker.Dispose();
        queue.LeaveWork(copying);
        ReadAmount();
        Check(State(queue, copying).Mode == TurnMode.SetAside && operation.ReadProgress().Progress.CurrentFile?.Name == "small.bin",
            "The turn yielded while a copy worker was still inside it, or a finished copy cleared another copy's name.");
        small.End();
        secondWorker.Dispose();
        queue.LeaveWork(copying);
        ReadAmount();
        Check(State(queue, copying).Mode == TurnMode.Yielded &&
              operation.ReadProgress().Progress is { CurrentFile: null, BytesInFlight: 1710 },
            "The last returning copy did not yield the turn, or its end dropped unsettled bytes.");
        Check(amounts.Zip(amounts.Skip(1)).All(pair => pair.First <= pair.Second),
            "The bytes ready decreased while copies ran: " + string.Join(", ", amounts));

        Finish(queue, next);
        Check(State(queue, copying).Mode == TurnMode.Running && Grant(queue, copying) != firstGrant,
            "The returned turn did not get a fresh grant.");
        Check(queue.Stop(copying), "The returned turn could not stop.");
        queue.CompleteWork(copying);
        finish.SetResult(new TransferReport([], Stopped: true));
        await operation.Completion.WaitAsync(deadline.Token);
    }

    private static async Task CheckDispatchAsync()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var queue = new OperationQueue();
        var first = queue.Enqueue(OperationLane.Deletes, [A]);
        Check(await queue.EnterWorkAsync(first, deadline.Token) && await queue.EnterWorkAsync(first, deadline.Token),
            "The admitted turn refused a worker.");
        var second = queue.Enqueue(OperationLane.Deletes, [A]);
        Check(queue.SetPaused(first, paused: true), "The running turn could not be paused.");
        var parked = queue.EnterWorkAsync(first, deadline.Token).AsTask();
        queue.LeaveWork(first);
        Check(!parked.IsCompleted && State(queue, second).Mode == TurnMode.Waiting,
            "Pause released the device with an active worker.");
        queue.LeaveWork(first);
        Check(State(queue, first).Mode == TurnMode.Yielded && State(queue, second).Mode == TurnMode.Running,
            "The device was not released once all workers were quiet.");
        Check(queue.SetPaused(first, paused: false) && !parked.IsCompleted,
            "The parked worker resumed while another turn held its slot.");
        Finish(queue, second);
        Check(await parked.WaitAsync(deadline.Token), "The parked worker failed to resume with a new grant.");

        var third = queue.Enqueue(OperationLane.Deletes, [A]);
        Check(queue.Stop(first) && !await queue.EnterWorkAsync(first, deadline.Token) &&
              State(queue, third).Mode == TurnMode.Waiting,
            "Stop admitted new work or released the device before the worker finished.");
        queue.LeaveWork(first);
        queue.CompleteWork(first);
        Check(queue.Observe(first) is null && State(queue, third).Mode == TurnMode.Running,
            "A stopped worker did not retire and release its device.");
    }

    private static async Task CheckDeleteWaitingForTransferAsync()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var queue = new OperationQueue();
        var transfer = queue.Enqueue(OperationLane.Transfers, [A]);
        var end = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ready = queue.Enqueue(OperationLane.Deletes, [A]);
        var held = queue.Enqueue(OperationLane.Deletes, [A]);
        var readyGrant = Grant(queue, ready);
        Check(queue.MoveBefore(held, ready) && queue.Report(readyGrant, WorkerUpdate.Quiet),
            "Could not put the dependent Delete ahead of ready work.");

        var initialGrant = Grant(queue, held);
        var parked = queue.WaitForTransferAsync(held, new(transfer), end.Task, deadline.Token).AsTask();
        Check(State(queue, held) is { Mode: TurnMode.WaitingForTransfer, Grant: null, BlockingTransfer: var blocker } &&
              blocker == transfer && State(queue, ready).Mode == TurnMode.Running &&
              State(queue, transfer).Mode == TurnMode.Running && !queue.Report(initialGrant, WorkerUpdate.Finished),
            "The waiting Delete retained its grant, held back ready work, or lost the dependency.");
        Check(queue.SetPaused(held, true), "The waiting Delete could not be paused.");
        Finish(queue, transfer);
        Check(!parked.IsCompleted, "The Delete resumed before the transfer's outcome was available.");
        end.SetException(new IOException("The transfer failed."));
        Check(await parked.WaitAsync(deadline.Token) &&
              State(queue, held) is { Mode: TurnMode.Yielded, IsPaused: true, Grant: null, BlockingTransfer: null },
            "A failed transfer left the Delete waiting or cleared its manual pause.");
        Finish(queue, ready);
        Check(queue.SetPaused(held, false) && Grant(queue, held) != initialGrant,
            "The Delete did not acquire a fresh grant when it became ready.");
        Finish(queue, held);

        var stillRunning = queue.Enqueue(OperationLane.Transfers, [A]);
        var unfinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var canceled = queue.Enqueue(OperationLane.Deletes, [A]);
        var run = queue.RunAsync(canceled, (work, stop) =>
            work.Queue.WaitForTransferAsync(work.Turn, new(stillRunning), unfinished.Task, stop).AsTask(), deadline.Token);
        while (true)
        {
            var snapshot = queue.Snapshot();
            if (snapshot.Turns.Any(turn => turn.Turn == canceled && turn.Mode == TurnMode.WaitingForTransfer))
                break;
            await queue.WaitForChangeAsync(snapshot.Sequence, deadline.Token);
        }
        Check(queue.Stop(canceled) && !await run.WaitAsync(deadline.Token) && queue.Observe(canceled) is null &&
              !unfinished.Task.IsCompleted && State(queue, stillRunning).Mode == TurnMode.Running,
            "Stop did not release the waiting Delete independently of its transfer.");
        Finish(queue, stillRunning);
    }

    private static void CheckVolumeDevices()
    {
        var extents = new byte[80];
        BinaryPrimitives.WriteUInt32LittleEndian(extents, 3);
        BinaryPrimitives.WriteUInt32LittleEndian(extents.AsSpan(8), 9);
        BinaryPrimitives.WriteUInt32LittleEndian(extents.AsSpan(32), 2);
        BinaryPrimitives.WriteUInt32LittleEndian(extents.AsSpan(56), 9);
        var disks = OperationVolume.ReadDisks(extents);
        Check(disks.SequenceEqual([new DeviceId("disk:2"), new DeviceId("disk:9")]),
            "A spanned volume lost a disk or counted the same disk twice.");
        Check(OperationVolume.ReadDisks(extents.AsSpan(0, 60)).IsEmpty,
            "A truncated extent table supplied a partial device set.");

        var first = OperationVolume.FromShare(@"\\?\UNC\Storage\Users\Work") ?? throw new InvalidOperationException();
        var sameShare = OperationVolume.FromShare(@"\\storage\users") ?? throw new InvalidOperationException();
        var otherShare = OperationVolume.FromShare(@"\\STORAGE\Backups\2026") ?? throw new InvalidOperationException();
        var otherServer = OperationVolume.FromShare(@"\\Elsewhere\Users") ?? throw new InvalidOperationException();
        Check(first.Id == sameShare.Id && first.Id != otherShare.Id && OperationVolume.FromShare(@"\\Storage\") is null,
            "Share identity changed with spelling or lost its share boundary.");

        var queue = new OperationQueue();
        queue.Enqueue(OperationLane.Transfers, first.Devices);
        var waiting = queue.Enqueue(OperationLane.Transfers, otherShare.Devices);
        var independent = queue.Enqueue(OperationLane.Transfers, otherServer.Devices);
        Check(State(queue, waiting).Mode == TurnMode.Waiting && State(queue, independent).Mode == TurnMode.Running,
            "Different shares on one server bypassed its slot, or different servers shared a slot.");
        Console.WriteLine("PASS: volume extents and server-based device admission.");
    }

    private static void CheckLocalVolume()
    {
        var directory = Directory.CreateTempSubdirectory("pSyCo-Volume-");
        try
        {
            var child = directory.CreateSubdirectory("child");
            var first = Read(directory.FullName);
            var second = Read(child.FullName);
            Check(first.Id == second.Id && !first.Devices.IsEmpty && first.Devices.SequenceEqual(second.Devices),
                "Two directories on the same mounted volume acquired different device identities.");
        }
        finally
        {
            directory.Delete(recursive: true);
        }

        static OperationVolume Read(string path)
        {
            if (EntryHandle.OpenParent(path) is not EntryOpen.Opened opened)
                throw new InvalidOperationException("Could not open the temporary directory.");
            using var entry = opened.Entry;
            return OperationVolume.Read(entry) ?? throw new InvalidOperationException("Could not identify the temporary volume.");
        }
    }

    private static void CheckLanes()
    {
        var queue = new OperationQueue();
        var transfer = queue.Enqueue(OperationLane.Transfers, [A, A]);
        var pair = queue.Enqueue(OperationLane.Transfers, [A, B]);
        var independent = queue.Enqueue(OperationLane.Transfers, [B]);
        var delete = queue.Enqueue(OperationLane.Deletes, [A]);
        var waitingDelete = queue.Enqueue(OperationLane.Deletes, [A]);
        Check(State(queue, pair).Mode == TurnMode.Waiting && State(queue, independent).Mode == TurnMode.Running &&
              State(queue, delete).Mode == TurnMode.Running && State(queue, waitingDelete).Mode == TurnMode.Waiting,
            "A waiting volume pair held a partial grant, or Delete shared a transfer slot.");

        var before = queue.Snapshot();
        queue.StopLane(OperationLane.Deletes);
        Check(queue.Snapshot().Sequence == before.Sequence + 1 &&
              State(queue, delete).Mode == TurnMode.Stopping && State(queue, waitingDelete).Mode == TurnMode.Ended &&
              State(queue, transfer).Mode == TurnMode.Running,
            "Cancel all Deletes started waiting work or stopped a transfer.");
        var finishedGrant = Grant(queue, transfer);
        Finish(queue, transfer);
        Check(queue.Observe(transfer) is null && !queue.Report(finishedGrant, WorkerUpdate.Finished) &&
              State(queue, pair).Mode == TurnMode.Waiting,
            "The finished turn stayed in the queue or the waiting pair was admitted before both devices were free.");
        Finish(queue, independent);
        Check(State(queue, pair).Mode == TurnMode.Running, "The pair did not acquire both free devices.");
    }

    // Edit changes a copy that waits. The changed one must not start before its turn, or while the person paused the old one.
    private static void CheckReplacedTurn()
    {
        var queue = new OperationQueue();
        var running = queue.Enqueue(OperationLane.Transfers, [A]);
        var waiting = queue.Enqueue(OperationLane.Transfers, [A]);
        var last = queue.Enqueue(OperationLane.Transfers, [A]);
        Check(!queue.Hold(running) && queue.SetPaused(waiting, true) && queue.Hold(waiting) && !queue.Hold(waiting),
            "A turn that has started could be replaced, or one that waits could not.");
        var changed = queue.Enqueue(OperationLane.Transfers, [B], replaces: waiting);
        Check(State(queue, changed) is { Mode: TurnMode.Waiting, IsPaused: true } && State(queue, waiting).Mode == TurnMode.Ended &&
              queue.Snapshot().Turns.Select(static turn => turn.Turn).Where(turn => turn != waiting).SequenceEqual([running, changed, last]),
            "The turn that replaces another one did not take its place and its pause.");
        Check(queue.SetPaused(changed, false) && State(queue, changed).Mode == TurnMode.Running, "The turn that replaced a paused one could not be resumed.");

        Check(queue.Hold(last), "A waiting turn could not be held.");
        Finish(queue, running);
        Check(State(queue, last).Mode == TurnMode.Waiting, "A turn started while another one was about to replace it.");
        queue.Release(last);
        Check(State(queue, last).Mode == TurnMode.Running, "A turn that nothing replaced did not go on.");
    }

    private static void CheckPriority()
    {
        var queue = new OperationQueue();
        var first = queue.Enqueue(OperationLane.Transfers, [A]);
        var second = queue.Enqueue(OperationLane.Transfers, [B]);
        var pair = queue.Enqueue(OperationLane.Transfers, [A, B]);
        Check(queue.MoveBefore(pair, second) && State(queue, second).Mode == TurnMode.Running,
            "A pair that could not acquire its earlier device interrupted its other device.");
        Check(queue.MoveBefore(pair, first) && State(queue, first).Mode == TurnMode.Yielding &&
              State(queue, second).Mode == TurnMode.Yielding && State(queue, pair).Mode == TurnMode.Waiting,
            "The priority pair did not wait for both running workers to become quiet.");

        var firstGrant = Grant(queue, first);
        Check(queue.Report(firstGrant, WorkerUpdate.Quiet) && State(queue, first).Mode == TurnMode.Yielded &&
              State(queue, pair).Mode == TurnMode.Waiting, "A yielded worker reclaimed its grant before the priority pair could run.");
        Check(queue.Report(Grant(queue, second), WorkerUpdate.Quiet) && State(queue, pair).Mode == TurnMode.Running,
            "The priority pair was not admitted when the last worker became quiet.");

        Check(queue.SetPaused(first, true), "A yielded worker could not be paused manually.");
        Finish(queue, pair);
        Check(State(queue, first) is { Mode: TurnMode.Yielded, IsPaused: true, Grant: null } &&
              State(queue, second).Mode == TurnMode.Running && !queue.Report(firstGrant, WorkerUpdate.Finished),
            "A manual pause did not survive, or a retired grant could still update a turn.");

        var other = queue.Enqueue(OperationLane.Transfers, [A]);
        Check(queue.Stop(first) && State(queue, first) is { Mode: TurnMode.Stopping, Grant: null } &&
              State(queue, other).Mode == TurnMode.Running,
            "Stop of a yielded turn waited for its device or took it from another turn.");
        queue.CompleteWork(first);
        Finish(queue, other);
    }

    // An SSD beside a slower drive has room for another copy, so only the files that both use keep two copies apart.
    private static void CheckHeldDevices()
    {
        var ssd = Volume(StorageClass.Ssd, "ssd");
        var stick = Volume(StorageClass.Usb, "stick");
        var disk = Volume(StorageClass.HardDisk, "disk");
        Check(Held([ssd], stick) is "stick" && Held([stick], ssd) is "stick" && Held([ssd], Volume(StorageClass.Ssd, "other")) is "other,ssd" &&
              Held([disk], stick) is "disk,stick" && Held([ssd, disk], ssd) is "disk,ssd" && Held([ssd, disk], stick) is "disk,stick" &&
              Held([ssd], ssd) is "ssd",
            "A copy holds an SSD that the slower drive leaves idle, or does not hold a drive that sets its speed.");

        static OperationVolume Volume(StorageClass storage, string device) => new(new(device), [new DeviceId(device)], storage: storage);
        static string Held(OperationVolume[] sources, OperationVolume destination) =>
            string.Join(',', OperationVolume.HeldBy(sources, destination).Select(static device => device.Value).Distinct().Order());
    }

    private static void CheckUsedFiles()
    {
        Check(Read(@"C:\a", "x").Meets(Change(@"C:\A", "X")) && !Read(@"C:\a", "x").Meets(Change(@"C:\a", "y")) &&
              Change(@"C:\a", "x").Meets(Read(@"C:\a\x\deep")) && Read(@"C:\a\x\deep", "file").Meets(Change(@"C:\a", "x")) &&
              !Read(@"C:\a\xy", "file").Meets(Change(@"C:\a", "x")) && !Read(@"C:\ab").Meets(Change(@"C:\a")) &&
              Change("C:").Meets(Read(@"C:\a")) && !Read(@"C:\a").Meets(Read(@"C:\a")),
            "Two operations that share files were not recognised, or two that do not were.");

        // The first copy fills the folder that the others read.
        var queue = new OperationQueue();
        var fill = queue.Enqueue(OperationLane.Transfers, [A], files: Change(@"C:\a", "x"));
        var read = queue.Enqueue(OperationLane.Transfers, [B], files: Read(@"C:\a\x"));
        var other = queue.Enqueue(OperationLane.Transfers, [new("c")], files: Read(@"C:\b"));
        Check(State(queue, read) is { Mode: TurnMode.Waiting, WaitsFor: var waitsFor } && waitsFor == fill &&
              State(queue, other) is { Mode: TurnMode.Running, WaitsFor: null },
            "A copy started from a folder that another copy still fills, or one without shared files waited.");
        Check(queue.SetPaused(fill, true) && State(queue, read).Mode == TurnMode.Waiting, "A copy read files that a paused one still wrote.");
        Check(queue.Report(Grant(queue, fill), WorkerUpdate.Quiet) && State(queue, read).Mode == TurnMode.Running, "A paused copy held up one that needs its files.");

        queue = new();
        fill = queue.Enqueue(OperationLane.Transfers, [A], files: Change(@"C:\a", "x"));
        read = queue.Enqueue(OperationLane.Transfers, [B], files: Read(@"C:\a\x"));
        Check(queue.MoveBefore(read, fill) && State(queue, read).Mode == TurnMode.Waiting && State(queue, fill).Mode == TurnMode.Yielding,
            "A copy that the person put first read files that another one still wrote, or did not ask it to make room.");
        Check(queue.Report(Grant(queue, fill), WorkerUpdate.Quiet) && State(queue, read).Mode == TurnMode.Running && State(queue, fill).Mode == TurnMode.Yielded,
            "A copy that the person put first waited for the files of one behind it.");
        Finish(queue, read);
        Check(State(queue, fill).Mode == TurnMode.Running, "The copy that made room for its files did not go on.");

        queue = new();
        fill = queue.Enqueue(OperationLane.Transfers, [A], files: Change(@"C:\a", "x"));
        read = queue.Enqueue(OperationLane.Transfers, [B], files: Read(@"C:\a\x"));
        Finish(queue, fill);
        Check(State(queue, read) is { Mode: TurnMode.Running, WaitsFor: null }, "A copy went on waiting for one that ended.");

        // One that is put first takes the drives of a copy that uses the same files, and that copy goes on after it.
        queue = new();
        fill = queue.Enqueue(OperationLane.Transfers, [A], files: Change(@"C:\a", "x"));
        var between = queue.Enqueue(OperationLane.Transfers, [B]);
        read = queue.Enqueue(OperationLane.Transfers, [A, B], files: Read(@"C:\a\x"));
        Check(queue.MoveBefore(read, fill) && queue.Report(Grant(queue, fill), WorkerUpdate.Quiet) &&
              queue.Report(Grant(queue, between), WorkerUpdate.Quiet) && State(queue, read).Mode == TurnMode.Running &&
              State(queue, fill) is { Mode: TurnMode.Yielded, WaitsFor: var first } && first == read,
            "A copy that was put first did not get the drives of the ones that made room for it.");
        Finish(queue, read);
        Check(State(queue, fill).Mode == TurnMode.Running && State(queue, between).Mode == TurnMode.Running, "The copies that made room did not go on.");

        // The copy that made room goes on first when the one that was put first waits, through a third, for it.
        queue = new();
        var occupying = queue.Enqueue(OperationLane.Transfers, [B]);
        fill = queue.Enqueue(OperationLane.Transfers, [B], files: Change(@"C:\a", "x"));
        Check(queue.SetPaused(fill, true), "Could not pause a waiting copy.");
        var started = queue.Enqueue(OperationLane.Transfers, [A], files: Read(@"C:\a\x"));
        read = queue.Enqueue(OperationLane.Transfers, [A], files: Read(@"C:\a\x"));
        Check(State(queue, started).Mode == TurnMode.Running && queue.MoveBefore(read, started) && queue.SetPaused(fill, false) &&
              queue.Report(Grant(queue, started), WorkerUpdate.Quiet), "The fixture of three copies did not start.");
        Finish(queue, occupying);
        Check(State(queue, started).Mode == TurnMode.Running, "Three copies waited for each other.");
        Check(State(queue, fill) is { Mode: TurnMode.Waiting, WaitsFor: var reader } && reader == started,
            "A copy changed files that one which had started still read.");
        Finish(queue, started);
        Check(State(queue, fill).Mode == TurnMode.Running, "The copy between did not follow the one that read its files.");
        Finish(queue, fill);
        Check(State(queue, read).Mode == TurnMode.Running, "The copy that was put first did not follow the one whose files it reads.");

        // A folder is half filled while the copy that fills it makes room for another one, so its reader still waits.
        queue = new();
        occupying = queue.Enqueue(OperationLane.Transfers, [B]);
        read = queue.Enqueue(OperationLane.Transfers, [B], files: Read(@"C:\a\x"));
        Check(queue.SetPaused(read, true), "Could not pause a waiting copy.");
        fill = queue.Enqueue(OperationLane.Transfers, [A], files: Change(@"C:\a", "x"));
        Check(queue.SetPaused(read, false), "Could not resume a waiting copy.");
        var favoured = queue.Enqueue(OperationLane.Transfers, [A]);
        Check(queue.MoveBefore(favoured, fill) && queue.Report(Grant(queue, fill), WorkerUpdate.Quiet), "The fixture of a copy that makes room failed.");
        Finish(queue, occupying);
        Check(State(queue, read) is { Mode: TurnMode.Waiting, WaitsFor: var filler } && filler == fill && State(queue, favoured).Mode == TurnMode.Running,
            "A copy read a folder that is half filled.");
        Finish(queue, favoured);
        Finish(queue, fill);
        Check(State(queue, read).Mode == TurnMode.Running, "The copy that waited for the whole folder did not start.");

        // A copy that started and was paused must not go on in a folder that another copy filled meanwhile.
        queue = new();
        read = queue.Enqueue(OperationLane.Transfers, [B], files: Read(@"C:\a\x"));
        Check(queue.SetPaused(read, true) && queue.Report(Grant(queue, read), WorkerUpdate.Quiet), "Could not pause a running copy.");
        fill = queue.Enqueue(OperationLane.Transfers, [A], files: Change(@"C:\a", "x"));
        Check(State(queue, fill).Mode == TurnMode.Running && queue.SetPaused(read, false) &&
              State(queue, read) is { Mode: TurnMode.Yielded, WaitsFor: var changing } && changing == fill,
            "A resumed copy read a folder while another copy filled it.");
        // The copy that fills the folder makes room, and its files stay half done.
        favoured = queue.Enqueue(OperationLane.Transfers, [A]);
        Check(queue.MoveBefore(favoured, fill) && queue.Report(Grant(queue, fill), WorkerUpdate.Quiet) &&
              State(queue, favoured).Mode == TurnMode.Running && State(queue, read).Mode == TurnMode.Yielded,
            "A resumed copy read a folder that another copy had filled in part.");
        Finish(queue, favoured);
        Check(State(queue, fill).Mode == TurnMode.Running && State(queue, read).Mode == TurnMode.Yielded, "Two copies that had started waited for each other.");
        Finish(queue, fill);
        Check(State(queue, read).Mode == TurnMode.Running, "A resumed copy did not go on after the one that used its files.");

        // The person put a copy before others while it could not start; that does not put it before a copy that starts later.
        queue = new();
        occupying = queue.Enqueue(OperationLane.Transfers, [B]);
        var third = queue.Enqueue(OperationLane.Transfers, [B]);
        read = queue.Enqueue(OperationLane.Transfers, [B], files: Read(@"C:\a\x"));
        Check(queue.MoveBefore(read, third) && queue.SetPaused(read, true), "Could not order and pause a waiting copy.");
        fill = queue.Enqueue(OperationLane.Transfers, [A], files: Change(@"C:\a", "x"));
        Check(queue.SetPaused(read, false), "Could not resume a waiting copy.");
        Finish(queue, occupying);
        Check(State(queue, read) is { Mode: TurnMode.Waiting, WaitsFor: var later } && later == fill && State(queue, third).Mode == TurnMode.Running,
            "A copy that once was moved up read a folder that is half filled.");

        // The place of a waiting copy: only what stands before it, or runs, makes the one that replaces it wait.
        queue = new();
        queue.Enqueue(OperationLane.Transfers, [A]);
        fill = queue.Enqueue(OperationLane.Transfers, [A], files: Change(@"C:\a", "x"));
        queue.Enqueue(OperationLane.Transfers, [A], files: Read(@"C:\a\x"));
        Check(queue.FindBlocker([B], Change(@"C:\a", "x"), replaced: fill) is null && queue.FindBlocker([B], Change(@"C:\a", "x")) == fill,
            "A changed copy was told to wait for itself or for one behind it.");

        // A copy that waits holds no drive, so a new one that shares only the drive with it starts at once.
        queue = new();
        queue.Enqueue(OperationLane.Transfers, [A]);
        queue.Enqueue(OperationLane.Transfers, [A, B]);
        Check(queue.FindBlocker([B], Read(@"C:\b")) is null, "A new copy was told to wait for one that itself waits.");

        static UsedFiles Read(string folder, params string[] names)
        {
            var files = new UsedFiles();
            files.Read(folder, names.Length == 0 ? null : names);
            return files;
        }

        static UsedFiles Change(string folder, params string[] names)
        {
            var files = new UsedFiles();
            files.Change(folder, names.Length == 0 ? null : names);
            return files;
        }
    }

    private static void CheckNestedMoves()
    {
        var queue = new OperationQueue();
        var first = queue.Enqueue(OperationLane.Deletes, [A]);
        var second = queue.Enqueue(OperationLane.Deletes, [A]);
        var third = queue.Enqueue(OperationLane.Deletes, [A]);
        Check(queue.MoveBefore(first, third) && State(queue, first).Mode == TurnMode.Yielding &&
              queue.Report(Grant(queue, first), WorkerUpdate.Quiet) && State(queue, second).Mode == TurnMode.Running,
            "Moving a running Delete down did not give the newly earlier Delete its turn.");
        Check(queue.MoveBefore(third, second) && queue.Report(Grant(queue, second), WorkerUpdate.Quiet) &&
              State(queue, third).Mode == TurnMode.Running, "The second priority move did not yield its predecessor.");
        Finish(queue, third);
        Check(State(queue, second).Mode == TurnMode.Running && State(queue, first).Mode == TurnMode.Yielded,
            "Nested queue moves resumed in the wrong order.");
        Finish(queue, second);
        Check(State(queue, first).Mode == TurnMode.Running, "The first yielded turn did not return.");
    }

    // A worker compares a large file by itself, so it gives the disk away between two blocks and goes on where it was.
    private static async Task CheckRestAsync()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var queue = new OperationQueue();
        var comparing = queue.Enqueue(OperationLane.Transfers, [A]);
        var next = queue.Enqueue(OperationLane.Transfers, [A]);
        Check(await queue.EnterWorkAsync(comparing, deadline.Token) && queue.RestAsync(comparing).IsCompletedSuccessfully &&
              State(queue, comparing).Mode == TurnMode.Running, "A worker rested although nothing asked its turn to yield.");

        Check(queue.SetPaused(comparing, true), "A running turn could not be paused.");
        var resting = queue.RestAsync(comparing).AsTask();
        Check(!resting.IsCompleted && State(queue, comparing).Mode == TurnMode.Yielded && State(queue, next).Mode == TurnMode.Running,
            "A pause in the middle of a file did not give the disk to the next turn.");
        Finish(queue, next);
        Check(!resting.IsCompleted && queue.SetPaused(comparing, false), "A paused worker went on by itself.");
        await resting.WaitAsync(deadline.Token);
        Check(State(queue, comparing).Mode == TurnMode.Running, "Resume did not give the worker its disk back.");

        Check(queue.SetPaused(comparing, true), "The turn could not be paused again.");
        using (var stop = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token))
        {
            resting = queue.RestAsync(comparing, stop.Token).AsTask();
            stop.Cancel();
            await resting.ContinueWith(static _ => { }, TaskScheduler.Default).WaitAsync(deadline.Token);
            Check(resting.IsCanceled, "A cancelled worker went on waiting for its turn.");
            queue.LeaveWork(comparing);
        }
        Check(queue.SetPaused(comparing, false) && await queue.EnterWorkAsync(comparing, deadline.Token) && queue.SetPaused(comparing, true),
            "The turn did not go on after a cancelled rest.");
        resting = queue.RestAsync(comparing).AsTask();
        var other = queue.Enqueue(OperationLane.Transfers, [A]);
        Check(queue.Stop(comparing), "A paused turn could not stop.");
        await resting.WaitAsync(deadline.Token);
        Check(State(queue, comparing) is { Mode: TurnMode.Stopping, Grant: null } && State(queue, other).Mode == TurnMode.Running,
            "Stop of a paused comparison took the disk again.");
        queue.LeaveWork(comparing);
        queue.CompleteWork(comparing);
        Finish(queue, other);
    }

    private static TurnStatus State(OperationQueue queue, OperationId id) => queue.Snapshot().Turns.Single(turn => turn.Turn == id);

    private static TurnGrant Grant(OperationQueue queue, OperationId id) =>
        State(queue, id).Grant ?? throw new InvalidOperationException("Expected an active grant.");

    private static void Finish(OperationQueue queue, OperationId id) =>
        Check(queue.Report(Grant(queue, id), WorkerUpdate.Finished), "A live worker could not finish its turn.");

    private sealed class TestClock : TimeProvider
    {
        private long _timestamp;
        private TestTimer? _timer;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _timestamp;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new TestTimer(this, callback, state);
            timer.Change(dueTime, period);
            _timer = timer;
            return timer;
        }

        internal void Advance(TimeSpan duration)
        {
            _timestamp += duration.Ticks;
            _timer?.Fire();
        }

        private sealed class TestTimer(TestClock clock, TimerCallback callback, object? state) : ITimer
        {
            private long? _due;

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                Check(period == Timeout.InfiniteTimeSpan, "The transfer watch unexpectedly uses a periodic timer.");
                _due = dueTime == Timeout.InfiniteTimeSpan ? null : clock.GetTimestamp() + dueTime.Ticks;
                return true;
            }

            internal void Fire()
            {
                if (_due is not { } due || due > clock.GetTimestamp())
                    return;
                _due = null;
                callback(state);
            }

            public void Dispose() => _due = null;

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
