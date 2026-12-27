using System.Collections.Immutable;
using Syno.Files;

if (OperatingSystem.IsWindows())
{
    await ViewerChecks.RunAsync();
    await BinaryComparisonChecks.RunAsync();
    await TextComparisonChecks.RunAsync();
    await RenameRuleChecks.RunAsync();
    await RenameBatchChecks.RunAsync();
    await ChecksumChecks.RunAsync();
    await DuplicateChecks.RunAsync();
    await ArchiveChecks.RunAsync();
    await AttributeChecks.RunAsync();
    await SourceFoldersChecks.RunAsync();
    await VerifyChecks.RunAsync();
    CheckTransferDestination();
    await CheckEntryEditsAsync();
    await CheckDirectMoveAsync();
    await CheckMoveSelectionAsync();
    await CheckMoveMergeAsync();
    await CheckCopySelectionAsync();
    await CheckFilteredTransferAsync();
    await EmptyFolderChecks.RunAsync();
    await CopiedFolderChecks.RunAsync();
    await LinkChecks.RunAsync();
    await FullDestinationChecks.RunAsync();
    await UnfinishedFileChecks.RunAsync();
    await LostDriveChecks.RunAsync();
    await HolderChecks.RunAsync();
    await AdministratorChecks.RunAsync();
    await DeniedFolderChecks.RunAsync();
    await LeftChecks.RunAsync();
    await RetryChecks.RunAsync();
    DriveChecks.Run();
    await TransferFactsChecks.RunAsync();
    await CheckParallelCopyAsync();
    await CopySpeedChecks.RunAsync();
    await CheckMissingDestinationAsync();
    await CheckNamedTransferAsync();
    await CheckQueuedCopySelectionAsync();
    await CheckReplacedTransferSourceAsync();
    await CheckDeferredTransferAsync();
    await CheckDeferredMoveAsync();
    await CheckReplacementAsync();
    await CheckSyncAsync();
    await CheckMirrorReviewAsync();
    await TreeComparisonChecks.RunAsync();
    await CheckMirrorCleanupAsync();
    await CheckMirrorOperationAsync();
    await CheckTransferRecoveryAsync();
    await CheckOperationShutdownAsync();
    await CheckSelectionRecoveryAsync();
    await CheckPartialCopyRecoveryAsync();
    await CheckNumberedFragmentRecoveryAsync();
    await CheckDeleteRecoveryAsync();
    await CheckHeldDeleteRecoveryAsync();
    await CheckDirectoryReadAheadAsync();
    await CheckMoveAdmissionAsync();
    CheckFileCopy();
    CheckFlushedCopy();
    CheckCopyInterruption();
    CheckMoveCommit();
    CheckEntryDelete();
    await CheckDeleteWalkAsync();
    await CheckHeldDeleteAsync();
    await CheckReviewedDeleteAsync();
    await CheckLiveTransferRecoveryAsync();
    await CheckInterruptedTransferDeleteAsync();
    await CheckNestedReviewedDeleteAsync();
    await CheckDeleteAdmissionAsync();
}

await CheckDestinationNamesAsync();
await QueueChecks.RunAsync();
await CheckTransferProgressAsync();
CheckFolderComparison();

var directory = Directory.CreateTempSubdirectory("pSyCo-Files-");
try
{
    var child = directory.CreateSubdirectory("child");
    var hidden = Path.Combine(directory.FullName, "alpha.txt");
    var last = Path.Combine(directory.FullName, "zulu.txt");
    File.WriteAllText(hidden, "alpha");
    File.WriteAllText(last, "zulu");
    File.SetAttributes(hidden, FileAttributes.Hidden);
    var created = new DateTimeOffset(2020, 1, 2, 3, 4, 5, TimeSpan.Zero);
    File.SetCreationTimeUtc(last, created.UtcDateTime);

    var folders = new Folders(index: null);
    await using var listing = await folders.OpenAsync(directory.FullName);
    var first = listing.ReadPage(0, 2);
    var lastPage = listing.ReadPage(2, 2);
    Check(first.Completeness == ListingCompleteness.Complete && first.Total == 3 &&
        first.Rows.Span[0].Entry.IsDirectory && first.Rows.Span[1].Entry.Name == "alpha.txt" &&
        first.Rows.Span[1].Entry.Attributes.HasFlag(FileAttributes.Hidden) &&
        lastPage.Rows.Span[0].Entry.Name == "zulu.txt", "The pages did not preserve ordered directory entries.");
    Check(lastPage.Rows.Span[0].Entry.Created == created && first.Rows.Span[0].Entry.Created is not null,
        "The listing did not carry the date each entry was created.");

    File.Delete(last);
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
    var change = await listing.WaitForChangeAsync(deadline.Token);
    Check(change.WatchFailure is null, "The folder watch failed.");
    var old = listing.ReadPage(2, 2);
    Check(old.Total == 3 && old.Rows.Span[0].IsGone, "A deleted entry did not keep its position in the held listing.");

    await using var refreshed = await folders.OpenAsync(directory.FullName);
    Check(refreshed.ReadPage(0, 2).Total == 2, "A refreshed listing included the deleted entry.");

    await using var empty = await folders.OpenAsync(child.FullName);
    await using var missing = await folders.OpenAsync(Path.Combine(directory.FullName, "missing"));
    Check(empty.ReadPage(0, 1).Completeness == ListingCompleteness.Complete &&
        missing.ReadPage(0, 1).Completeness == ListingCompleteness.Unavailable && missing.Failure is not null,
        "A missing folder was indistinguishable from a complete empty folder.");

    await listing.DisposeAsync();
    try
    {
        listing.ReadPage(0, 1);
        throw new InvalidOperationException("A released listing still accepted page reads.");
    }
    catch (ObjectDisposedException)
    {
    }

    var nested = child.CreateSubdirectory("nested");
    File.WriteAllBytes(Path.Combine(nested.FullName, "data.bin"), [1, 2, 3]);
    var zero = directory.CreateSubdirectory("zero");
    var measured = await folders.MeasureAsync(directory.FullName, deadline.Token);
    Check(measured is FolderMeasurement.Complete { Tally: { Bytes: 8, Folders: 3, Files: 2 } },
        "Folder measurement missed nested logical bytes, hidden files, or empty directories.");
    Check(await folders.MeasureAsync(zero.FullName, deadline.Token) is FolderMeasurement.Complete { Tally: { Bytes: 0 } } &&
          await folders.MeasureAsync(Path.Combine(directory.FullName, "missing"), deadline.Token) is FolderMeasurement.Unavailable,
        "An unreadable folder was reported as a known zero size.");

    using var stopped = new CancellationTokenSource();
    stopped.Cancel();
    try
    {
        await folders.MeasureAsync(directory.FullName, stopped.Token);
        throw new InvalidOperationException("A stopped measurement produced a result.");
    }
    catch (OperationCanceledException) when (stopped.IsCancellationRequested)
    {
    }
}
finally
{
    directory.Delete(recursive: true);
}

Console.WriteLine("PASS: folder listing pages, observed deletion, release, and explicit folder measurement.");

static async Task CheckDeleteAdmissionAsync()
{
    var root = Directory.CreateTempSubdirectory("pSyCo-DeleteAdmission-");
    try
    {
        using var parent = ((EntryOpen.Opened)EntryHandle.OpenParent(root.FullName)).Entry;
        var volume = OperationVolume.Read(parent) ?? throw new InvalidOperationException("Could not identify the test volume.");
        var queue = new OperationQueue();
        var operations = new FileOperations(queue, deleteWorkers: 2);
        var occupying = queue.Enqueue(OperationLane.Deletes, volume.Devices);
        var grant = queue.Observe(occupying)?.Status.Grant ?? throw new InvalidOperationException("Delete slot was unavailable.");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var abandon = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        const string name = "data.bin";
        var path = Path.Combine(root.FullName, name);
        File.WriteAllBytes(path, [1]);
        using var selected = ((EntryOpen.Opened)parent.OpenChild(name, EntryAccess.Inspect)).Entry;
        Check(selected.ReadIdentity(out var identity) == 0 && volume.VolumeGuid.HasValue,
            "Could not identify the selected file on its local volume.");
        var row = new FolderEntry(name, FileAttributes.Normal, 1, null,
            new FileIdentity(volume.VolumeGuid.GetValueOrDefault(), identity.FileId));

        var canceled = operations.StartDelete(root.FullName, [row], abandon.Token);
        await WaitForQueuedDeleteAsync(canceled.Id);
        Check(File.Exists(path) && !canceled.Completion.IsCompleted &&
              canceled.ReadProgress().Progress is { EstimatedItems: 1, Items: 0 } &&
              operations.SetPaused(canceled.Id, true) &&
              operations.ReadQueue().Turns.Single(turn => turn.Id == canceled.Id).IsPaused &&
              operations.SetPaused(canceled.Id, false), "A waiting Delete lost its identity, pause, or device slot.");
        await canceled.StopAsync().WaitAsync(deadline.Token);
        Check(await canceled.Completion.WaitAsync(deadline.Token) is { Stopped: true, Items: 0 } && File.Exists(path) &&
              queue.Observe(canceled.Id) is null && !operations.SetPaused(canceled.Id, true),
            "Stopping a waiting Delete modified the entry or retained its turn.");

        var missing = row with { Name = "missing.bin" };
        var legacy = new FolderEntry("legacy.bin", FileAttributes.Normal, 1, null);
        File.WriteAllBytes(Path.Combine(root.FullName, legacy.Name), [4]);
        var firstSibling = legacy with { Name = "first.bin" };
        var secondSibling = legacy with { Name = "second.bin" };
        var thirdSibling = legacy with { Name = "third.bin" };
        FolderEntry[] siblings = [firstSibling, secondSibling, thirdSibling];
        foreach (var sibling in siblings)
            File.WriteAllBytes(Path.Combine(root.FullName, sibling.Name), [3]);

        var pending = operations.StartDelete(root.FullName,
            [missing, row, legacy, firstSibling, secondSibling, thirdSibling, firstSibling], abandon.Token);
        await WaitForQueuedDeleteAsync(pending.Id);
        Check(queue.Snapshot().Turns.Length == 2 && siblings.All(sibling => File.Exists(Path.Combine(root.FullName, sibling.Name))),
            "The marked entries did not wait together as one Delete turn.");
        var destination = root.CreateSubdirectory("copy");
        var copy = operations.StartCopy(new(root.FullName, destination.FullName, [row], ExistingFiles.Skip), deadline.Token);
        Check(await copy.Completion.WaitAsync(deadline.Token) is { Counts.Completed: 1 } &&
              queue.Observe(pending.Id)?.Status.Mode == TurnMode.Waiting &&
              File.ReadAllBytes(Path.Combine(destination.FullName, name)).SequenceEqual(new byte[] { 1 }),
            "Copy waited for a Delete on the same device.");
        var original = Path.Combine(root.FullName, "original.bin");
        File.Move(path, original);
        File.WriteAllBytes(path, [2]);
        var legacyPath = Path.Combine(root.FullName, legacy.Name);
        var renamed = Path.Combine(root.FullName, "legacy-original.bin");
        File.Move(legacyPath, renamed);
        File.WriteAllBytes(legacyPath, [5]);
        Check(queue.Report(grant, WorkerUpdate.Finished), "Could not release the occupying Delete slot.");
        var mixed = await pending.Completion.WaitAsync(deadline.Token);
        Check(mixed is { Stopped: false, Items: 4, Bytes: 4, Issues.Count: 2 } &&
              pending.ReadProgress() is { Ended: true, Progress: { Items: 4, Bytes: 4, EstimatedItems: 6 } } &&
              mixed.Issues.Any(issue => issue.Path == Path.Join(root.FullName, missing.Name) &&
                  issue.Outcome is DeleteOutcome.Failed { WindowsError: 2 }) &&
              mixed.Issues.Any(issue => issue.Path == path && issue.Outcome is DeleteOutcome.Changed) &&
              siblings.All(sibling => !File.Exists(Path.Combine(root.FullName, sibling.Name))) &&
              File.ReadAllBytes(path).SequenceEqual(new byte[] { 2 }) && File.Exists(original) &&
              !File.Exists(legacyPath) && File.Exists(renamed),
            "A missing or replaced mark interrupted the remaining Delete work, or a file without an identity was not deleted by its name.");

        var taken = root.CreateSubdirectory("taken.bin");
        Check(await operations.StartDelete(root.FullName, [legacy with { Name = taken.Name }], abandon.Token)
              .Completion.WaitAsync(deadline.Token) is { Items: 0, Issues: [{ Outcome: DeleteOutcome.Changed }] } && Directory.Exists(taken.FullName),
            "Delete removed a folder that took the name of the selected file.");

        Check(await operations.StartDelete(root.FullName, [row with { Identity = null }], abandon.Token)
              .Completion.WaitAsync(deadline.Token)
              is { Stopped: false, Items: 1, Issues.Count: 0 } && !File.Exists(path) && File.Exists(original),
            "An admitted Delete failed or failed to release its device slot after an identity refusal.");

        File.WriteAllBytes(path, [1]);
        var blocked = queue.Enqueue(OperationLane.Deletes, volume.Devices);
        var first = operations.StartDelete(root.FullName, [row with { Identity = null }], deadline.Token);
        await WaitForQueuedDeleteAsync(first.Id);
        var second = operations.StartDelete(root.FullName, [row with { Identity = null }], deadline.Token);
        await WaitForQueuedDeleteAsync(second.Id);
        Check(operations.MoveBefore(second.Id, first.Id) &&
              operations.ReadQueue().Turns.Select(turn => turn.Id).SequenceEqual([blocked, second.Id, first.Id]),
            "Reordering two Delete operations did not publish the authoritative lane order.");

        await operations.StopLaneAsync(OperationLane.Deletes).WaitAsync(deadline.Token);
        Check(await first.Completion.WaitAsync(deadline.Token) is { Stopped: true, Items: 0 } &&
              await second.Completion.WaitAsync(deadline.Token) is { Stopped: true, Items: 0 } &&
              File.Exists(path), "Cancel all Deletes modified queued entries.");
        queue.CompleteWork(blocked);

        Check(await operations.StartDelete(root.FullName, [row with { Identity = null }], deadline.Token)
              .Completion.WaitAsync(deadline.Token) is { Stopped: false, Items: 1 } && !File.Exists(path),
            "Cancel all Deletes canceled a later submission.");

        var tree = root.CreateSubdirectory("tree");
        File.WriteAllBytes(Path.Combine(tree.FullName, "child.bin"), [9]);
        var nested = operations.StartDelete(root.FullName, [new FolderEntry(tree.Name, FileAttributes.Directory, null, null)], deadline.Token);
        Check(await nested.Completion.WaitAsync(deadline.Token) is { Stopped: false, Items: 2, Issues.Count: 0 } &&
              nested.ReadProgress().Progress is { EstimatedItems: null, Items: 2 } && !Directory.Exists(tree.FullName),
            "Delete of an unindexed folder did not proceed with an unknown total.");

        async Task WaitForQueuedDeleteAsync(OperationId id)
        {
            while (true)
            {
                var snapshot = operations.ReadQueue();
                foreach (var turn in snapshot.Turns)
                {
                    if (turn.Id == id && turn is { Lane: OperationLane.Deletes, Mode: TurnMode.Waiting })
                        return;
                }
                await operations.WaitForQueueChangeAsync(snapshot.Sequence, deadline.Token);
            }
        }
    }
    finally
    {
        root.Delete(recursive: true);
    }
    Console.WriteLine("PASS: Delete admission, queued Stop, replacement protection, and independent Copy admission.");
}

static async Task CheckDeleteWalkAsync()
{
    var root = Directory.CreateTempSubdirectory("pSyCo-DeleteWalk-");
    try
    {
        var selected = root.CreateSubdirectory("selected");
        var held = selected.CreateSubdirectory("held");
        var free = selected.CreateSubdirectory("free");
        var locked = Path.Combine(held.FullName, "locked.bin");
        var outside = root.CreateSubdirectory("outside");
        var kept = Path.Combine(outside.FullName, "kept.bin");
        File.WriteAllBytes(kept, [1]);
        File.WriteAllBytes(locked, [2, 2]);
        File.WriteAllBytes(Path.Combine(held.FullName, "free.bin"), [3, 3, 3]);
        const int fileCount = 544;
        var padding = new string('a', 176);
        for (var index = 0; index < fileCount; index++)
            File.WriteAllBytes(Path.Combine(free.FullName, $"{padding}{index:D3}.bin"), [4]);
        using var parent = ((EntryOpen.Opened)EntryHandle.OpenParent(root.FullName)).Entry;
        var row = new FolderEntry(selected.Name, FileAttributes.Directory, null, null);
        DeleteRoot[] roots = [new(row)];
        var walk = new DeleteWalk(workers: 4);
        using (var handle = File.OpenRead(locked))
        {
            var operation = Start(walk);
            var partial = await operation.Completion;
            Check(!partial.Stopped && partial.Issues.Count == 1 &&
                  partial.Issues[0].Path == Path.Combine(selected.Name, held.Name, "locked.bin") &&
                  partial.Issues[0].Outcome is DeleteOutcome.Failed { WindowsError: 32 },
                "The walk did not report the locked child without attempting to remove its ancestors.");
            Check(partial.Items == fileCount + 2 && partial.Bytes == fileCount + 3 &&
                  operation.ReadProgress() == new OperationSnapshot<DeleteProgress>(new(partial.Items, partial.Bytes), Ended: true) &&
                  Directory.Exists(held.FullName) && !Directory.Exists(free.FullName),
                "The parallel walk missed a page or failed to continue through readable siblings.");
        }

        using var stop = new CancellationTokenSource();
        stop.Cancel();
        var stopped = await Start(walk, stop.Token).Completion;
        Check(stopped.Stopped && stopped.Items == 0 && File.Exists(locked), "A stopped walk removed an entry.");

        var finished = await Start(walk).Completion;
        Check(finished is { Stopped: false, Items: 3, Bytes: 2, Issues.Count: 0 } &&
              !Directory.Exists(selected.FullName) && File.Exists(kept),
            "The walk did not remove the newly available child before removing its empty ancestors.");

        held.Create();
        var busy = Enumerable.Range(0, 40).Select(index => Path.Join(held.FullName, $"busy{index}.bin")).ToArray();
        foreach (var file in busy)
            File.WriteAllBytes(file, [1]);
        var readers = busy.Select(File.OpenRead).ToArray();
        try
        {
            var start = System.Diagnostics.Stopwatch.GetTimestamp();
            var waited = await Start(new DeleteWalk(workers: 1)).Completion;
            Check(waited is { Stopped: false, Items: 0 } && waited.Issues.Count == busy.Length && Directory.Exists(held.FullName) &&
                  System.Diagnostics.Stopwatch.GetElapsedTime(start) < TimeSpan.FromSeconds(4),
                "Files that another program holds did not wait for their release together.");
        }
        finally
        {
            foreach (var reader in readers)
                reader.Dispose();
        }
        Check(await Start(walk).Completion is { Stopped: false, Issues.Count: 0 } && !Directory.Exists(selected.FullName),
            "A held file kept its folder open after the Delete.");

        held.Create();
        var branch = held.CreateSubdirectory("branch");
        var branchFile = Path.Join(branch.FullName, "held.bin");
        var heldSibling = Path.Join(held.FullName, "ready.bin");
        var unrelated = selected.CreateSubdirectory("held-old");
        var changed = Path.Join(selected.FullName, "changed");
        File.WriteAllBytes(locked, [1]);
        File.WriteAllBytes(branchFile, [2]);
        File.WriteAllBytes(heldSibling, [3]);
        File.WriteAllBytes(Path.Join(unrelated.FullName, "ready.bin"), [4]);
        File.WriteAllBytes(changed, [5]);
        var heldEntry = new DeleteBranch.Held();
        var heldEntries = ImmutableDictionary<string, DeleteBranch>.Empty
            .Add(Path.GetFileName(locked), heldEntry)
            .Add(branch.Name, heldEntry);
        var split = new DeleteBranch.Split(ImmutableDictionary<string, DeleteBranch>.Empty
            .Add(held.Name, new DeleteBranch.Split(heldEntries))
            .Add(Path.GetFileName(changed), new DeleteBranch.Split(heldEntries)));
        var work = new DeleteWork(roots)
        {
            Branches = ImmutableDictionary<DeleteRoot, DeleteBranch.Split>.Empty.Add(roots[0], split)
        };
        using (File.OpenRead(branchFile))
        {
            var operation = new Operation<DeleteProgress, DeleteReport>((progress, token) => walk.RemoveAsync(parent, work, progress, token));
            var prepared = await operation.Completion;
            Check(prepared is { Stopped: false, Items: 3, Bytes: 2, Issues: [{ Outcome: DeleteOutcome.Changed } issue] } &&
                  issue.Path == Path.Combine(selected.Name, "changed") && File.Exists(locked) && File.Exists(branchFile) &&
                  File.Exists(changed) && !File.Exists(heldSibling) && !Directory.Exists(unrelated.FullName),
                "The walk entered a held subtree, removed a substituted ancestor, or missed ready siblings.");
        }
        var substitute = selected.CreateSubdirectory("substitute");
        var emptyAfterRelease = selected.CreateSubdirectory("finish");
        File.WriteAllBytes(Path.Join(substitute.FullName, "held.bin"), [6]);
        File.WriteAllBytes(Path.Join(emptyAfterRelease.FullName, "held.bin"), [6]);
        ReleasedBranch heldFolder;
        ReleasedBranch changedFolder;
        ReleasedBranch finishFolder;
        using (var selectedParent = ((EntryOpen.Opened)parent.OpenChild(selected.Name, EntryAccess.Traverse)).Entry)
        {
            using var heldParent = ((EntryOpen.Opened)selectedParent.OpenChild(held.Name, EntryAccess.Traverse)).Entry;
            heldFolder = new ReleasedBranch.Ancestor(new(held.Name, FileAttributes.Directory, null, null), Identify(selectedParent, held.Name),
            [
                new(new(Path.GetFileName(locked), FileAttributes.Normal, 1, null), Identify(heldParent, Path.GetFileName(locked))),
                new(new(branch.Name, FileAttributes.Directory, null, null), Identify(heldParent, branch.Name))
            ]);
            using var substituteParent = ((EntryOpen.Opened)selectedParent.OpenChild(substitute.Name, EntryAccess.Traverse)).Entry;
            changedFolder = new ReleasedBranch.Ancestor(new(substitute.Name, FileAttributes.Directory, null, null),
                Identify(selectedParent, substitute.Name),
                [new(new("held.bin", FileAttributes.Normal, 1, null), Identify(substituteParent, "held.bin"))]);
            using var emptyParent = ((EntryOpen.Opened)selectedParent.OpenChild(emptyAfterRelease.Name, EntryAccess.Traverse)).Entry;
            finishFolder = new ReleasedBranch.Ancestor(new(emptyAfterRelease.Name, FileAttributes.Directory, null, null),
                Identify(selectedParent, emptyAfterRelease.Name),
                [new(new("held.bin", FileAttributes.Normal, 1, null), Identify(emptyParent, "held.bin"))]);
        }
        var released = new DeleteWork([])
        {
            Released = [new ReleasedBranch.Ancestor(row, Identify(parent, selected.Name), [heldFolder, changedFolder, finishFolder])]
        };
        var arrived = Path.Join(held.FullName, "arrived.bin");
        File.WriteAllBytes(arrived, [7]);
        Directory.Move(substitute.FullName, Path.Join(root.FullName, "original-substitute"));
        substitute.Create();
        var newChild = Path.Join(substitute.FullName, "held.bin");
        File.WriteAllBytes(newChild, [8]);
        var resume = new Operation<DeleteProgress, DeleteReport>((progress, token) => walk.RemoveAsync(parent, released, progress, token));
        var resumed = await resume.Completion;
        Check(resumed is { Stopped: false, Items: 5, Issues.Count: 2 } &&
              resumed.Issues.All(static issue => issue.Outcome is DeleteOutcome.Changed) &&
              resumed.Issues.Select(static issue => issue.Path).ToHashSet().SetEquals(
                  [Path.Combine(selected.Name, held.Name), Path.Combine(selected.Name, substitute.Name)]) &&
              !File.Exists(locked) && !Directory.Exists(branch.FullName) && !Directory.Exists(emptyAfterRelease.FullName) &&
              File.Exists(changed) && File.Exists(arrived) && File.Exists(newChild),
            "Sparse cleanup removed unrelated entries, missed an empty ancestor, or acted through a replaced ancestor.");
        Check(await Start(walk).Completion is { Stopped: false, Items: 6, Issues.Count: 0 } && !Directory.Exists(selected.FullName),
            "Sparse cleanup held resources that prevented the next Delete.");

        selected.Create();
        try
        {
            Directory.CreateSymbolicLink(Path.Combine(selected.FullName, "link"), outside.FullName);
            Check(await Start(walk).Completion is { Stopped: false, Items: 2, Issues.Count: 0 } &&
                  !Directory.Exists(selected.FullName) && File.Exists(kept), "The walk entered a directory link.");
        }
        catch (IOException error) when (error.HResult == unchecked((int)0x80070522))
        {
            Console.WriteLine("SKIP: Windows denied permission to create the walk's directory symlink fixture.");
        }

        for (var index = 0; index < 8; index++)
        {
            var child = selected.CreateSubdirectory($"child-{index}");
            File.WriteAllBytes(Path.Combine(child.FullName, "payload.bin"), [1]);
        }
        var oneWorker = new DeleteWalk(workers: 1);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var bounded = await Start(oneWorker, deadline.Token).Completion;
        Check(bounded is { Stopped: false, Items: 17, Bytes: 8, Issues.Count: 0 } && !Directory.Exists(selected.FullName),
            "A full queue prevented the only Delete worker from processing the rest of the tree.");

        Operation<DeleteProgress, DeleteReport> Start(DeleteWalk delete, CancellationToken cancellationToken = default) =>
            new((operation, token) => delete.RemoveAsync(parent, new DeleteWork(roots), operation, token), cancellationToken);

        static EntryIdentity Identify(EntryHandle folder, string name)
        {
            using var entry = ((EntryOpen.Opened)folder.OpenChild(name, EntryAccess.Inspect)).Entry;
            Check(entry.ReadIdentity(out var identity) == 0, "Could not identify the released entry.");
            return identity;
        }
    }
    finally
    {
        root.Delete(recursive: true);
    }

    Console.WriteLine("PASS: parallel Delete walk, full work queue, siblings after failure, and link handling.");
}

static async Task CheckReviewedDeleteAsync()
{
    var root = Directory.CreateTempSubdirectory("pSyCo-ReviewedDelete-");
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
    var storage = Path.Join(root.FullName, "recovery");
    FileOperations? operations = null;
    try
    {
        operations = (await FileOperations.OpenAsync(storage, cancellationToken: deadline.Token)).Operations;
        var from = root.CreateSubdirectory("source").FullName;
        var to = root.CreateSubdirectory("destination").FullName;
        var independent = Directory.CreateDirectory(Path.Join(from, "independent"));
        var included = Directory.CreateDirectory(Path.Join(from, "included"));
        File.WriteAllBytes(Path.Join(independent.FullName, "ready.bin"), [9]);
        File.WriteAllBytes(Path.Join(from, "copied.bin"), [1]);
        File.WriteAllBytes(Path.Join(from, "changed.bin"), [7]);
        File.WriteAllBytes(Path.Join(from, "conflict.bin"), [2, 3]);
        File.WriteAllBytes(Path.Join(from, "ready.bin"), [4]);
        File.WriteAllBytes(Path.Join(to, "conflict.bin"), [5]);
        File.WriteAllBytes(Path.Join(to, "ready.bin"), [6]);
        await using var listing = await new Folders(index: null).RefreshAsync(from, deadline.Token);
        var rows = listing.ReadPage(0, FolderListing.PageLimit).Rows.ToArray()
            .Select(static row => row.Entry).ToImmutableArray();
        var folder = rows.Single(row => row.Name == included.Name);
        var entries = rows.Remove(folder);
        var selected = entries.Where(static entry => !entry.IsDirectory && entry.Name != "ready.bin").ToImmutableArray();
        var copy = operations.StartCopy(new(from, to, selected.Add(folder), ExistingFiles.Ask), deadline.Token);
        var waiting = await WaitForTransferAsync(copy, static progress => progress is { Counts.Completed: 3, Questions.Count: 1 },
            deadline.Token);
        var moveFrom = root.CreateSubdirectory("move-source").FullName;
        var moveTo = root.CreateSubdirectory("move-destination").FullName;
        File.WriteAllBytes(Path.Join(moveFrom, "move.bin"), [1, 2]);
        File.WriteAllBytes(Path.Join(moveTo, "move.bin"), [3]);
        File.WriteAllBytes(Path.Join(moveFrom, "left.bin"), [4]);
        File.WriteAllBytes(Path.Join(moveTo, "left.bin"), [5]);
        var independentMoveFile = Path.Join(moveFrom, "ready.bin");
        File.WriteAllBytes(independentMoveFile, [6]);
        await using var moveSource = await new Folders(index: null).RefreshAsync(moveFrom, deadline.Token);
        await using var moveDestination = await new Folders(index: null).RefreshAsync(moveTo, deadline.Token);
        var moveRows = moveSource.ReadPage(0, FolderListing.PageLimit).Rows.ToArray().Select(static row => row.Entry).ToImmutableArray();
        var moveSelection = moveRows.Where(static row => row.Name != "ready.bin").ToImmutableArray();
        var move = operations.StartMove(new(moveFrom, moveTo, moveSelection, ExistingFiles.Ask), deadline.Token);
        var moveWaiting = await WaitForTransferAsync(move, static progress => progress.Questions.Count == 2, deadline.Token);
        await using var indexed = new FolderListing(from, new(rows.ToList(), ListingSource.Index), new FolderWatch());
        Check(indexed.ReadPage(0, FolderListing.PageLimit).Total == rows.Length && indexed.Reference.Identity is null,
            "The indexed listing delayed its rows or invented a folder identity while the metadata read was pending.");
        var unconfirmed = await operations.ReviewDeleteAsync(indexed.Reference, entries, deadline.Token);
        Check(unconfirmed is { SelectedEntries: 3, CanQueue: false }, "Delete review did not report overlap while the folder ID was unknown.");
        indexed.PublishReference(listing.Reference);
        var review = await operations.ReviewDeleteAsync(indexed.Reference, entries, deadline.Token);
        Check(review is { SelectedEntries: 3, Transfers: [{ Transfer: var blocker }], CanQueue: true } && blocker == copy.Id,
            "A folder elsewhere in the Copy or an independent Move prevented Queue for the selected files.");
        var heldFolder = await operations.ReviewDeleteAsync(listing.Reference, rows, deadline.Token);
        Check(heldFolder is { SelectedEntries: 4, Reviewed: null }, "A selection that included a held folder offered Queue.");
        var heldMoveSource = await operations.ReviewDeleteAsync(moveSource.Reference, moveRows, deadline.Token);
        var movedFile = moveDestination.ReadPage(0, FolderListing.PageLimit).Rows.ToArray()
            .Single(static row => row.Entry.Name == "move.bin").Entry;
        var heldMoveDestination = await operations.ReviewDeleteAsync(moveDestination.Reference, [movedFile], deadline.Token);
        Check(heldMoveSource is { SelectedEntries: 2, Reviewed: not null } &&
              heldMoveDestination is { SelectedEntries: 1, Reviewed: not null }, "Queue could not hold both sides of the Move.");
        var removeMoveSources = operations.QueueDelete(heldMoveSource, deadline.Token);
        var removeMoveOutput = operations.QueueDelete(heldMoveDestination, deadline.Token);
        while (true)
        {
            var snapshot = operations.ReadQueue();
            if (snapshot.Turns.Count(turn => (turn.Id == removeMoveSources.Id || turn.Id == removeMoveOutput.Id) &&
                turn.BlockingTransfer == move.Id) == 2)
                break;
            await operations.WaitForQueueChangeAsync(snapshot.Sequence, deadline.Token);
        }
        Check(!File.Exists(independentMoveFile), "An independent Delete waited for the Move.");
        var replace = moveWaiting.Questions.Values.Single(question => question.Source == Path.Join(moveFrom, "move.bin"));
        var skip = moveWaiting.Questions.Values.Single(question => question.Source == Path.Join(moveFrom, "left.bin"));
        Check(move.Answer(replace.QuestionId, TransferDecision.Replace) && move.Answer(skip.QuestionId, TransferDecision.Skip) &&
              (await move.Completion.WaitAsync(deadline.Token)).Counts is { Completed: 1, Skipped: 1 },
            "Could not settle the independent Move.");
        Check(await removeMoveSources.Completion.WaitAsync(deadline.Token) is
                  { Items: 1, Issues: [{ Path: var leftPath, Outcome: DeleteOutcome.KeptForTransfer }] } &&
              leftPath == Path.Join(moveFrom, "left.bin") &&
              await removeMoveOutput.Completion.WaitAsync(deadline.Token) is { Items: 1, Issues.Count: 0 } &&
              File.Exists(Path.Join(moveFrom, "left.bin")) && !File.Exists(Path.Join(moveTo, "move.bin")),
            "Queue reported the moved source missing, removed the skipped source, or kept the verified replacement.");
        var mixed = await operations.ReviewDeleteAsync(listing.Reference,
            entries.Add(new FolderEntry("another-folder", FileAttributes.Directory, null, null)), deadline.Token);
        Check(mixed.SelectedEntries == 3 && mixed.Reviewed is null, "An incomplete folder review offered Queue.");
        var delete = operations.QueueDelete(review, deadline.Token);
        Check(!review.CanQueue, "An accepted review still offered Queue.");
        var rejected = false;
        try
        {
            operations.QueueDelete(review, deadline.Token);
        }
        catch (InvalidOperationException)
        {
            rejected = true;
        }
        Check(rejected, "The session accepted the same Queue review twice.");

        await using var destination = await new Folders(index: null).RefreshAsync(to, deadline.Token);
        var destinationEntries = destination.ReadPage(0, FolderListing.PageLimit).Rows.ToArray()
            .Select(static row => row.Entry).Where(static row => !row.IsDirectory && row.Name != "conflict.bin").ToImmutableArray();
        var destinationReview = await operations.ReviewDeleteAsync(destination.Reference, destinationEntries, deadline.Token);
        Check(destinationReview is { SelectedEntries: 2, Reviewed: not null },
            "The direct Copy destination did not produce a Queue review.");
        var destinationDelete = operations.QueueDelete(destinationReview, deadline.Token);
        while (true)
        {
            var snapshot = operations.ReadQueue();
            if (snapshot.Turns.Count(turn => (turn.Id == delete.Id || turn.Id == destinationDelete.Id) &&
                turn.BlockingTransfer == copy.Id) == 2)
                break;
            await operations.WaitForQueueChangeAsync(snapshot.Sequence, deadline.Token);
        }
        Check(!File.Exists(Path.Join(from, "ready.bin")) && !Directory.Exists(independent.FullName) &&
              File.Exists(Path.Join(from, "copied.bin")) && File.Exists(Path.Join(from, "conflict.bin")) && !File.Exists(Path.Join(to, "ready.bin")) &&
              File.Exists(Path.Join(to, "copied.bin")), "Queue did not remove only the ready entries while Copy was waiting.");

        var changed = Path.Join(to, "changed.bin");
        File.Move(changed, Path.Join(root.FullName, "original.bin"));
        File.WriteAllBytes(changed, [8]);

        Check(copy.Answer(waiting.Questions.Keys.Single(), TransferDecision.Skip), "Could not answer the waiting copy.");
        var report = await delete.Completion.WaitAsync(deadline.Token);
        Check(report is { Items: 5, Stopped: false, Issues: [{ Path: var keptPath, Outcome: DeleteOutcome.KeptForTransfer }] } &&
              keptPath == Path.Join(from, "conflict.bin") &&
              !File.Exists(Path.Join(from, "copied.bin")) && File.Exists(Path.Join(from, "conflict.bin")),
            "Queue did not release the copied source and preserve the skipped source.");
        Check(await destinationDelete.Completion.WaitAsync(deadline.Token) is
                  { Items: 2, Stopped: false, Issues: [{ Path: var changedPath, Outcome: DeleteOutcome.Changed }] } && changedPath == changed &&
              !File.Exists(Path.Join(to, "copied.bin")) && File.ReadAllBytes(changed) is [8],
            "Queue did not release the identified destination or removed an unrelated replacement.");
        var soFar = (await operations.ReadInterruptedOperationsAsync(deadline.Token)).Operations;
        Check(soFar is [{ Kind: FileOperationKind.Delete } remaining] && remaining.Source == to,
            "A completed Queue left a record for an intentionally preserved source.");
        Check(await operations.DismissOperationAsync(soFar[0].Id, deadline.Token) == InterruptedDismissal.Dismissed,
            "Could not dismiss the completed Delete with an unrelated replacement.");

        var conflict = selected.Single(static entry => entry.Name == "conflict.bin");
        // A Copy is saved at Exit only after it has changed a file, so this one creates fresh.bin before Exit.
        File.WriteAllBytes(Path.Join(from, "fresh.bin"), [9]);
        var fresh = new FolderEntry("fresh.bin", FileAttributes.Normal, null, null);
        var second = operations.StartCopy(new(from, to, [fresh, conflict], ExistingFiles.Ask), deadline.Token);
        await WaitForTransferAsync(second, static progress => progress is { Questions.Count: 1, Counts.Completed: 1 }, deadline.Token);
        var assigned = await operations.ReviewDeleteAsync(listing.Reference, [conflict], deadline.Token);
        var pending = operations.QueueDelete(assigned, deadline.Token);
        var existing = destination.ReadPage(0, FolderListing.PageLimit).Rows.ToArray()
            .Single(static row => row.Entry.Name == "conflict.bin").Entry;
        var targetReview = await operations.ReviewDeleteAsync(destination.Reference, [existing], deadline.Token);
        var pendingTarget = operations.QueueDelete(targetReview, deadline.Token);
        while (true)
        {
            var snapshot = operations.ReadQueue();
            if (snapshot.Turns.Count(turn => (turn.Id == pending.Id || turn.Id == pendingTarget.Id) &&
                turn.BlockingTransfer == second.Id) == 2)
                break;
            await operations.WaitForQueueChangeAsync(snapshot.Sequence, deadline.Token);
        }
        await Task.WhenAll(pending.StopAsync(), pendingTarget.StopAsync());
        Check((await pending.Completion.WaitAsync(deadline.Token)).Stopped &&
              (await pendingTarget.Completion.WaitAsync(deadline.Token)).Stopped, "A held Delete did not stop.");
        Check(await operations.ShutdownAsync().WaitAsync(deadline.Token), "Queued recovery work did not leave on Exit.");
        var records = new OperationRecovery(storage);
        var saved = records.Read(deadline.Token).Operations;
        var savedCopy = saved.Single(static entry => entry.Kind == FileOperationKind.Copy);
        var savedDelete = saved.Single(entry => entry.Kind == FileOperationKind.Delete && entry.Source == from);
        var savedTarget = saved.Single(entry => entry.Kind == FileOperationKind.Delete && entry.Source == to);
        Check(records.Claim(savedDelete.Id, FileOperationKind.Delete, deadline.Token, out var claimed) is null,
            "Could not claim the saved queued Delete.");
        using (claimed)
            Check(claimed?.Intent is OperationRecovery.Saved.Delete { Holds: { } holds } &&
                  holds[0] is [{ Access: OperationRecovery.TransferAccess.Read } dependency] && dependency.Transfer == savedCopy.Id,
                "Queue did not save the ID of the Copy that held its source.");

        operations = (await FileOperations.OpenAsync(storage, cancellationToken: deadline.Token)).Operations;
        var restored = operations.ContinueDelete(savedDelete, deadline.Token);
        var restoredTarget = operations.ContinueDelete(savedTarget, deadline.Token);
        while (true)
        {
            var snapshot = operations.ReadQueue();
            if (snapshot.Turns.Count(turn => (turn.Id == restored.Id || turn.Id == restoredTarget.Id) &&
                turn.BlockingRecovery == savedCopy.Id) == 2)
                break;
            await operations.WaitForQueueChangeAsync(snapshot.Sequence, deadline.Token);
        }
        Check(File.Exists(Path.Join(from, conflict.Name)) && File.Exists(Path.Join(to, existing.Name)),
            "Continue removed a held file before its Copy decision.");
        var resumed = operations.ContinueTransfer(savedCopy, deadline.Token);
        var questions = await WaitForTransferAsync(resumed, static progress => progress.Questions.Count == 1, deadline.Token);
        Check(resumed.Answer(questions.Questions.Keys.Single(), TransferDecision.Replace), "Could not resolve the resumed conflict.");
        Check(await restored.Completion.WaitAsync(deadline.Token) is { Items: 1, Issues.Count: 0, Stopped: false } &&
              !File.Exists(Path.Join(from, conflict.Name)),
            "Continue did not release the verified source after the resumed Copy ran.");
        Check(await resumed.Completion.WaitAsync(deadline.Token) is { Details: [_, _] details, Replacements.Count: 1 } &&
              details.Count(static item => item is TransferItem.Edit { Outcome: EntryEditOutcome.Applied }) == 1 &&
              details.Count(static item => item is TransferItem.Kept { AlreadyCurrent: true }) == 1,
            "The resumed Copy did not report the identity of its replacement.");
        Check(await restoredTarget.Completion.WaitAsync(deadline.Token) is { Items: 1, Issues.Count: 0, Stopped: false } &&
              !File.Exists(Path.Join(to, existing.Name)), "Continue did not release the held destination after Copy ran.");
    }
    finally
    {
        if (operations is not null)
            await operations.ShutdownAsync();
        root.Delete(recursive: true);
    }
}

static async Task CheckLiveTransferRecoveryAsync()
{
    var root = Directory.CreateTempSubdirectory("pSyCo-LiveTransferRecovery-");
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
    FileOperations? operations = null;
    try
    {
        var from = root.CreateSubdirectory("source").FullName;
        var to = root.CreateSubdirectory("destination").FullName;
        var storage = Path.Join(root.FullName, "recovery");
        var output = Path.Join(to, "conflict.bin");
        File.WriteAllBytes(Path.Join(from, "conflict.bin"), [1, 2]);
        File.WriteAllBytes(output, [3]);
        var folders = new Folders(index: null);
        await using var source = await folders.RefreshAsync(from, deadline.Token);
        await using var target = await folders.RefreshAsync(to, deadline.Token);
        var selected = source.ReadPage(0, 1).Rows.ToArray().Single().Entry;
        var destination = target.ReadPage(0, 1).Rows.ToArray().Single().Entry;
        Check(selected.Identity.HasValue && destination.Identity.HasValue, "The fixture did not identify both files.");

        var session = operations = (await FileOperations.OpenAsync(storage, cancellationToken: deadline.Token)).Operations;
        var copy = session.StartCopy(new(from, to, [selected], ExistingFiles.Ask), deadline.Token);
        var waiting = await WaitForTransferAsync(copy, static progress => progress.Questions.Count == 1, deadline.Token);
        var review = await session.ReviewDeleteAsync(target.Reference, [destination], deadline.Token);
        var original = session.QueueDelete(review, deadline.Token);
        await WaitForHoldAsync(original, turn => turn.BlockingTransfer == copy.Id);
        var exit = session.ReadExit();
        Check(exit.Length == 2 &&
            exit.Single(item => item.Id == copy.Id) is { Kind: FileOperationKind.Copy, HasRecoveryRecord: false } &&
            exit.Single(item => item.Id == original.Id) is { Kind: FileOperationKind.Delete, HasRecoveryRecord: true },
            "Exit classified a recorded held Delete and an untouched Copy by their waiting states.");
        await original.StopAsync();
        Check((await original.Completion.WaitAsync(deadline.Token)).Stopped, "Could not stop the waiting Delete.");
        var records = (await session.ReadInterruptedOperationsAsync(deadline.Token)).Operations;
        Check(records is [{ Kind: FileOperationKind.Delete }], "The waiting Copy wrote a recovery record before its first edit.");

        var resumed = session.ContinueDelete(records.Single(), deadline.Token);
        await WaitForHoldAsync(resumed, static turn => turn.BlockingRecovery.HasValue);
        Check(session.ReadExit().Single(item => item.Id == resumed.Id) is { HasRecoveryRecord: true },
            "Exit treated a continued Delete as if it had no saved record until its next edit.");
        Check(File.ReadAllBytes(output) is [3] && copy.Answer(waiting.Questions.Keys.Single(), TransferDecision.Replace),
            "Continue released the destination before the live Copy finished.");
        Check(await resumed.Completion.WaitAsync(deadline.Token) is { Items: 1, Issues.Count: 0, Stopped: false } &&
              (await copy.Completion.WaitAsync(deadline.Token)).Counts.Completed == 1 && !File.Exists(output),
            "The live Copy failed to release its verified replacement to the continued Delete.");

        async Task WaitForHoldAsync(Operation<DeleteProgress, DeleteReport> operation, Func<OperationTurn, bool> held)
        {
            while (true)
            {
                var queue = session.ReadQueue();
                if (queue.Turns.Any(turn => turn.Id == operation.Id && held(turn)))
                    return;
                Check(!operation.Completion.IsCompleted, "Delete ended instead of waiting for the Copy.");
                await Task.WhenAny(session.WaitForQueueChangeAsync(queue.Sequence, deadline.Token), operation.Completion);
                deadline.Token.ThrowIfCancellationRequested();
            }
        }
    }
    finally
    {
        if (operations is not null)
            await operations.ShutdownAsync();
        root.Delete(recursive: true);
    }
}

static async Task CheckInterruptedTransferDeleteAsync()
{
    var root = Directory.CreateTempSubdirectory("pSyCo-InterruptedTransferDelete-");
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
    FileOperations? original = null;
    FileOperations? restarted = null;
    try
    {
        var from = root.CreateSubdirectory("source").FullName;
        var to = root.CreateSubdirectory("destination").FullName;
        var storage = Path.Join(root.FullName, "recovery");
        File.WriteAllBytes(Path.Join(from, "a.bin"), [1]);
        File.WriteAllBytes(Path.Join(from, "b.bin"), [2]);
        File.WriteAllBytes(Path.Join(from, "other.bin"), [3]);
        File.WriteAllBytes(Path.Join(to, "a.bin"), [4]);
        File.WriteAllBytes(Path.Join(to, "b.bin"), [5]);
        await using var listing = await new Folders(index: null).RefreshAsync(from, deadline.Token);
        var rows = listing.ReadPage(0, FolderListing.PageLimit).Rows.ToArray().Select(static row => row.Entry).ToImmutableArray();
        var shared = rows.Where(static row => row.Name != "other.bin").ToImmutableArray();
        Check(rows.Length == 3 && rows.All(static row => row.Identity.HasValue), "The fixture did not capture listing identities.");

        original = (await FileOperations.OpenAsync(storage, cancellationToken: deadline.Token)).Operations;
        var savedMove = await InterruptMoveAsync(original, "first.bin");
        restarted = (await FileOperations.OpenAsync(storage, cancellationToken: deadline.Token)).Operations;

        var copyFrom = root.CreateSubdirectory("copy-source").FullName;
        var copyTo = root.CreateSubdirectory("copy-destination").FullName;
        File.WriteAllBytes(Path.Join(copyFrom, "unrelated.bin"), [6]);
        var copy = restarted.StartCopy(new(copyFrom, copyTo,
            [new FolderEntry("unrelated.bin", FileAttributes.Normal, null, null)], ExistingFiles.Ask), deadline.Token);
        Check(await copy.Completion.WaitAsync(deadline.Token) is { Stopped: false, Counts.Completed: 1 } &&
              File.Exists(Path.Join(copyTo, "unrelated.bin")), "An interrupted Move kept an unrelated Copy from running.");

        var review = await restarted.ReviewDeleteAsync(listing.Reference, rows, deadline.Token);
        Check(review is { SelectedEntries: 2, CanQueue: true, Transfers: [{ Transfer: null, Kind: FileOperationKind.Move, SelectedEntries: 2 } overlap] } &&
              overlap.Interrupted == savedMove.Id && overlap.Destination == to,
            "Delete review did not name the interrupted Move that has not moved the selected entries yet.");
        var queued = restarted.QueueDelete(review, deadline.Token);
        while (true)
        {
            var snapshot = restarted.ReadQueue();
            if (snapshot.Turns.Any(turn => turn.Id == queued.Id && turn.BlockingRecovery == savedMove.Id))
                break;
            Check(!queued.Completion.IsCompleted, "The queued Delete ended instead of waiting for the interrupted Move.");
            await Task.WhenAny(restarted.WaitForQueueChangeAsync(snapshot.Sequence, deadline.Token), queued.Completion);
            deadline.Token.ThrowIfCancellationRequested();
        }
        Check(!File.Exists(Path.Join(from, "other.bin")) && File.Exists(Path.Join(from, "a.bin")) && File.Exists(Path.Join(from, "b.bin")),
            "The queued Delete did not remove the other entry at once, or removed an entry the interrupted Move still holds.");
        Check(await restarted.DismissOperationAsync(savedMove.Id, deadline.Token) == InterruptedDismissal.Dismissed,
            "Could not dismiss the interrupted Move.");
        // The dismissed Move never read a.bin or b.bin, so the Delete keeps them, as for a transfer that stopped first.
        Check(await queued.Completion.WaitAsync(deadline.Token) is { Stopped: false, Items: 1, Issues: [_, _] issues } &&
              issues.All(static issue => issue.Outcome is DeleteOutcome.KeptForTransfer) &&
              File.Exists(Path.Join(from, "a.bin")) && File.Exists(Path.Join(from, "b.bin")),
            "The queued Delete kept waiting after Dismiss, or removed entries the dismissed Move never read.");

        var secondMove = await InterruptMoveAsync(original, "second.bin");
        Check(await restarted.ReviewDeleteAsync(listing.Reference, shared, deadline.Token) is
                  { SelectedEntries: 2, Transfers: [{ Interrupted: var named }] } && named == secondMove.Id,
            "Delete review did not name the second interrupted Move.");
        Check(await restarted.StartDelete(listing.Reference, shared, deadline.Token).Completion.WaitAsync(deadline.Token) is
                  { Stopped: false, Items: 2, Issues.Count: 0 } &&
              !File.Exists(Path.Join(from, "a.bin")) && !File.Exists(Path.Join(from, "b.bin")),
            "Delete now waited for the interrupted Move or kept its entries.");

        // The Move moves its first entry, which saves its record, and asks about a.bin and b.bin, which the destination holds.
        async Task<InterruptedOperation> InterruptMoveAsync(FileOperations session, string first)
        {
            File.WriteAllBytes(Path.Join(from, first), [7]);
            var move = session.StartMove(new(from, to, shared.Add(new FolderEntry(first, FileAttributes.Normal, null, null)),
                ExistingFiles.Ask), deadline.Token);
            await WaitForTransferAsync(move, static progress => progress is { Counts.Completed: 1, Questions.Count: 2 }, deadline.Token);
            await move.StopAsync();
            Check((await move.Completion.WaitAsync(deadline.Token)).Stopped && !File.Exists(Path.Join(from, first)),
                "The Move did not move its first entry before it stopped.");
            return (await session.ReadInterruptedOperationsAsync(deadline.Token)).Operations
                .Single(static record => record.Kind == FileOperationKind.Move);
        }
    }
    finally
    {
        if (restarted is not null)
            await restarted.ShutdownAsync();
        if (original is not null)
            await original.ShutdownAsync();
        root.Delete(recursive: true);
    }
}

static async Task CheckNestedReviewedDeleteAsync()
{
    var root = Directory.CreateTempSubdirectory("pSyCo-NestedReviewedDelete-");
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
    FileOperations? operations = null;
    try
    {
        var from = root.CreateSubdirectory("source");
        var to = root.CreateSubdirectory("destination").FullName;
        var storage = Path.Join(root.FullName, "recovery");
        var held = Path.Join(from.FullName, "held.bin");
        var ready = Path.Join(from.FullName, "ready.bin");
        File.WriteAllBytes(held, [1, 2]);
        File.WriteAllBytes(ready, [3]);
        // A Copy is saved at Exit only after it has changed a file, so the Copy creates fresh.bin before Exit.
        File.WriteAllBytes(Path.Join(from.FullName, "fresh.bin"), [5]);
        File.WriteAllBytes(Path.Join(to, "held.bin"), [4]);
        var folders = new Folders(index: null);
        await using var source = await folders.RefreshAsync(from.FullName, deadline.Token);
        await using var ancestor = await folders.RefreshAsync(root.FullName, deadline.Token);
        var rows = source.ReadPage(0, FolderListing.PageLimit).Rows.ToArray();
        var file = rows.Single(row => row.Entry.Name == "held.bin").Entry;
        var fresh = rows.Single(row => row.Entry.Name == "fresh.bin").Entry;
        var folder = ancestor.ReadPage(0, FolderListing.PageLimit).Rows.ToArray().Single(row => row.Entry.Name == from.Name).Entry;
        operations = (await FileOperations.OpenAsync(storage, cancellationToken: deadline.Token)).Operations;
        var copy = operations.StartCopy(new(from.FullName, to, [fresh, file], ExistingFiles.Ask), deadline.Token);
        await WaitForTransferAsync(copy, static progress => progress is { Questions.Count: 1, Counts.Completed: 1 }, deadline.Token);
        var review = await operations.ReviewDeleteAsync(ancestor.Reference, [folder], deadline.Token);
        Check(review is { SelectedEntries: 1, Reviewed: not null }, "Queue did not accept the folder with a held child.");
        var remove = operations.QueueDelete(review, deadline.Token);
        await WaitForDeleteAsync(operations, remove.Id, turn => turn.BlockingTransfer == copy.Id);
        Check(!File.Exists(ready) && File.Exists(held), "Queue blocked a ready child or removed a held child early.");

        Check(await operations.ShutdownAsync().WaitAsync(deadline.Token), "Exit did not settle the nested Delete.");
        var session = await FileOperations.OpenAsync(storage, cancellationToken: deadline.Token);
        operations = session.Operations;
        var savedCopy = session.Interrupted.Operations.Single(static item => item.Kind == FileOperationKind.Copy);
        var savedDelete = session.Interrupted.Operations.Single(static item => item.Kind == FileOperationKind.Delete);
        var continued = operations.ContinueDelete(savedDelete, deadline.Token);
        await WaitForDeleteAsync(operations, continued.Id, turn => turn.BlockingRecovery == savedCopy.Id);
        Check(File.Exists(held), "Continue removed a held child before its Copy decision.");

        var resumed = operations.ContinueTransfer(savedCopy, deadline.Token);
        var waiting = await WaitForTransferAsync(resumed, static progress => progress.Questions.Count == 1, deadline.Token);
        Check(resumed.Answer(waiting.Questions.Keys.Single(), TransferDecision.KeepBoth), "Could not resolve the resumed conflict.");
        // The resumed Copy reports fresh.bin as already current, which does not prove a read, so the Delete keeps it.
        var copied = await resumed.Completion.WaitAsync(deadline.Token);
        var removed = await continued.Completion.WaitAsync(deadline.Token);
        Check(removed is { Stopped: false, Items: 1, Issues: [{ Outcome: DeleteOutcome.KeptForTransfer } kept] } &&
              kept.Path == Path.Join(from.FullName, "fresh.bin") && !File.Exists(held) &&
              File.ReadAllBytes(Path.Join(to, "held (2).bin")) is [1, 2],
            "Continue did not remove the copied child, or removed a source the resumed Copy did not read. " +
            $"The Copy: {string.Join("; ", copied.Details)}. The Delete: {removed.Items} items, {removed.Failure}, " +
            string.Join("; ", removed.Issues));
    }
    finally
    {
        if (operations is not null)
            await operations.ShutdownAsync();
        root.Delete(recursive: true);
    }

    async Task WaitForDeleteAsync(FileOperations session, OperationId id, Func<OperationTurn, bool> waiting)
    {
        while (true)
        {
            var snapshot = session.ReadQueue();
            if (snapshot.Turns.Any(turn => turn.Id == id && waiting(turn)))
                return;
            await session.WaitForQueueChangeAsync(snapshot.Sequence, deadline.Token);
        }
    }
}

static async Task CheckHeldDeleteAsync()
{
    var folder = Directory.CreateTempSubdirectory("pSyCo-HeldDelete-");
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
    try
    {
        using var parent = ((EntryOpen.Opened)EntryHandle.OpenParent(folder.FullName)).Entry;
        var volume = parent.ReadVolumeGuid() ?? throw new InvalidOperationException("Could not identify the fixture volume.");
        using var ready = CreateRoot(parent, folder.FullName, "ready.bin");
        using var first = CreateRoot(parent, folder.FullName, "first.bin");
        using var both = CreateRoot(parent, folder.FullName, "both.bin");
        using var kept = CreateRoot(parent, folder.FullName, "kept.bin");
        using var replaced = CreateRoot(parent, folder.FullName, "replaced.bin");
        var nested = folder.CreateSubdirectory("nested");
        var nestedReady = Path.Join(nested.FullName, "ready.bin");
        File.WriteAllBytes(nestedReady, [1]);
        DeleteRoot nestedRoot;
        DeleteRoot nestedFirst;
        DeleteRoot nestedSecond;
        using (var nestedHandle = ((EntryOpen.Opened)parent.OpenChild(nested.Name, EntryAccess.Traverse)).Entry)
        {
            Check(nestedHandle.ReadIdentity(out var identity) == 0, "Could not capture the held folder identity.");
            nestedRoot = new(new(nested.Name, FileAttributes.Directory, null, null, new FileIdentity(volume, identity.FileId)), identity);
            nestedFirst = CreateRoot(nestedHandle, nested.FullName, "first.bin");
            nestedSecond = CreateRoot(nestedHandle, nested.FullName, "second.bin");
        }
        var firstFinished = new TaskCompletionSource<TransferReport>(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondFinished = new TaskCompletionSource<TransferReport>(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstId = OperationId.Create();
        var firstRead = new TransferDependency.Read(new(firstId), firstFinished.Task, new(folder.FullName, [first.Row, both.Row]));
        var firstWrite = new TransferDependency.Write(new(firstId), firstFinished.Task, nestedRoot.Identity!.Value.FileId);
        var secondId = OperationId.Create();
        var secondRead = new TransferDependency.Read(new(secondId), secondFinished.Task,
            new(folder.FullName, [kept.Row, replaced.Row with { Identity = ready.Row.Identity }]));
        var secondWrite = new TransferDependency.Write(new(secondId), secondFinished.Task, nestedRoot.Identity!.Value.FileId);
        var plan = new DeleteWork([ready],
        [
            new([first], [firstRead]),
            new([both], [firstRead, secondWrite]),
            new([kept, replaced], [secondRead]),
            new([nestedFirst], [firstWrite]) { Parent = nestedRoot },
            new([nestedSecond], [secondWrite]) { Parent = nestedRoot }
        ]);

        var queue = new OperationQueue();
        var operation = new Operation<DeleteProgress, DeleteReport>((delete, token) =>
        {
            var id = queue.Enqueue(OperationLane.Deletes, [new DeviceId("test disk")], delete.Id);
            return queue.RunAsync(id, (work, stop) => new DeleteWalk(workers: 2, operation: work, volumeGuid: volume)
                .RemoveAsync(parent, plan, delete, stop), token);
        }, deadline.Token);
        try
        {
            while (true)
            {
                var snapshot = queue.Snapshot();
                if (snapshot.Turns is [{ Mode: TurnMode.WaitingForTransfer, Grant: null }])
                    break;
                await queue.WaitForChangeAsync(snapshot.Sequence, deadline.Token);
            }
            Check(!Exists(ready) && !File.Exists(nestedReady) && Exists(first) && Exists(both) && Exists(kept),
                "A held entry prevented immediate work or was removed before its transfer settled.");

            firstFinished.SetResult(new([Copied(first), Copied(both)], Stopped: true));
            while (true)
            {
                var snapshot = queue.Snapshot();
                if (snapshot.Turns is [{ Mode: TurnMode.WaitingForTransfer, BlockingTransfer: var blocker }] &&
                    blocker == secondId && operation.ReadProgress().Progress.Items == 4)
                    break;
                await queue.WaitForChangeAsync(snapshot.Sequence, deadline.Token);
            }
            Check(!operation.Completion.IsCompleted && !Exists(first) && Exists(both) && Exists(kept) &&
                  !File.Exists(Path.Join(nested.FullName, nestedFirst.Row.Name)) && File.Exists(Path.Join(nested.FullName, nestedSecond.Row.Name)),
                "A ready group waited for another group or a shared entry was removed after only one transfer.");

            secondFinished.SetResult(new([new TransferItem.Kept(PathFor(kept), AlreadyCurrent: true), Copied(replaced)], Stopped: true));
            var report = await operation.Completion.WaitAsync(deadline.Token);
            Check(report is { Stopped: false, Items: 7, Bytes: 6,
                  Issues: [{ Path: "kept.bin", Outcome: DeleteOutcome.KeptForTransfer },
                           { Path: "replaced.bin", Outcome: DeleteOutcome.KeptForTransfer }] } &&
                  !Exists(both) && Exists(kept) && Exists(replaced) && !Directory.Exists(nested.FullName),
                "Delete did not preserve unverified sources or release the held destination after Stop.");
        }
        finally
        {
            await operation.StopAsync();
            await operation.Completion.WaitAsync(TimeSpan.FromSeconds(10));
        }

        DeleteRoot CreateRoot(EntryHandle location, string directory, string name)
        {
            File.WriteAllBytes(Path.Join(directory, name), [1]);
            using var file = ((EntryOpen.Opened)location.OpenChild(name, EntryAccess.Inspect)).Entry;
            Check(file.ReadIdentity(out var identity) == 0, "The fixture could not identify a selected entry.");
            return new DeleteRoot(new FolderEntry(name, FileAttributes.Normal, 1, null, new FileIdentity(volume, identity.FileId)), identity);
        }

        string PathFor(DeleteRoot root) => Path.Join(folder.FullName, root.Row.Name);
        bool Exists(DeleteRoot root) => File.Exists(PathFor(root));
        TransferItem Copied(DeleteRoot root) => new TransferItem.Edit(PathFor(root), new EntryEditOutcome.Applied(PathFor(root) + ".copy"));
    }
    finally
    {
        folder.Delete(recursive: true);
    }
}

static void CheckFlushedCopy()
{
    var root = Directory.CreateTempSubdirectory("pSyCo-FlushedCopy-");
    try
    {
        var target = root.CreateSubdirectory("target");
        var from = Path.Join(root.FullName, "source.bin");
        var other = Path.Join(root.FullName, "other.bin");
        byte[] bytes = [23, 42, 0, 254];
        File.WriteAllBytes(from, bytes);
        File.WriteAllText(other, "different file");
        using var source = ((EntryOpen.Opened)EntryHandle.OpenParent(root.FullName)).Entry;
        using var held = ((EntryOpen.Opened)source.OpenChild("source.bin", EntryAccess.Inspect)).Entry;
        using var destination = ((EntryOpen.Opened)EntryHandle.OpenParent(target.FullName)).Entry;
        Check(held.ReadIdentity(out var identity) == 0, "The flushed-copy fixture could not identify its source.");

        var request = new CopyDestination("copy.bin", destination);
        var plan = new CopyPlan(CopyMode.Buffered, FlushWrites: true);
        var samples = new List<CopyBytes>();
        var activity = new CopyActivity(CancellationToken.None, samples.Add);
        using var copied = FileCopy.CreateVerified(new(from, identity), request, plan, activity) as FileCopyOutcome.Verified
            ?? throw new InvalidOperationException("The native copy did not report flushed data at the destination.");
        Check(samples is [{ Written: 0, Total: 4, Reused: 0 }, .., { Written: 4, Total: 4, Reused: 0 }],
            "Native copy did not report whole-file size at stream start and the cumulative bytes it actually wrote.");
        var to = Path.Join(target.FullName, request.Name);
        Check(File.ReadAllBytes(to).SequenceEqual(bytes), "The written bytes do not match the source.");
        using (var output = ((EntryOpen.Opened)destination.OpenChild(request.Name, EntryAccess.Inspect)).Entry)
            Check(output.ReadIdentity(out var actual) == 0 && copied.Identity == actual,
                "The flushed result identifies a different file from the named output.");

        const string wrong = "wrong.bin";
        Check(FileCopy.CreateVerified(new(other, identity), new(wrong, destination), plan)
              is FileCopyOutcome.SourceChanged && !File.Exists(Path.Join(target.FullName, wrong)) &&
              File.ReadAllBytes(from).SequenceEqual(bytes) && File.ReadAllText(other) == "different file",
            "A copy from a different source was accepted or left a partial output.");
        Check(FileCopy.CreateVerified(new(from, identity), request, plan) is FileCopyOutcome.NameInUse &&
              File.ReadAllBytes(to).SequenceEqual(bytes), "A flushed copy replaced an existing output.");

        const string empty = "empty.bin";
        var emptyPath = Path.Join(root.FullName, empty);
        File.WriteAllBytes(emptyPath, []);
        using var emptySource = ((EntryOpen.Opened)source.OpenChild(empty, EntryAccess.Inspect)).Entry;
        Check(emptySource.ReadIdentity(out var emptyId) == 0, "The fixture did not identify the empty source.");
        using var copiedEmpty = FileCopy.CreateVerified(new(emptyPath, emptyId), new(empty, destination), plan)
            as FileCopyOutcome.Verified;
        Check(copiedEmpty is not null && new FileInfo(Path.Join(target.FullName, empty)).Length == 0,
            "An empty file did not receive a flushed result.");
    }
    finally
    {
        root.Delete(recursive: true);
    }
}

static void CheckCopyInterruption()
{
    var root = Directory.CreateTempSubdirectory("pSyCo-CopyInterruption-");
    try
    {
        var path = Path.Join(root.FullName, "source.bin");
        var bytes = new byte[4 * 1024 * 1024];
        bytes.AsSpan().Fill(42);
        File.WriteAllBytes(path, bytes);
        using var parent = ((EntryOpen.Opened)EntryHandle.OpenParent(root.FullName)).Entry;
        using var source = ((EntryOpen.Opened)parent.OpenChild("source.bin", EntryAccess.Inspect)).Entry;
        Check(source.ReadIdentity(out var identity) == 0, "Could not identify the transfer source.");

        CheckInterruption("stopped.bin", exiting: false);
        CheckInterruption("interrupted.bin", exiting: true);

        void CheckInterruption(string name, bool exiting)
        {
            using var stop = new CancellationTokenSource();
            using var closing = new CancellationTokenSource();
            var activity = new CopyActivity(stop.Token, transferred =>
            {
                if (transferred.Written == 0)
                    return;
                if (exiting)
                    closing.Cancel();
                stop.Cancel();
            }, Closing: closing.Token);
            try
            {
                var result = FileCopy.CreateVerified(new(path, identity), new(name, parent), new(CopyMode.Buffered), activity);
                using var completed = result as FileCopyOutcome.Verified;
                Check(exiting && result is FileCopyOutcome.Interrupted, "Exit did not return an interrupted output identity.");
                using var output = ((EntryOpen.Opened)parent.OpenChild(name, EntryAccess.Inspect)).Entry;
                Check(output.ReadIdentity(out var saved) == 0 && ((FileCopyOutcome.Interrupted)result).Output == saved &&
                    File.ReadAllBytes(path).SequenceEqual(bytes), "Exit returned a different identity or changed the source.");
            }
            catch (OperationCanceledException error) when (!exiting && error.CancellationToken == stop.Token)
            {
                Check(!File.Exists(Path.Join(root.FullName, name)) && File.ReadAllBytes(path).SequenceEqual(bytes),
                    "Stop kept its unfinished output or changed the source.");
            }
        }
    }
    finally
    {
        root.Delete(recursive: true);
    }
}

static async Task CheckMoveAdmissionAsync()
{
    if (Environment.GetEnvironmentVariable("SYNAPSECOMMANDER_TEST_SECOND_VOLUME") is not { Length: > 0 } second)
        return;
    if (!Path.IsPathFullyQualified(second) || !Directory.Exists(second))
        throw new InvalidOperationException("The second test volume must name an existing absolute folder.");

    var source = Directory.CreateTempSubdirectory("pSyCo-MoveAdmission-");
    var destination = Path.Join(second, source.Name);
    try
    {
        Directory.CreateDirectory(destination);
        using var from = ((EntryOpen.Opened)EntryHandle.OpenParent(source.FullName)).Entry;
        using var to = ((EntryOpen.Opened)EntryHandle.OpenParent(destination)).Entry;
        Check(from.ReadIdentity(out var sourceId) == 0 && to.ReadIdentity(out var targetId) == 0 &&
              sourceId.Volume != targetId.Volume, "The Move admission check needs two volumes.");

        var targetVolume = OperationVolume.Read(to) ?? throw new InvalidOperationException("Could not identify the test volume.");
        var queue = new OperationQueue();
        var occupying = queue.Enqueue(OperationLane.Transfers, targetVolume.Devices);
        var grant = queue.Observe(occupying)?.Status.Grant ?? throw new InvalidOperationException("Transfer slot was unavailable.");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        const string name = "queued.txt";
        var selection = new TransferSelection(source.FullName, destination, TransferEntries(name), ExistingFiles.UpdateChanged);
        var fromPath = Path.Join(source.FullName, name);
        var toPath = Path.Join(destination, name);
        await File.WriteAllTextAsync(fromPath, "queued", deadline.Token);

        var operations = new FileOperations(queue, deleteWorkers: 1);
        var waiting = operations.StartMove(selection, deadline.Token).Completion;
        while (true)
        {
            var snapshot = queue.Snapshot();
            if (snapshot.Turns.Any(turn => turn.Turn != occupying && turn is { Lane: OperationLane.Transfers, Mode: TurnMode.Waiting }))
                break;
            await queue.WaitForChangeAsync(snapshot.Sequence, deadline.Token);
        }
        Check(!waiting.IsCompleted && File.Exists(fromPath) && !File.Exists(toPath),
            "A cross-volume Move ran before it had a slot on the destination device.");
        Check(queue.Report(grant, WorkerUpdate.Finished), "Could not release the occupying transfer slot.");
        Check(await waiting.WaitAsync(deadline.Token) is
              { Stopped: false, Details: [TransferItem.Edit { Outcome: EntryEditOutcome.Applied }] } &&
              !File.Exists(fromPath) && await File.ReadAllTextAsync(toPath, deadline.Token) == "queued",
            "The queued Move did not commit after the destination slot opened.");

        var tree = source.CreateSubdirectory("tree");
        tree.CreateSubdirectory("empty");
        await File.WriteAllTextAsync(Path.Join(tree.FullName, "nested.txt"), "tree data", deadline.Token);
        var movedTree = await operations.StartMove(selection with { Sources = [selection.Sources[0] with { Entries = TransferEntries("tree") }] },
            deadline.Token).Completion.WaitAsync(deadline.Token);
        Check(movedTree.Details.Any(item => item is TransferItem.Folder { Completed: true, SourceRemoved: true } &&
                                        item.Source == tree.FullName) && !Directory.Exists(tree.FullName) &&
              Directory.Exists(Path.Join(destination, "tree", "empty")) &&
              await File.ReadAllTextAsync(Path.Join(destination, "tree", "nested.txt"), deadline.Token) == "tree data",
            "A cross-volume Move did not create and finish the folder tree.");
    }
    finally
    {
        source.Delete(recursive: true);
        if (Directory.Exists(destination))
            Directory.Delete(destination, recursive: true);
    }
}

static void CheckMoveCommit()
{
    var root = Directory.CreateTempSubdirectory("pSyCo-MoveCommit-");
    try
    {
        var from = root.CreateSubdirectory("from");
        var to = root.CreateSubdirectory("to");
        using var sourceParent = ((EntryOpen.Opened)EntryHandle.OpenParent(from.FullName)).Entry;
        using var targetParent = ((EntryOpen.Opened)EntryHandle.OpenParent(to.FullName)).Entry;
        var sourceFolder = new EntryEdits.EditParent(from.FullName, sourceParent);
        var targetFolder = new EntryEdits.EditParent(to.FullName, targetParent);

        Check(Commit("complete", (_, _) => { }) is TransferItem.Edit { Outcome: EntryEditOutcome.Applied } &&
              !File.Exists(Path.Join(from.FullName, "complete")) && File.ReadAllText(Path.Join(to.FullName, "complete")) == "data",
            "An unchanged source remained after its flushed output was verified.");

        Check(Commit("changed", (source, _) => File.AppendAllText(source, " changed"))
              is TransferItem.Copied { RemovalFailure: EntryEditOutcome.SourceChanged } &&
              File.ReadAllText(Path.Join(from.FullName, "changed")) == "data changed" &&
              File.ReadAllText(Path.Join(to.FullName, "changed")) == "data",
            "Move removed a changed source after the old bytes were copied.");

        Check(Commit("replacement", (_, target) =>
        {
            File.Move(target, target + ".old");
            File.WriteAllText(target, "new!");
        }) is TransferItem.Edit { Outcome: EntryEditOutcome.UnresolvedPath } &&
            File.ReadAllText(Path.Join(from.FullName, "replacement")) == "data" &&
            File.ReadAllText(Path.Join(to.FullName, "replacement")) == "new!",
            "Move accepted another file at the flushed output's name.");

        TransferItem Commit(string name, Action<string, string> beforeCommit)
        {
            var source = Path.Join(from.FullName, name);
            var target = Path.Join(to.FullName, name);
            File.WriteAllText(source, "data");
            var selected = EntryEdits.CaptureRename(sourceFolder, name, CancellationToken.None);
            var capture = ((RenamePreparation.Ready)selected).Rename;
            try
            {
                Check(capture.ReadTransferEntry(out var entry, out _) == 0, "Could not read the Move source snapshot.");
                using var output = FileCopy.CreateVerified(new(source, capture.Identity), new(name, targetParent),
                    new(CopyMode.Buffered, FlushWrites: true)) as FileCopyOutcome.Verified
                    ?? throw new InvalidOperationException("Could not flush the Move test output.");
                beforeCommit(source, target);
                return FileTransfer.Commit(new(sourceFolder, capture, entry), new(targetFolder, name), output.Identity,
                    new EntryDelete());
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
}

static void CheckEntryDelete()
{
    var root = Directory.CreateTempSubdirectory("pSyCo-Delete-");
    try
    {
        var selected = root.CreateSubdirectory("selected").FullName;
        var relocated = Path.Combine(root.FullName, "relocated");
        var name = "data.txt";
        File.WriteAllText(Path.Combine(selected, name), "selected data");
        using var parent = ((EntryOpen.Opened)EntryHandle.OpenParent(selected)).Entry;
        var delete = new EntryDelete();
        Directory.Move(selected, relocated);
        Directory.CreateDirectory(selected);
        var replacement = Path.Combine(selected, name);
        File.WriteAllText(replacement, "other data");
        var original = Path.Combine(relocated, name);
        File.SetAttributes(original, FileAttributes.ReadOnly);
        Check(delete.Remove(parent, new(name, FileAttributes.ReadOnly, null, null), out _) is DeleteOutcome.Accepted &&
              !File.Exists(original) && File.ReadAllText(replacement) == "other data",
            "A renamed parent redirected deletion to the replacement directory, or the read-only file stayed.");

        File.WriteAllText(original, "second entry");
        var child = new FolderEntry(name, FileAttributes.Normal, null, null);
        using (var reader = File.OpenRead(original))
        {
            var locked = delete.Remove(parent, child, out var busy);
            using var captured = busy;
            Check(locked is DeleteOutcome.Failed { WindowsError: 32 } && captured is not null &&
                  delete.TryRemoveOpened(captured, child.Attributes, out var isBusy) is DeleteOutcome.Failed { WindowsError: 32 } && isBusy,
                "Delete did not hand back a file that another program holds.");
            var start = System.Diagnostics.Stopwatch.GetTimestamp();
            Check(delete.RemoveOpened(captured!, child.Attributes, CancellationToken.None) is DeleteOutcome.Failed { WindowsError: 32 } &&
                  System.Diagnostics.Stopwatch.GetElapsedTime(start) >= TimeSpan.FromMilliseconds(150) &&
                  File.Exists(original), "Delete did not give a sharing violation its retry window.");
        }

        Check(delete.Remove(parent, new(@"..\selected\data.txt", FileAttributes.Normal, null, null), out _) is DeleteOutcome.Failed &&
              File.ReadAllText(replacement) == "other data", "A child name could address an entry outside its parent.");

        using var stop = new CancellationTokenSource();
        stop.Cancel();
        try
        {
            delete.Remove(parent, child, out _, stop.Token);
            throw new InvalidOperationException("Delete started after cancellation was requested.");
        }
        catch (OperationCanceledException error) when (error.CancellationToken == stop.Token)
        {
            Check(File.Exists(original), "Cancellation removed the entry.");
        }

        var link = Path.Combine(relocated, "link");
        try
        {
            Directory.CreateSymbolicLink(link, selected);
            Check(delete.Remove(parent, new("link", FileAttributes.Directory | FileAttributes.ReparsePoint, null, null), out _)
                  is DeleteOutcome.Accepted && !Directory.Exists(link) && File.ReadAllText(replacement) == "other data",
                "Deleting a directory link touched its target or left the link in place.");
        }
        catch (IOException error) when (error.HResult == unchecked((int)0x80070522))
        {
            Console.WriteLine("SKIP: Windows denied permission to create the directory symlink fixture.");
        }
    }
    finally
    {
        root.Delete(recursive: true);
    }

    Console.WriteLine("PASS: handle-relative deletion, read-only entries, held files, and cancellation before dispatch.");
}

static void CheckFileCopy()
{
    var root = Directory.CreateTempSubdirectory("pSyCo-Copy-");
    try
    {
        var target = root.CreateSubdirectory("target");
        var source = Path.Combine(root.FullName, "source.bin");
        byte[] bytes = [1, 2, 3, 0, 255];
        File.WriteAllBytes(source, bytes);
        File.SetLastWriteTimeUtc(source, new DateTime(2025, 1, 1, 15, 0, 0, DateTimeKind.Utc));
        using var stop = new CancellationTokenSource();
        foreach (var mode in new[] { CopyMode.Buffered, CopyMode.Unbuffered })
        {
            var destination = Path.Combine(target.FullName, $"{mode}.bin");
            Check(FileCopy.Create(source, destination, mode, stop.Token) is FileCopyOutcome.Created &&
                  File.ReadAllBytes(destination).SequenceEqual(bytes) &&
                  File.GetLastWriteTimeUtc(destination) == File.GetLastWriteTimeUtc(source),
                $"{mode} copy did not preserve the data and last-write time.");
        }

        var entry = new TransferEntry("late.bin", TransferKind.File, bytes.Length, File.GetLastWriteTimeUtc(source));
        var names = new DestinationNames(ExistingFiles.KeepBoth);
        var create = (Placement.Create)names.Reserve(entry, entry.Name);
        var late = Path.Combine(target.FullName, create.Name);
        File.WriteAllText(late, "arrived after reservation");
        Check(FileCopy.Create(source, late, CopyMode.Buffered) is FileCopyOutcome.NameInUse &&
              File.ReadAllText(late) == "arrived after reservation",
            "A competing file at the final name was overwritten.");

        var canceled = Path.Combine(target.FullName, "canceled.bin");
        stop.Cancel();
        try
        {
            FileCopy.Create(source, canceled, CopyMode.Buffered, stop.Token);
            throw new InvalidOperationException("A copy started after cancellation was requested.");
        }
        catch (OperationCanceledException error) when (error.CancellationToken == stop.Token)
        {
            Check(!File.Exists(canceled) && File.ReadAllBytes(source).SequenceEqual(bytes),
                "A canceled copy touched either path.");
        }

        var missing = Path.Combine(root.FullName, "missing.bin");
        Check(FileCopy.Create(missing, canceled, CopyMode.Buffered) is FileCopyOutcome.Failed && !File.Exists(canceled),
            "A missing source was mistaken for a completed copy.");
    }
    finally
    {
        root.Delete(recursive: true);
    }

    Console.WriteLine("PASS: buffered and unbuffered file copies, exclusive create, and cancellation before dispatch.");
}

static async Task CheckDestinationNamesAsync()
{
    var time = new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
    var source = new TransferEntry("report.tar.gz", TransferKind.File, 12, time);
    var existing = source with { Name = "REPORT.TAR.GZ" };
    var other = existing with { Size = 19, Modified = time.AddSeconds(1) };
    var folder = new TransferEntry("data.v1", TransferKind.Folder, 0, time);
    var link = folder with { Kind = TransferKind.FolderLink };

    var current = new DestinationNames(ExistingFiles.UpdateChanged);
    var readExisting = Probe(existing);
    var readChanged = Probe(other);
    Check(current.Reserve(source, source.Name, read: readExisting) is Placement.Current &&
          current.Reserve(source with { Size = 3 }, source.Name, read: readExisting) is Placement.Numbered { Name: "report.tar (2).gz" },
        "A metadata match must keep the source and hold the name against a second selection.");

    var changed = new DestinationNames(ExistingFiles.UpdateChanged);
    Check(changed.Reserve(source, source.Name, read: readChanged) == new Placement.Replace(other),
        "Update changed should replace a newer destination and preserve its observed spelling.");
    var newer = new DestinationNames(ExistingFiles.UpdateNewer);
    Check(newer.Reserve(source with { Modified = other.Modified }, source.Name, read: readChanged) is Placement.Skip,
        "Update newer should skip a same-time destination whose size differs.");
    newer = new DestinationNames(ExistingFiles.UpdateNewer);
    Check(newer.Reserve(source with { Modified = time.AddMinutes(1) }, source.Name, read: readChanged) == new Placement.Replace(other),
        "Update newer should replace a strictly older destination.");

    var keep = new DestinationNames(ExistingFiles.KeepBoth);
    var readNumbered = Probe(existing, existing with { Name = "REPORT.TAR (2).GZ" });
    Check(keep.Reserve(source, source.Name, read: readNumbered) is Placement.Numbered { Name: "report.tar (3).gz" },
        "Keep both should insert the first free number before the last extension.");
    var continuing = new DestinationNames(ExistingFiles.KeepBoth);
    var readInterrupted = Probe(other, existing with { Name = "REPORT.TAR (2).GZ" });
    Check(continuing.Reserve(source, source.Name, read: readInterrupted, continues: true) is
        Placement.Current { Name: "REPORT.TAR (2).GZ" }, "Continue did not find a numbered output, in its observed spelling, for verification.");
    var beside = new DestinationNames(ExistingFiles.Ask);
    Check(beside.Reserve(source, source.Name, takesNumber: true, read: readInterrupted, continues: true) is
        Placement.Current { Name: "REPORT.TAR (2).GZ" }, "Continue of a copy beside its source did not find the copy it had finished.");
    var skip = new DestinationNames(ExistingFiles.Skip);
    var readFolder = Probe(existing, folder);
    Check(skip.Reserve(source, source.Name, read: readFolder) is Placement.Skip &&
          skip.Reserve(folder, folder.Name, read: readFolder) == new Placement.Merge(folder.Name) &&
          skip.Reserve(folder, folder.Name, takesNumber: true, read: readFolder) is Placement.Numbered { Name: "data.v1 (2)" },
        "Skip must keep files, merge folders and number a folder copied into its own parent.");

    var dotfile = source with { Name = ".gitignore" };
    var mixed = new DestinationNames(ExistingFiles.KeepBoth);
    var readMixed = Probe(link, existing, dotfile);
    Check(mixed.Reserve(folder, link.Name, read: readMixed) == new Placement.TypeMismatch(link.Name) &&
          mixed.Reserve(folder, existing.Name, read: readMixed) == new Placement.TypeMismatch(existing.Name) &&
          mixed.Reserve(dotfile, dotfile.Name, read: readMixed) is Placement.Numbered { Name: ".gitignore (2)" },
        "Keep both must refuse mismatched types and number a dotfile after its whole name.");

    var distinct = new DestinationNames(ExistingFiles.Skip, isCaseSensitive: true);
    Check(distinct.Reserve(existing, existing.Name) == new Placement.Create(existing.Name) &&
          distinct.Reserve(source, source.Name) == new Placement.Create(source.Name) &&
          distinct.Reserve(source, source.Name) is Placement.Skip,
        "A case-sensitive destination must keep distinct spellings and reserve a new name once.");

    var shared = new DestinationNames(ExistingFiles.UpdateChanged);
    var placements = await Task.WhenAll(Enumerable.Range(0, 32).Select(_ =>
        Task.Run(() => shared.Reserve(source, source.Name))));
    var created = placements.OfType<Placement.Create>().Select(placement => placement.Name).ToHashSet();
    Check(created.Count == placements.Length && created.Contains(source.Name) && created.Contains("report.tar (32).gz"),
        "Workers sharing a destination must reserve distinct names without replacing each other's entries.");

    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
    var lookupStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var releaseLookup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var live = new DestinationNames(ExistingFiles.UpdateChanged);
    var blocked = Task.Run(() => live.Reserve(source, source.Name, read: _ =>
    {
        lookupStarted.SetResult();
        releaseLookup.Task.WaitAsync(deadline.Token).GetAwaiter().GetResult();
        return other;
    }));
    try
    {
        await lookupStarted.Task.WaitAsync(deadline.Token);
        var ready = source with { Name = "ready.txt" };
        var placement = await Task.Run(() => live.Reserve(ready, ready.Name, read: _ => null)).WaitAsync(deadline.Token);
        Check(placement == new Placement.Create(ready.Name) && !blocked.IsCompleted,
            "An outstanding destination lookup held the reservation lock for an unrelated file.");
    }
    finally
    {
        releaseLookup.TrySetResult();
    }
    Check(await blocked.WaitAsync(deadline.Token) == new Placement.Replace(other),
        "A late destination lookup lost its placement decision.");

    var claims = new DestinationNames(ExistingFiles.KeepBoth);
    var first = claims.TryClaim(source.Name, source.Kind) ?? throw new InvalidOperationException("Initial claim was refused.");
    Check(claims.TryClaim(existing.Name, existing.Kind) is null, "A concurrent file took an outstanding exclusive claim.");
    Check(claims.Reserve(folder, existing.Name) == new Placement.TypeMismatch(source.Name),
        "A reserved name mismatch lost the spelling of the first claim.");
    claims.ReleaseClaim(first);
    Check(claims.TryClaim(source.Name, source.Kind) is not null, "The failed claim could not be retried.");
    claims.ReleaseClaim(first);
    Check(claims.TryClaim(source.Name, source.Kind) is null, "A stale claim released a later worker's reservation.");

    var contested = new DestinationNames(ExistingFiles.KeepBoth);
    var numbered = contested.Number(source, _ => null);
    var probes = new List<string>();
    var placed = contested.PlaceNumbered(source, numbered, name =>
    {
        probes.Add(name);
        return null;
    }, candidate => new TransferItem.Edit(source.Name, candidate == numbered
        ? new EntryEditOutcome.NameInUse(candidate.Name) : new EntryEditOutcome.Applied(candidate.Name)));
    Check(placed.Outcome is EntryEditOutcome.Applied { Path: "report.tar (3).gz" } &&
          probes.SequenceEqual(["report.tar (3).gz"]) &&
          contested.MatchWrite(numbered.Name, contested.WriteVersion) == WriteMatch.None &&
          contested.MatchWrite("report.tar (3).gz", contested.WriteVersion) == WriteMatch.Unconfirmed,
        "A lost numbered claim was retained in review, or retry probed names it already passed.");

    int attempts = 0;
    var pending = contested.Number(source, _ => null);
    var refused = contested.PlaceNumbered(source, pending, _ => null, candidate =>
    {
        attempts++;
        return new TransferItem.Edit(source.Name, new EntryEditOutcome.NameInUse(candidate.Name));
    });
    Check(attempts == 2 && refused.Outcome is EntryEditOutcome.NameInUse { Path: "report.tar (4).gz" } &&
          contested.MatchWrite(pending.Name, contested.WriteVersion) == WriteMatch.None &&
          contested.MatchWrite("report.tar (4).gz", contested.WriteVersion) == WriteMatch.None,
        "Repeated competing creates stalled later work or left claims in Delete review.");
    var failed = contested.Number(source, _ => null);
    contested.PlaceNumbered(source, failed, _ => null,
        candidate => new TransferItem.Edit(source.Name, new EntryEditOutcome.Refused(candidate.Name, 5)));
    Check(contested.MatchWrite(failed.Name, contested.WriteVersion) == WriteMatch.None,
        "A failed numbered placement without verified output still appeared in Delete review.");

    Console.WriteLine("PASS: existing-file policies, destination kinds, and concurrent name reservations.");

    static Func<string, TransferEntry?> Probe(params TransferEntry[] entries)
    {
        var byName = entries.ToDictionary(entry => entry.Name, StringComparer.OrdinalIgnoreCase);
        return name => byName.TryGetValue(name, out var entry) ? entry : null;
    }
}

static void CheckTransferDestination()
{
    const string source = @"C:\Work";
    const string other = @"D:\%USERNAME%";
    Check(TransferDestination.Read(@"D:\%USERNAME%\notes.", source, other, "notes.") is
        TransferDestination.Input.Accepted { Destination: TransferDestination.Folder { Path: other } },
        "The default Move destination lost the literal folder or changed the entry's name.");
    Check(TransferDestination.Read("report-old.pdf. ", source, other, "report.pdf") is
        TransferDestination.Input.Accepted { Destination: TransferDestination.Typed { Path: @"C:\Work\report-old.pdf" } },
        "A new name was not made relative to the active panel or trimmed.");
    Check(TransferDestination.Read(@"..\archive\", source, other, "report.pdf") is
        TransferDestination.Input.Accepted { Destination: TransferDestination.Folder { Path: @"C:\archive" } } &&
        TransferDestination.Read(@"\\server\share\archive", source, other, selectedName: null) is
        TransferDestination.Input.Accepted { Destination: TransferDestination.Folder { Path: @"\\server\share\archive" } },
        "A trailing separator or multiple selection did not establish folder intent.");
    Check(TransferDestination.Read(@"D:\Backup\photos", source, other, "Photos") is
        TransferDestination.Input.Accepted { Destination: TransferDestination.Typed { Path: @"D:\Backup\photos" } },
        "Text inspection discarded a case-only rename.");
    Check(TransferDestination.Read(@"""D:\Old files""", source, other, selectedName: null) is
        TransferDestination.Input.Accepted { Destination: TransferDestination.Folder { Path: @"D:\Old files" } },
        "A path in quotes, as Copy as path gives it, was refused.");
    Check(TransferDestination.Read(@"D:\Backup\NUL.txt", source, other, selectedName: null) is
        TransferDestination.Input.Refused { Failure: EntryEditOutcome.InvalidName } &&
        TransferDestination.Read(@"D:\Backup\bad?name", source, other, selectedName: null) is
        TransferDestination.Input.Refused { Failure: EntryEditOutcome.InvalidName },
        "A reserved device or invalid character was accepted in a typed path.");
}

static async Task CheckEntryEditsAsync()
{
    var directory = Directory.CreateTempSubdirectory("pSyCo-Edits-");
    try
    {
        var parent = directory.FullName;
        var first = Path.Combine(parent, "draft.txt");
        var second = Path.Combine(parent, "taken.txt");
        await File.WriteAllTextAsync(first, "draft");
        await File.WriteAllTextAsync(second, "keep this");

        var collision = await EntryEdits.ApplyAsync(new EntryEdit.Rename(parent, "draft.txt", "taken.txt"));
        Check(collision is EntryEditOutcome.NameInUse && await File.ReadAllTextAsync(first) == "draft" &&
            await File.ReadAllTextAsync(second) == "keep this", "Rename replaced a destination or lost its source.");

        var renamed = await EntryEdits.ApplyAsync(new EntryEdit.Rename(parent, "draft.txt", "Draft.txt"));
        Check(renamed is EntryEditOutcome.Applied && Directory.EnumerateFiles(parent)
            .Any(path => Path.GetFileName(path) == "Draft.txt"), "Rename failed to apply a case-only change.");

        var selected = Path.Combine(parent, "selected.txt");
        var relocated = Path.Combine(parent, "relocated.txt");
        await File.WriteAllTextAsync(selected, "selected");
        FileIdentity observed;
        await using (var listing = await new Folders(index: null).OpenAsync(parent))
        {
            observed = listing.ReadPage(0, FolderListing.PageLimit).Rows.ToArray()
                .Single(row => !row.IsGone && row.Entry.Name == "selected.txt").Entry.Identity
                ?? throw new InvalidOperationException("The folder listing did not identify the selected entry.");
        }
        if (await EntryEdits.PrepareRenameAsync(parent, "selected.txt") is not RenamePreparation.Ready ready)
            throw new InvalidOperationException("Rename could not capture the selected entry.");
        await using (var edit = ready.Rename)
        {
            File.Move(selected, relocated);
            await File.WriteAllTextAsync(selected, "replacement");
            Check(await edit.ApplyAsync("new.txt") is EntryEditOutcome.SourceChanged &&
                await File.ReadAllTextAsync(relocated) == "selected" &&
                await File.ReadAllTextAsync(selected) == "replacement" && !File.Exists(Path.Combine(parent, "new.txt")),
                "Rename accepted a replacement at the captured source name.");
        }

        var stale = new EntryEdit.Rename(parent, "selected.txt", "new.txt", observed);
        var renamedPath = Path.Join(parent, stale.NewName);
        Check(await EntryEdits.ApplyAsync(stale) is EntryEditOutcome.SourceChanged &&
            await File.ReadAllTextAsync(selected) == "replacement" && !File.Exists(renamedPath),
            "Rename accepted a replacement installed after listing its source.");
        Check(await EntryEdits.ApplyAsync(stale with { Name = "relocated.txt" }) is EntryEditOutcome.Applied &&
            await File.ReadAllTextAsync(renamedPath) == "selected" && !File.Exists(relocated),
            "Rename refused the matching identity from the listing.");

        var create = new EntryEdit.CreateFolder(parent, "Reports");
        var attempts = await Task.WhenAll(EntryEdits.ApplyAsync(create), EntryEdits.ApplyAsync(create));
        Check(attempts.Count(outcome => outcome is EntryEditOutcome.Applied) == 1 &&
            attempts.Count(outcome => outcome is EntryEditOutcome.NameInUse) == 1 &&
            Directory.Exists(Path.Combine(parent, "Reports")), "Two requests both claimed to create the same folder.");

        Check(await EntryEdits.ApplyAsync(new EntryEdit.CreateFolder(parent, "Reviewed. ")) is EntryEditOutcome.Applied
            { Path: var createdPath } && createdPath == Path.Combine(parent, "Reviewed") && Directory.Exists(createdPath),
            "New folder did not trim trailing dots and spaces before creating the entry.");
        Check(await EntryEdits.ApplyAsync(new EntryEdit.CreateFolder(parent, "Reports. ")) is EntryEditOutcome.NameInUse,
            "A trimmed folder name bypassed the collision check.");

        var notes = Path.Combine(parent, "notes.txt");
        Check(await EntryEdits.ApplyAsync(new EntryEdit.CreateFile(parent, "notes.txt")) is EntryEditOutcome.Applied
            { Path: var createdFile } && createdFile == notes && new FileInfo(notes).Length == 0,
            "New file did not create an empty file.");
        await File.WriteAllTextAsync(notes, "kept");
        Check(await EntryEdits.ApplyAsync(new EntryEdit.CreateFile(parent, "NOTES.txt")) is EntryEditOutcome.Unchanged &&
            await File.ReadAllTextAsync(notes) == "kept", "New file replaced or refused an existing file of that name.");
        Check(await EntryEdits.ApplyAsync(new EntryEdit.CreateFile(parent, "Reports")) is EntryEditOutcome.NameInUse,
            "New file treated a folder of that name as a file to edit.");
        foreach (var badName in new[] { @"..\Escaped", " . ", "name:stream", "COM¹.txt" })
        {
            Check(await EntryEdits.ApplyAsync(new EntryEdit.CreateFolder(parent, badName)) is EntryEditOutcome.InvalidName,
                $"New folder accepted an invalid name: {badName}");
        }
        Check(await EntryEdits.ApplyAsync(new EntryEdit.Rename(parent, @"Reports\Draft.txt", "renamed.txt"))
            is EntryEditOutcome.InvalidName, "Rename accepted a source outside the direct children of its captured parent.");

        var longParent = directory.CreateSubdirectory(new string('a', 130)).CreateSubdirectory(new string('b', 130));
        var created = await EntryEdits.ApplyAsync(new EntryEdit.CreateFolder(longParent.FullName, "Notes"));
        Check(created is EntryEditOutcome.Applied && Directory.Exists(Path.Combine(longParent.FullName, "Notes")),
            "New folder failed at a long absolute path.");

        using var stop = new CancellationTokenSource();
        stop.Cancel();
        try
        {
            await EntryEdits.ApplyAsync(new EntryEdit.CreateFolder(parent, "Stopped"), stop.Token);
            throw new InvalidOperationException("A canceled request returned an edit outcome.");
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            Check(!Directory.Exists(Path.Combine(parent, "Stopped")), "A canceled request created a folder.");
        }
    }
    finally
    {
        directory.Delete(recursive: true);
    }

    Console.WriteLine("PASS: atomic rename and new folder, collisions, names, long paths, and cancellation.");
}

static async Task CheckDirectMoveAsync()
{
    var root = Directory.CreateTempSubdirectory("pSyCo-Move-");
    try
    {
        var parent = root.FullName;
        var source = root.CreateSubdirectory("project");
        var child = source.CreateSubdirectory("child");
        var target = root.CreateSubdirectory("project-archive").FullName;
        await File.WriteAllTextAsync(Path.Combine(child.FullName, "notes.txt"), "contents");

        Check(await EntryEdits.ApplyAsync(new EntryEdit.Move(parent, source.Name, source.FullName, source.Name))
            is EntryEditOutcome.DestinationInsideSource, "Move accepted the source folder as its destination.");
        Check(await EntryEdits.ApplyAsync(new EntryEdit.Move(parent, source.Name, child.FullName, source.Name))
            is EntryEditOutcome.DestinationInsideSource, "Move accepted a destination below the selected folder.");
        Check(await EntryEdits.ApplyAsync(new EntryEdit.Move(parent, source.Name, parent, source.Name))
            is EntryEditOutcome.Unchanged, "Move failed to recognize the original folder and name.");

        var alias = Path.Combine(parent, "alias");
        try
        {
            Directory.CreateSymbolicLink(alias, child.FullName);
            Check(await EntryEdits.ApplyAsync(new EntryEdit.Move(parent, source.Name, alias, source.Name))
                is EntryEditOutcome.DestinationInsideSource, "Move missed a destination link into the source tree.");
            Check(await EntryEdits.ApplyAsync(new EntryEdit.Move(child.FullName, "notes.txt", alias, "notes.txt"))
                is EntryEditOutcome.Unchanged, "Move did not recognize a destination alias for the original folder.");

            var movedLink = Path.Combine(target, "link");
            Check(await EntryEdits.ApplyAsync(new EntryEdit.Move(parent, "alias", target, "link"))
                is EntryEditOutcome.Applied && new DirectoryInfo(movedLink).LinkTarget == child.FullName &&
                !Directory.Exists(alias) && Directory.Exists(child.FullName),
                "Move left the selected directory link in place or touched its target.");
            Directory.Delete(movedLink);
        }
        catch (IOException error) when (error.HResult == unchecked((int)0x80070522))
        {
            Console.WriteLine("SKIP: Windows denied permission to create the Move symlink fixture.");
        }

        var moved = Path.Combine(target, "backed-up");
        Check(await EntryEdits.ApplyAsync(new EntryEdit.Move(parent, source.Name, target, "backed-up"))
            is EntryEditOutcome.Applied { Path: var path } && path == moved && !Directory.Exists(source.FullName) &&
            await File.ReadAllTextAsync(Path.Combine(moved, "child", "notes.txt")) == "contents",
            "Move failed to reparent a whole folder beside another folder with the same name prefix.");

        var first = Path.Combine(parent, "first.txt");
        var second = Path.Combine(parent, "second.txt");
        var placed = Path.Combine(target, "placed.txt");
        await File.WriteAllTextAsync(first, "first");
        await File.WriteAllTextAsync(second, "second");
        var results = await Task.WhenAll(
            EntryEdits.ApplyAsync(new EntryEdit.Move(parent, "first.txt", target, "placed.txt")),
            EntryEdits.ApplyAsync(new EntryEdit.Move(parent, "second.txt", target, "placed.txt")));
        Check(results.Count(result => result is EntryEditOutcome.Applied) == 1 &&
            results.Count(result => result is EntryEditOutcome.NameInUse) == 1,
            "Two moves both claimed the same destination name or neither succeeded.");
        var firstWon = results[0] is EntryEditOutcome.Applied;
        Check(!File.Exists(firstWon ? first : second) &&
            await File.ReadAllTextAsync(firstWon ? second : first) == (firstWon ? "second" : "first") &&
            await File.ReadAllTextAsync(placed) == (firstWon ? "first" : "second"),
            "The collision changed the other source or overwrote the successful move.");
    }
    finally
    {
        root.Delete(recursive: true);
    }

    Console.WriteLine("PASS: direct Move, self and descendant checks, directory links, and concurrent collisions.");
}

static async Task CheckMoveSelectionAsync()
{
    var operations = new FileOperations();
    var root = Directory.CreateTempSubdirectory("pSyCo-TransferSelection-");
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
    try
    {
        var source = root.CreateSubdirectory("source");
        var destination = root.CreateSubdirectory("destination");
        var from = source.FullName;
        var to = destination.FullName;
        await File.WriteAllTextAsync(Path.Join(from, "existing.txt"), "incoming");
        await File.WriteAllTextAsync(Path.Join(to, "existing.txt"), "keep");
        File.SetAttributes(Path.Join(to, "existing.txt"), FileAttributes.Hidden);
        await File.WriteAllTextAsync(Path.Join(to, "existing (2).txt"), "also keep");
        await File.WriteAllTextAsync(Path.Join(from, "current.txt"), "same");
        await File.WriteAllTextAsync(Path.Join(to, "current.txt"), "same");
        File.SetLastWriteTimeUtc(Path.Join(to, "current.txt"), File.GetLastWriteTimeUtc(Path.Join(from, "current.txt")));
        await File.WriteAllTextAsync(Path.Join(from, "free.txt"), "move this");
        await File.WriteAllTextAsync(Path.Join(from, "mismatch"), "a file");
        destination.CreateSubdirectory("mismatch");
        source.CreateSubdirectory("folder");
        destination.CreateSubdirectory("folder");

        var move = operations.StartMove(new(from, to,
            TransferEntries("existing.txt", "missing", "current.txt", "mismatch", "folder", "free.txt", "free.txt"),
            ExistingFiles.UpdateChanged), deadline.Token);
        var waiting = await WaitForTransferAsync(move, static progress => progress is { Counts.Completed: 2, Questions.Count: 1 },
            deadline.Token);
        var question = waiting.Questions.Values.Single();
        Check(question is { CanReplace: true, ProtectedAttributes: FileAttributes.Hidden } &&
            move.Answer(question.QuestionId, TransferDecision.Skip), "Move could not skip a protected destination.");
        var report = await move.Completion.WaitAsync(deadline.Token);
        Check(report is { Stopped: false, PreparationFailure: null, Details.Length: 6,
                Counts: { Completed: 2, AlreadyCurrent: 1, Skipped: 1 } } &&
            report.Details[0] is TransferItem.Kept { AlreadyCurrent: false } &&
            report.Details[1] is TransferItem.Edit { Outcome: EntryEditOutcome.SourceChanged } &&
            report.Details[2] is TransferItem.Kept { AlreadyCurrent: true } &&
            report.Details[3] is TransferItem.Conflict { Reason: TransferConflict.DifferentKind } &&
            report.Details[4] is TransferItem.Folder { Completed: true, SourceRemoved: true } &&
            report.Details[5] is TransferItem.Edit { Outcome: EntryEditOutcome.Applied },
            "Move failed to separate conflicts and retained sources from a successful placement.");
        Check(File.Exists(Path.Join(from, "current.txt")) && File.Exists(Path.Join(from, "mismatch")) &&
            !Directory.Exists(Path.Join(from, "folder")) && !File.Exists(Path.Join(from, "free.txt")) &&
            await File.ReadAllTextAsync(Path.Join(to, "free.txt")) == "move this" &&
            await File.ReadAllTextAsync(Path.Join(to, "existing.txt")) == "keep",
            "A conflicting or unchanged Move lost a source or changed a destination.");

        var keepBoth = new TransferSelection(from, to, TransferEntries("existing.txt"), ExistingFiles.KeepBoth);
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        var stopped = await operations.StartMove(keepBoth, stop.Token).Completion;
        Check(stopped is { Stopped: true, Details.IsEmpty: true } && File.Exists(Path.Join(from, "existing.txt")),
            "A stopped Move started an edit.");

        var numbered = await operations.StartMove(keepBoth).Completion;
        Check(numbered.Details is [TransferItem.Edit { Outcome: EntryEditOutcome.Applied }] &&
            !File.Exists(Path.Join(from, "existing.txt")) &&
            await File.ReadAllTextAsync(Path.Join(to, "existing (3).txt")) == "incoming" &&
            await File.ReadAllTextAsync(Path.Join(to, "existing (2).txt")) == "also keep",
            "Keep both failed to reserve the first available numbered name.");
    }
    finally
    {
        root.Delete(recursive: true);
    }

    Console.WriteLine("PASS: Move selection, mixed outcomes, Keep both, and cancellation.");
}

static async Task CheckCopySelectionAsync()
{
    var root = Directory.CreateTempSubdirectory("pSyCo-CopySelection-");
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
    try
    {
        var from = root.CreateSubdirectory("from");
        var to = root.CreateSubdirectory("to");
        var sourceFolder = from.CreateSubdirectory("tree");
        var nested = sourceFolder.CreateSubdirectory("nested");
        sourceFolder.CreateSubdirectory("empty");
        await File.WriteAllTextAsync(Path.Join(nested.FullName, "data.txt"), "tree data");
        await File.WriteAllTextAsync(Path.Join(from.FullName, "one.txt"), "incoming");
        await File.WriteAllTextAsync(Path.Join(to.FullName, "one.txt"), "already here");
        File.SetAttributes(Path.Join(to.FullName, "one.txt"), FileAttributes.Hidden);
        await File.WriteAllTextAsync(Path.Join(from.FullName, "ready.txt"), "ready");

        var operations = new FileOperations();
        var transfer = operations.StartCopy(new(from.FullName, to.FullName,
            TransferEntries("one.txt", "tree", "ready.txt"), ExistingFiles.UpdateChanged), deadline.Token);
        var waiting = await WaitForTransferAsync(transfer, static progress => progress is { Counts.Completed: 5, Questions.Count: 1 },
            deadline.Token);
        Check(waiting is { BytesTransferred: 14, BytesSettled: 14 } &&
            File.ReadAllText(Path.Join(to.FullName, "ready.txt")) == "ready" &&
            File.ReadAllText(Path.Join(to.FullName, "one.txt")) == "already here",
            "Copy held ready work or touched the protected file before consent.");
        Check(transfer.Answer(waiting.Questions.Keys.Single(), TransferDecision.Skip), "Copy could not skip a protected destination.");
        var copied = await transfer.Completion.WaitAsync(deadline.Token);
        Check(copied is { Stopped: false, PreparationFailure: null, Details.Length: 3, Counts: { Completed: 5, Skipped: 1 } } &&
              transfer.ReadProgress() is { Ended: true, Progress: { BytesTransferred: 14, BytesSettled: 22, CurrentFile: null } } &&
              copied.Details.Any(item => item is TransferItem.Kept { AlreadyCurrent: false }) &&
              copied.Details.Any(item => item is TransferItem.Folder { Completed: true, SourceRemoved: false } &&
                                       item.Source == sourceFolder.FullName) &&
              await File.ReadAllTextAsync(Path.Join(to.FullName, "tree", "nested", "data.txt")) == "tree data" &&
              Directory.Exists(Path.Join(to.FullName, "tree", "empty")) &&
              await File.ReadAllTextAsync(Path.Join(to.FullName, "ready.txt")) == "ready",
            "Copy failed to create a tree or copy a sibling after a conflict.");
        Check(await File.ReadAllTextAsync(Path.Join(from.FullName, "one.txt")) == "incoming" &&
              await File.ReadAllTextAsync(Path.Join(to.FullName, "one.txt")) == "already here" &&
              File.Exists(Path.Join(nested.FullName, "data.txt")) && File.Exists(Path.Join(from.FullName, "ready.txt")),
            "Copy removed a source or overwrote a conflicting destination.");

        var self = await operations.StartCopy(new(from.FullName, from.FullName, TransferEntries("one.txt"), ExistingFiles.Skip)).Completion;
        Check(self.Details is [TransferItem.Edit { Outcome: EntryEditOutcome.Applied }] &&
              await File.ReadAllTextAsync(Path.Join(from.FullName, "one (2).txt")) == "incoming",
            "Copy within the same folder did not claim a numbered name.");

        var overlap = await operations.StartCopy(new(from.FullName, nested.FullName, TransferEntries("tree"), ExistingFiles.KeepBoth)).Completion;
        Check(overlap.Details is [TransferItem.Edit { Outcome: EntryEditOutcome.DestinationInsideSource }] &&
              !Directory.Exists(Path.Join(nested.FullName, "tree")), "Copy created an output inside its own source tree.");

        var skip = operations.StartCopy(new(from.FullName, to.FullName, TransferEntries("one.txt"), ExistingFiles.Skip));
        var skipped = await skip.Completion;
        Check(skipped is { Counts.Skipped: 1, Details: [TransferItem.Kept { AlreadyCurrent: false }] } &&
              skip.ReadProgress().Progress is { BytesTransferred: 0, BytesSettled: 8, CurrentFile: null },
            "Copy did not count a skipped file as settled work with no new writes.");
    }
    finally
    {
        root.Delete(recursive: true);
    }
}

static async Task CheckFilteredTransferAsync()
{
    Check(NameMask.Parse(@"photos\") is null && NameMask.Parse(@"*.*|\") is null && NameMask.Parse(@"**\") is null &&
          NameMask.Parse(@"*.*|a\b\") is null && NameMask.Parse(@"*.*|obj\") is { SkipsEmptyFolders: false } folders &&
          folders.Includes("x.txt", isFolder: false) && !folders.Includes("OBJ", isFolder: true) &&
          folders.Includes("objects", isFolder: true) &&
          NameMask.Parse(@"*.jpg|**\") is { SkipsEmptyFolders: true } skips && skips.Includes("any", isFolder: true) &&
          !skips.Includes("x.txt", isFolder: false) && NameMask.Parse(@"|**\") is { SkipsEmptyFolders: true },
        "The copy filter accepted a folder part it cannot apply, matched a folder name by part, or misread \"**\\\".");

    var root = Directory.CreateTempSubdirectory("pSyCo-FilteredTransfer-");
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
    try
    {
        var from = root.CreateSubdirectory("from");
        var tree = from.CreateSubdirectory("tree");
        var sub = tree.CreateSubdirectory("sub");
        tree.CreateSubdirectory("empty");
        File.WriteAllText(Path.Join(from.FullName, "a.jpg"), "a");
        File.WriteAllText(Path.Join(from.FullName, "c.txt"), "cc");
        File.WriteAllText(Path.Join(tree.FullName, "d.jpg"), "d");
        File.WriteAllText(Path.Join(tree.FullName, "e.txt"), "eee");
        File.WriteAllText(Path.Join(sub.FullName, "f.jpg"), "f");
        ImmutableArray<FolderEntry> selection =
        [
            new("a.jpg", FileAttributes.Archive, 1, null),
            new("c.txt", FileAttributes.Archive, 2, null),
            new("tree", FileAttributes.Directory, null, null)
        ];
        var operations = new FileOperations();

        var included = root.CreateSubdirectory("included").FullName;
        var copy = operations.StartCopy(new TransferSelection(from.FullName, included, selection, ExistingFiles.UpdateChanged)
        {
            Filter = NameMask.Parse("*.jpg")
        }, deadline.Token);
        var copied = await copy.Completion.WaitAsync(deadline.Token);
        Check(copied is { Stopped: false, PreparationFailure: null, Details.Length: 2, Counts: { Completed: 6, LeftOut: 2 } } &&
              copied.Details.All(static item => item is TransferItem.Edit { Outcome: EntryEditOutcome.Applied } or
                  TransferItem.Folder { Completed: true }) &&
              copy.ReadProgress().Progress.BytesSettled == 8 &&
              File.Exists(Path.Join(included, "a.jpg")) && File.Exists(Path.Join(included, "tree", "d.jpg")) &&
              File.Exists(Path.Join(included, "tree", "sub", "f.jpg")) && Directory.Exists(Path.Join(included, "tree", "empty")) &&
              !File.Exists(Path.Join(included, "c.txt")) && !File.Exists(Path.Join(included, "tree", "e.txt")),
            "A Copy with an include mask copied a file it leaves out, missed a match, or reported left-out files as failures.");

        var excluded = root.CreateSubdirectory("excluded").FullName;
        var copyRest = await operations.StartCopy(new TransferSelection(from.FullName, excluded, selection, ExistingFiles.UpdateChanged)
        {
            Filter = NameMask.Parse(@"*.*|*.txt;SUB\")
        }, deadline.Token).Completion.WaitAsync(deadline.Token);
        Check(copyRest is { Stopped: false, Details.Length: 2, Counts: { Completed: 4, LeftOut: 3 } } &&
              File.Exists(Path.Join(excluded, "a.jpg")) && File.Exists(Path.Join(excluded, "tree", "d.jpg")) &&
              Directory.Exists(Path.Join(excluded, "tree", "empty")) && !Directory.Exists(Path.Join(excluded, "tree", "sub")) &&
              !File.Exists(Path.Join(excluded, "c.txt")) && !File.Exists(Path.Join(excluded, "tree", "e.txt")),
            "A Copy with an exclude mask copied an excluded file or an excluded folder.");

        // The same volume renames a whole folder when nothing is left out, so a filter must walk it instead.
        var moved = root.CreateSubdirectory("moved").FullName;
        var move = operations.StartMove(new TransferSelection(from.FullName, moved, selection, ExistingFiles.UpdateChanged)
        {
            Filter = NameMask.Parse("*.jpg")
        }, deadline.Token);
        var taken = await move.DetachTakenAsync().WaitAsync(deadline.Token);
        var report = await move.Completion.WaitAsync(deadline.Token);
        Check(taken?.Folders is [var takenFolder] && takenFolder.Entries.Select(static entry => entry.Name).SequenceEqual(["a.jpg", "tree"]),
            "Move took a selected entry that its filter leaves out.");
        Check(report is { Stopped: false, Details.Length: 2, Counts.LeftOut: 2 } &&
              report.Details.Any(item => item is TransferItem.Folder { Completed: true, SourceRemoved: false } &&
                  item.Source == tree.FullName) &&
              File.Exists(Path.Join(moved, "tree", "d.jpg")) && File.Exists(Path.Join(moved, "tree", "sub", "f.jpg")) &&
              Directory.Exists(Path.Join(moved, "tree", "empty")) &&
              File.Exists(Path.Join(tree.FullName, "e.txt")) && File.Exists(Path.Join(from.FullName, "c.txt")) &&
              !File.Exists(Path.Join(tree.FullName, "d.jpg")) && !Directory.Exists(sub.FullName) &&
              !Directory.Exists(Path.Join(tree.FullName, "empty")) && !File.Exists(Path.Join(from.FullName, "a.jpg")),
            "A filtered Move removed a folder that holds left-out files, left a match behind, or kept an emptied folder.");

        // "**\" creates a destination folder when its first file arrives, so a folder without a match is never made.
        ImmutableArray<FolderEntry> sparseSelection =
        [
            new("deep", FileAttributes.Directory, null, null),
            new("bare", FileAttributes.Directory, null, null)
        ];
        var sparse = Sparse("sparse");
        var skipped = root.CreateSubdirectory("skipped").FullName;
        var skipCopy = await operations.StartCopy(new TransferSelection(sparse, skipped, sparseSelection, ExistingFiles.UpdateChanged)
        {
            Filter = NameMask.Parse(@"*.jpg|**\")
        }, deadline.Token).Completion.WaitAsync(deadline.Token);
        Check(skipCopy is { Stopped: false, Details: [TransferItem.Folder { Completed: true }], Counts: { Completed: 4, LeftOut: 4 } } &&
              File.Exists(Path.Join(skipped, "deep", "a", "b", "g.jpg")) && !Directory.Exists(Path.Join(skipped, "deep", "none")) &&
              !Directory.Exists(Path.Join(skipped, "bare")) && File.Exists(Path.Join(sparse, "deep", "a", "b", "g.jpg")),
            "A Copy that skips empty folders created a folder without a match, or missed the folders above a deep match.");

        var sparseMoved = Sparse("sparse-move");
        var movedSparse = root.CreateSubdirectory("moved-sparse").FullName;
        var skipMove = await operations.StartMove(new TransferSelection(sparseMoved, movedSparse, sparseSelection, ExistingFiles.UpdateChanged)
        {
            Filter = NameMask.Parse(@"*.jpg|**\")
        }, deadline.Token).Completion.WaitAsync(deadline.Token);
        Check(skipMove is { Stopped: false, Counts.LeftOut: 4 } &&
              File.Exists(Path.Join(movedSparse, "deep", "a", "b", "g.jpg")) && !Directory.Exists(Path.Join(movedSparse, "deep", "none")) &&
              !Directory.Exists(Path.Join(movedSparse, "bare")) && !Directory.Exists(Path.Join(sparseMoved, "deep", "a")) &&
              File.Exists(Path.Join(sparseMoved, "deep", "none", "h.txt")) && Directory.Exists(Path.Join(sparseMoved, "deep", "none", "inner")) &&
              Directory.Exists(Path.Join(sparseMoved, "bare")),
            "A Move that skips empty folders created an empty folder, removed a folder it left out, or kept an emptied one.");

        // An interrupted filtered Copy continues with the same filter after a restart.
        var storage = Path.Join(root.FullName, "recovery");
        var original = (await FileOperations.OpenAsync(storage, cancellationToken: deadline.Token)).Operations;
        var restarted = (await FileOperations.OpenAsync(storage, cancellationToken: deadline.Token)).Operations;
        var source = root.CreateSubdirectory("source").FullName;
        var target = root.CreateSubdirectory("target").FullName;
        File.WriteAllText(Path.Join(source, "x.jpg"), "x");
        File.WriteAllText(Path.Join(source, "y.txt"), "y");
        File.WriteAllText(Path.Join(source, "conflict.jpg"), "new");
        File.WriteAllText(Path.Join(target, "conflict.jpg"), "old");
        var interrupted = original.StartCopy(new TransferSelection(source, target, TransferEntries("x.jpg", "y.txt", "conflict.jpg"),
            ExistingFiles.Ask) { Filter = NameMask.Parse(@"*.jpg|**\") }, deadline.Token);
        await WaitForTransferAsync(interrupted, static progress => progress is { Counts.Completed: 1, Questions.Count: 1 },
            deadline.Token);
        await interrupted.StopAsync();
        Check((await interrupted.Completion.WaitAsync(deadline.Token)).Stopped, "The filtered Copy did not stop.");
        var saved = (await restarted.ReadInterruptedOperationsAsync(deadline.Token)).Operations.Single();
        Check(saved.Filter == @"*.jpg|**\", "The list of interrupted operations did not name the filter of a filtered Copy.");
        var resumed = restarted.ContinueTransfer(saved, deadline.Token);
        var waiting = await WaitForTransferAsync(resumed, static progress => progress.Questions.Count == 1, deadline.Token);
        Check(resumed.Answer(waiting.Questions.Keys.Single(), TransferDecision.KeepBoth), "The continued Copy lost its question.");
        var done = await resumed.Completion.WaitAsync(deadline.Token);
        Check(done is { Stopped: false, Counts: { Completed: 1, AlreadyCurrent: 1, LeftOut: 1 } } &&
              !File.Exists(Path.Join(target, "y.txt")) && File.ReadAllText(Path.Join(target, "conflict (2).jpg")) == "new" &&
              (await restarted.ReadInterruptedOperationsAsync(deadline.Token)).Operations.IsEmpty,
            "A continued Copy lost its filter, or a left-out file kept its recovery record.");

        // deep\a\b holds the only match; deep\none holds a left-out file and an empty folder; bare is empty.
        string Sparse(string name)
        {
            var folder = root.CreateSubdirectory(name);
            var deep = folder.CreateSubdirectory("deep");
            File.WriteAllText(Path.Join(deep.CreateSubdirectory("a").CreateSubdirectory("b").FullName, "g.jpg"), "g");
            var none = deep.CreateSubdirectory("none");
            none.CreateSubdirectory("inner");
            File.WriteAllText(Path.Join(none.FullName, "h.txt"), "h");
            folder.CreateSubdirectory("bare");
            return folder.FullName;
        }
    }
    finally
    {
        root.Delete(recursive: true);
    }

    Console.WriteLine("PASS: copy filter: include and exclude masks, excluded folders, filtered Move, skipped empty folders, " +
        "and a continued filtered Copy.");
}

// Copies between SSDs run on several workers; on a disk with a seek penalty the same contract holds one file at a time.
static async Task CheckParallelCopyAsync()
{
    var root = Directory.CreateTempSubdirectory("pSyCo-ParallelCopy-");
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
    try
    {
        var from = root.CreateSubdirectory("from").FullName;
        var content = new byte[64 * 1024];
        Random.Shared.NextBytes(content);
        var names = Enumerable.Range(0, 40).Select(index => index == 20 ? "tree" : $"file{index:D2}.bin").ToArray();
        foreach (var (name, index) in names.Select((name, index) => (name, index)))
        {
            if (name == "tree")
            {
                var tree = Directory.CreateDirectory(Path.Join(from, name)).FullName;
                for (var file = 0; file < 10; file++)
                    await File.WriteAllBytesAsync(Path.Join(tree, $"inner{file}.bin"), content, deadline.Token);
            }
            else if (index % 4 != 3)
                await File.WriteAllBytesAsync(Path.Join(from, name), content, deadline.Token);
        }

        var operations = new FileOperations();
        var to = root.CreateSubdirectory("ordered").FullName;
        var orderedRun = operations.StartCopy(new(from, to, TransferEntries(names), ExistingFiles.Skip), deadline.Token);
        var orderedAmount = ReadsSteadyAmountAsync(orderedRun, deadline.Token);
        var ordered = await orderedRun.Completion.WaitAsync(deadline.Token);
        Check(await orderedAmount && orderedRun.ReadProgress().Progress is { BytesInFlight: 0, CurrentFile: null },
            "Parallel copies let the amount copied decrease, or left bytes or a file in flight after the run.");
        var expected = names.Select((name, index) => (Path.Join(from, name), Missing: name != "tree" && index % 4 == 3));
        Check(ordered is { Stopped: false, Details.Length: 40 } &&
              ordered.Details.Zip(expected).All(pair => pair.First.Source == pair.Second.Item1 && (pair.Second.Missing
                  ? pair.First is TransferItem.Edit { Outcome: EntryEditOutcome.SourceChanged }
                  : pair.First is TransferItem.Edit { Outcome: EntryEditOutcome.Applied } or TransferItem.Folder { Completed: true })) &&
              Directory.GetFiles(Path.Join(to, "tree")).Length == 10,
            "Parallel copies reported the selected entries out of order or lost one.");

        var many = Enumerable.Range(0, 400).Select(index => $"many{index:D3}.bin").ToArray();
        var large = new byte[256 * 1024];
        foreach (var name in many)
            await File.WriteAllBytesAsync(Path.Join(from, name), large, deadline.Token);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        var stopped = root.CreateSubdirectory("stopped").FullName;
        var copy = operations.StartCopy(new(from, stopped, TransferEntries(many), ExistingFiles.Skip), stop.Token);
        var stoppedAmount = ReadsSteadyAmountAsync(copy, deadline.Token);
        await WaitForTransferAsync(copy, static progress => progress.Counts.Completed >= 20, deadline.Token);
        stop.Cancel();
        var report = await copy.Completion.WaitAsync(deadline.Token);
        Check(await stoppedAmount && copy.ReadProgress().Progress.BytesInFlight == 0,
            "Stop during parallel copies let the amount copied decrease or left bytes in flight.");
        var outputs = Directory.GetFiles(stopped);
        var applied = report.Details.Where(item => item is TransferItem.Edit { Outcome: EntryEditOutcome.Applied })
            .Select(item => Path.GetFileName(item.Source)).ToHashSet();
        Check(report.Stopped && outputs.Length < many.Length && applied.Count == outputs.Length &&
              report.Counts.Completed == outputs.Length &&
              outputs.All(output => applied.Contains(Path.GetFileName(output)) && new FileInfo(output).Length == large.Length),
            "Stop during parallel copies left an unreported, uncounted or partial output.");
        Console.WriteLine("PASS: parallel copies keep the selection's report order, and Stop counts every finished output.");
    }
    finally
    {
        root.Delete(recursive: true);
    }
}

static async Task CheckQueuedCopySelectionAsync()
{
    var root = Directory.CreateTempSubdirectory("pSyCo-CopyIdentity-");
    try
    {
        var from = root.CreateSubdirectory("source");
        var to = root.CreateSubdirectory("destination");
        const string name = "selected.txt";
        var selected = Path.Join(from.FullName, name);
        File.WriteAllText(selected, "old");
        File.WriteAllText(Path.Join(from.FullName, "sibling.txt"), "copy this");

        using var parent = ((EntryOpen.Opened)EntryHandle.OpenParent(from.FullName)).Entry;
        using var original = ((EntryOpen.Opened)parent.OpenChild(name, EntryAccess.Inspect)).Entry;
        Check(original.ReadIdentity(out var file) == 0, "Could not identify the selected file.");
        Check(WindowsPath.VolumeRootLength(parent.ReadFinalPath(VolumePath.Guid), out var volume) > 0,
            "Could not identify the selected volume.");
        await using var listing = await new Folders(index: null).RefreshAsync(from.FullName);
        var rows = listing.ReadPage(0, FolderListing.PageLimit).Rows.ToArray();
        var row = rows.Single(entry => entry.Entry.Name == name).Entry;
        Check(row.Identity == new FileIdentity(volume, new UInt128(file.High, file.Low)),
            "The filesystem listing did not keep the same identity as an open file handle.");
        var modified = File.GetLastWriteTimeUtc(selected);

        var devices = (OperationVolume.Read(parent) ?? throw new InvalidOperationException("Missing fixture volume.")).Devices;
        var queue = new OperationQueue();
        var occupying = queue.Enqueue(OperationLane.Transfers, devices);
        var grant = queue.Observe(occupying)?.Status.Grant ?? throw new InvalidOperationException("Missing fixture slot.");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var selection = new TransferSelection(from.FullName, to.FullName,
            [row, rows.Single(entry => entry.Entry.Name == "sibling.txt").Entry], ExistingFiles.UpdateChanged);
        var copy = new FileOperations(queue, deleteWorkers: 1).StartCopy(selection, deadline.Token);
        while (true)
        {
            var snapshot = queue.Snapshot();
            if (snapshot.Turns.Any(turn => turn.Turn != occupying && turn.Mode == TurnMode.Waiting))
                break;
            await queue.WaitForChangeAsync(snapshot.Sequence, deadline.Token);
        }

        File.Move(selected, Path.Join(from.FullName, "original.txt"));
        File.WriteAllText(selected, "new");
        File.SetLastWriteTimeUtc(selected, modified);
        Check(queue.Report(grant, WorkerUpdate.Finished), "Could not release the occupying transfer slot.");
        var report = await copy.Completion.WaitAsync(deadline.Token);
        Check(report.Details is [TransferItem.Edit { Outcome: EntryEditOutcome.SourceChanged },
                TransferItem.Edit { Outcome: EntryEditOutcome.Applied }] &&
              !File.Exists(Path.Join(to.FullName, name)) && File.ReadAllText(selected) == "new" &&
              File.ReadAllText(Path.Join(to.FullName, "sibling.txt")) == "copy this",
            "A queued Copy used a replacement or failed to copy the unchanged sibling.");
    }
    finally
    {
        root.Delete(recursive: true);
    }
}

static async Task CheckReplacedTransferSourceAsync()
{
    var root = Directory.CreateTempSubdirectory("pSyCo-TransferSource-");
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
    var operations = new FileOperations();
    try
    {
        const string name = "selected.txt";
        var path = root.CreateSubdirectory("source").FullName;
        var parked = Path.Join(root.FullName, "original");
        var missing = Path.Join(root.FullName, "backup", "copy");
        var existing = root.CreateSubdirectory("existing").FullName;
        var input = Path.Join(path, name);
        File.WriteAllText(input, "original");
        FolderReference source;
        await using (var listing = await new Folders(index: null).RefreshAsync(path, deadline.Token))
            source = listing.Reference;
        var identity = source.Identity ?? throw new InvalidOperationException("Could not identify the captured source folder.");
        var selection = new TransferSelection(source, new TransferDestination.Folder(existing), TransferEntries(name), ExistingFiles.Ask);
        var otherVolume = source with { Identity = identity with { Volume = Guid.NewGuid() } };
        var wrongVolume = await operations.StartMove(selection with { Sources = [selection.Sources[0] with { Folder = otherVolume }] },
                deadline.Token)
            .Completion.WaitAsync(deadline.Token);
        Check(wrongVolume.PreparationFailure == new EntryEditOutcome.SourceChanged(path) && File.Exists(input) &&
            !File.Exists(Path.Join(existing, name)), "Same-volume Move accepted a source whose captured volume did not match.");

        Directory.Move(path, parked);
        Directory.CreateDirectory(path);
        File.WriteAllText(input, "replacement");
        var copy = await operations.StartCopy(selection with { Destination = new TransferDestination.Folder(missing) }, deadline.Token)
            .Completion.WaitAsync(deadline.Token);
        var move = await operations.StartMove(selection, deadline.Token).Completion.WaitAsync(deadline.Token);
        Check(copy.PreparationFailure == new EntryEditOutcome.SourceChanged(path) &&
            move.PreparationFailure == new EntryEditOutcome.SourceChanged(path) &&
            !Directory.Exists(Path.GetDirectoryName(missing)) && !File.Exists(Path.Join(existing, name)) &&
            File.ReadAllText(input) == "replacement" && File.ReadAllText(Path.Join(parked, name)) == "original",
            "Copy or Move used a replacement source folder or created a destination before refusing it.");
    }
    finally
    {
        await operations.ShutdownAsync();
        root.Delete(recursive: true);
    }
}

static async Task CheckDeferredTransferAsync()
{
    var root = Directory.CreateTempSubdirectory("pSyCo-DeferredCopy-");
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
    try
    {
        var from = root.CreateSubdirectory("source").FullName;
        var to = root.CreateSubdirectory("destination").FullName;
        foreach (var name in new[] { "keep.txt", "replace.txt", "stop.txt" })
        {
            File.WriteAllText(Path.Join(from, name), "source");
            File.WriteAllText(Path.Join(to, name), "destination");
        }
        File.WriteAllText(Path.Join(from, "ready.txt"), "ready");
        File.WriteAllText(Path.Join(from, "other.txt"), "other operation");
        File.WriteAllText(Path.Join(to, "keep (3).txt"), "unrelated");
        var queue = new OperationQueue();
        var operations = new FileOperations(queue, deleteWorkers: 1);
        await using var listing = await new Folders(index: null).RefreshAsync(from, deadline.Token);
        var captured = listing.ReadPage(0, FolderListing.PageLimit).Rows.ToArray()
            .Select(static row => row.Entry).Where(static row => row.Name != "other.txt").ToImmutableArray();
        var transfer = operations.StartCopy(new(from, to, captured, ExistingFiles.Ask), deadline.Token);
        var progress = await WaitForTransferAsync(transfer, value => value is { Counts.Completed: 1, Questions.Count: 3 }, deadline.Token);
        var other = operations.StartCopy(new(from, to, TransferEntries("other.txt"), ExistingFiles.Skip), deadline.Token);
        Check((await other.Completion.WaitAsync(deadline.Token)).Counts.Completed == 1 && !transfer.Completion.IsCompleted &&
              queue.Snapshot().Turns is [{ Mode: TurnMode.SetAside, Grant: null }] &&
              File.ReadAllText(Path.Join(to, "ready.txt")) == "ready", "A question blocked a ready file or another operation.");

        var keep = progress.Questions.Values.Single(question => question.Source.EndsWith("keep.txt", StringComparison.Ordinal));
        var replace = progress.Questions.Values.Single(question => question.Source.EndsWith("replace.txt", StringComparison.Ordinal));
        var stop = progress.Questions.Values.Single(question => question.Source.EndsWith("stop.txt", StringComparison.Ordinal));
        var changed = Path.Join(from, "replace.txt");
        File.Move(changed, Path.Join(from, "original.txt"));
        File.WriteAllText(changed, "source");
        Check(transfer.Answer(keep.QuestionId, TransferDecision.KeepBoth) &&
              !transfer.Answer(keep.QuestionId, TransferDecision.Skip) &&
              transfer.Answer(replace.QuestionId, TransferDecision.KeepBoth), "The transfer did not accept each current answer once.");
        await WaitForTransferAsync(transfer, value => value.Counts.Completed == 2, deadline.Token);
        while (true)
        {
            var queued = queue.Snapshot();
            if (queued.Turns is [{ Mode: TurnMode.SetAside }])
                break;
            await queue.WaitForChangeAsync(queued.Sequence, deadline.Token);
        }
        await using var destination = await new Folders(index: null).RefreshAsync(to, deadline.Token);
        var candidates = destination.ReadPage(0, FolderListing.PageLimit).Rows.ToArray()
            .Select(static row => row.Entry).Where(static row => row.Name is "keep (2).txt" or "keep (3).txt").ToImmutableArray();
        var numbered = await operations.ReviewDeleteAsync(destination.Reference, candidates, deadline.Token);
        Check(numbered is { SelectedEntries: 1, Transfers: [{ SelectedEntries: 1 }], Reviewed: not null } &&
              numbered.Transfers[0].Transfer == transfer.Id,
            "Delete review could not queue the numbered output or held an unrelated numbered name.");
        var output = Path.Join(to, "keep (2).txt");
        var parked = Path.Join(root.FullName, "numbered-original.txt");
        File.Move(output, parked);
        File.WriteAllText(output, "unrelated replacement");
        await using (var updated = await new Folders(index: null).RefreshAsync(to, deadline.Token))
        {
            var replacement = updated.ReadPage(0, FolderListing.PageLimit).Rows.ToArray()
                .Single(static row => row.Entry.Name == "keep (2).txt").Entry;
            Check(replacement.Identity.HasValue &&
                  await operations.ReviewDeleteAsync(updated.Reference, [replacement], deadline.Token) is { SelectedEntries: 0 },
                "Delete review treated a later occupant of a numbered name as the verified output.");
        }
        File.Delete(output);
        File.Move(parked, output);
        await transfer.StopAsync().WaitAsync(deadline.Token);
        var report = await transfer.Completion.WaitAsync(deadline.Token);
        Check(report.Stopped && report.Details.Any(item => item is TransferItem.Edit { Outcome: EntryEditOutcome.SourceChanged }) &&
              report.Details.Any(item => item is TransferItem.Conflict conflict && conflict.Source == stop.Source) &&
              transfer.ReadProgress().Progress.Questions.IsEmpty && !transfer.Answer(stop.QuestionId, TransferDecision.KeepBoth) &&
              File.ReadAllText(Path.Join(to, "keep.txt")) == "destination" && File.ReadAllText(Path.Join(to, "keep (2).txt")) == "source" &&
              !File.Exists(Path.Join(to, "replace (2).txt")) && !File.Exists(Path.Join(to, "stop (2).txt")),
            "A late answer used a replacement source, overwrote a destination, or survived Stop.");
        var reads = new TransferDependency.Read(new(transfer.Id), transfer.Completion, new(from, captured));
        Check(captured.Where(static row => row.Name is "ready.txt" or "keep.txt").All(row => reads.MayDelete(row, deadline.Token)) &&
              captured.Where(static row => row.Name is "replace.txt" or "stop.txt").All(row => !reads.MayDelete(row, deadline.Token)),
            "A stopped Copy lost proof of completed reads or released an unread selection.");
    }
    finally
    {
        deadline.Cancel();
        root.Delete(recursive: true);
    }
}

// Observes a run to its end; false when settled plus in-flight bytes ever decreased.
static async Task<bool> ReadsSteadyAmountAsync(TransferRun operation, CancellationToken token)
{
    ulong previous = 0;
    var steady = true;
    while (true)
    {
        var observed = operation.ReadProgress();
        var amount = observed.Progress.BytesSettled + observed.Progress.BytesInFlight;
        steady &= amount >= previous;
        previous = amount;
        if (observed.Ended)
            return steady;
        await operation.WaitForProgressAsync(observed, token);
    }
}

static async Task<TransferProgress> WaitForTransferAsync(TransferRun operation, Func<TransferProgress, bool> ready,
    CancellationToken token)
{
    while (true)
    {
        var observed = operation.ReadProgress();
        if (ready(observed.Progress))
            return observed.Progress;
        Check(!observed.Ended, "The operation ended before it published the expected progress.");
        await operation.WaitForProgressAsync(observed, token);
    }
}

static async Task CheckDeferredMoveAsync()
{
    var root = Directory.CreateTempSubdirectory("pSyCo-DeferredMove-");
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
    try
    {
        var from = root.CreateSubdirectory("source");
        var to = root.CreateSubdirectory("destination");
        var source = from.CreateSubdirectory("merge").CreateSubdirectory("nested").FullName;
        var target = to.CreateSubdirectory("merge").CreateSubdirectory("nested").FullName;
        File.WriteAllText(Path.Join(source, "choice.txt"), "source");
        File.WriteAllText(Path.Join(target, "choice.txt"), "destination");
        var replacementPath = Path.Join(target, "replace.txt");
        File.WriteAllText(Path.Join(source, "replace.txt"), "new content");
        File.WriteAllText(replacementPath, "old");
        File.WriteAllText(Path.Join(source, "ready.txt"), "ready");
        File.WriteAllText(Path.Join(from.FullName, "skip.txt"), "source");
        File.WriteAllText(Path.Join(to.FullName, "skip.txt"), "destination");
        var operations = new FileOperations();
        var move = operations.StartMove(new(from.FullName, to.FullName, TransferEntries("merge", "skip.txt"),
            ExistingFiles.Ask), deadline.Token);
        var progress = await WaitForTransferAsync(move, value => value is { Counts.Completed: 1, Questions.Count: 3 }, deadline.Token);
        var keep = progress.Questions.Values.Single(question => question.Source == Path.Join(source, "choice.txt"));
        var replace = progress.Questions.Values.Single(question => question.Source == Path.Join(source, "replace.txt"));
        var skip = progress.Questions.Values.Single(question => question.Source == Path.Join(from.FullName, "skip.txt"));
        Check(File.Exists(Path.Join(target, "ready.txt")) && Directory.Exists(source) &&
              move.Answer(keep.QuestionId, TransferDecision.KeepBoth),
            "A nested Move did not finish its ready file or accept Keep both.");
        await WaitForTransferAsync(move, static value => value is { Counts.Completed: 2, Questions.Count: 2 }, deadline.Token);
        var numberedPath = Path.Join(target, "choice (2).txt");
        Check(File.ReadAllText(numberedPath) == "source", "The nested Move did not write the numbered output.");
        await using var listing = await new Folders(index: null).RefreshAsync(target, deadline.Token);
        var targets = listing.ReadPage(0, FolderListing.PageLimit).Rows.ToArray()
            .Select(static row => row.Entry).Where(static row => row.Name is "choice (2).txt" or "replace.txt").ToImmutableArray();
        var review = await operations.ReviewDeleteAsync(listing.Reference, targets, deadline.Token);
        Check(review is { SelectedEntries: 2, Transfers: [{ Transfer: var blocker }], Reviewed: not null } && blocker == move.Id,
            "Delete review could not queue the numbered output and pending replacement in a nested destination.");
        var delete = operations.QueueDelete(review, deadline.Token);
        while (true)
        {
            var queue = operations.ReadQueue();
            if (queue.Turns.Any(turn => turn.Id == delete.Id && turn.BlockingTransfer == move.Id))
                break;
            await operations.WaitForQueueChangeAsync(queue.Sequence, deadline.Token);
        }
        Check(File.Exists(numberedPath) && File.ReadAllText(replacementPath) == "old" &&
              move.Answer(replace.QuestionId, TransferDecision.Replace), "Delete removed a nested target before the Move reached it.");
        await WaitForTransferAsync(move, static value => value is { Counts.Completed: 5, Questions.Count: 1 }, deadline.Token);
        await using var updated = await new Folders(index: null).RefreshAsync(target, deadline.Token);
        var output = updated.ReadPage(0, FolderListing.PageLimit).Rows.ToArray().Single(static row => row.Entry.Name == "replace.txt").Entry;
        Check(await operations.ReviewDeleteAsync(updated.Reference, [output], deadline.Token) is { SelectedEntries: 1, Reviewed: not null },
            "Delete could not queue the verified replacement while another answer was pending.");
        Check(File.ReadAllText(replacementPath) == "new content" && move.Answer(skip.QuestionId, TransferDecision.Skip),
            "The verified replacement did not remain held while the Move waited for its last answer.");
        var report = await move.Completion.WaitAsync(deadline.Token);
        var removed = await delete.Completion.WaitAsync(deadline.Token);
        Check(report is { Stopped: false, Counts: { Completed: 5, Skipped: 1 }, Replacements: { Count: 1 } replacements } &&
              listing.Reference.Identity is { } targetFolder &&
              replacements.ContainsKey(new(targetFolder.FileId, "replace.txt")) &&
              report.Details.Count(item => item is TransferItem.Folder { Completed: true, SourceRemoved: true }) == 2 &&
              !Directory.Exists(Path.Join(from.FullName, "merge")) && File.ReadAllText(Path.Join(target, "choice.txt")) == "destination" &&
              removed is { Items: 2, Issues.Count: 0 } && !File.Exists(numberedPath) && !File.Exists(replacementPath) &&
              File.Exists(Path.Join(from.FullName, "skip.txt")),
            "An answered nested Move left completed folders behind or changed a skipped entry.");
    }
    finally
    {
        deadline.Cancel();
        root.Delete(recursive: true);
    }
}

static async Task CheckReplacementAsync()
{
    var root = Directory.CreateTempSubdirectory("pSyCo-Replacement-");
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
    var protectedPath = Path.Join(root.FullName, "to", "protected.txt");
    const FileAttributes protection = FileAttributes.ReadOnly | FileAttributes.Hidden | FileAttributes.System;
    try
    {
        var from = root.CreateSubdirectory("from").FullName;
        var to = root.CreateSubdirectory("to").FullName;
        foreach (var name in new[] { "moved.txt", "keep.txt", "answer.txt", "changed.txt", "protected.txt", "attributes.txt" })
        {
            var source = Path.Join(from, name);
            var destination = Path.Join(to, name);
            File.WriteAllText(source, "new data");
            File.WriteAllText(destination, "old");
            File.SetLastWriteTimeUtc(source, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));
            File.SetLastWriteTimeUtc(destination, new DateTime(2026, 1, 2, 0, 0, 0, DateTimeKind.Utc));
        }

        var operations = new FileOperations();
        var moved = await operations.StartMove(new(from, to, TransferEntries("moved.txt"), ExistingFiles.UpdateChanged),
            deadline.Token).Completion.WaitAsync(deadline.Token);
        Check(moved.Details is [TransferItem.Edit { Outcome: EntryEditOutcome.Applied }] &&
              !File.Exists(Path.Join(from, "moved.txt")) && File.ReadAllText(Path.Join(to, "moved.txt")) == "new data",
            "Update changed failed to move over an older or newer destination.");

        var newer = await operations.StartCopy(new(from, to, TransferEntries("keep.txt"), ExistingFiles.UpdateNewer),
            deadline.Token).Completion.WaitAsync(deadline.Token);
        Check(newer.Counts.Skipped == 1 && File.ReadAllText(Path.Join(to, "keep.txt")) == "old",
            "Update newer replaced a newer destination.");

        var attributes = Path.Join(to, "attributes.txt");
        File.SetAttributes(attributes, FileAttributes.Hidden);
        File.SetAttributes(protectedPath, protection);
        var copy = operations.StartCopy(new(from, to, TransferEntries("answer.txt", "changed.txt", "protected.txt", "attributes.txt"),
            ExistingFiles.Ask), deadline.Token);
        var progress = await WaitForTransferAsync(copy, state => state.Questions.Count == 4, deadline.Token);
        var changed = Path.Join(to, "changed.txt");
        var modified = File.GetLastWriteTimeUtc(changed);
        File.Move(changed, Path.Join(to, "original.txt"));
        File.WriteAllText(changed, "new");
        File.SetLastWriteTimeUtc(changed, modified);
        File.SetAttributes(attributes, FileAttributes.Hidden | FileAttributes.System);
        foreach (var question in progress.Questions.Values)
        {
            var expected = question.Destination == attributes ? FileAttributes.Hidden :
                question.Destination == protectedPath ? protection : 0;
            Check(question.ProtectedAttributes == expected,
                "The replacement question omitted or invented protected attributes.");
            Check(question.CanReplace && copy.Answer(question.QuestionId, TransferDecision.Replace), "Replace was not accepted.");
        }

        var report = await copy.Completion.WaitAsync(deadline.Token);
        Check(report.Counts is { Completed: 2, Skipped: 0 } &&
              report.Details.Count(item => item is TransferItem.Edit { Outcome: EntryEditOutcome.DestinationChanged }) == 2 &&
              File.ReadAllText(Path.Join(to, "answer.txt")) == "new data" && File.ReadAllText(changed) == "new" &&
              File.ReadAllText(protectedPath) == "new data" && File.ReadAllText(attributes) == "old" &&
              File.ReadAllText(Path.Join(to, "original.txt")) == "old" &&
              File.Exists(Path.Join(from, "answer.txt")), "Replace wrote through a stale question or removed a Copy source.");
    }
    finally
    {
        deadline.Cancel();
        if (File.Exists(protectedPath))
            File.SetAttributes(protectedPath, FileAttributes.Normal);
        root.Delete(recursive: true);
    }
}

static async Task CheckMissingDestinationAsync()
{
    var root = Directory.CreateTempSubdirectory("pSyCo-MissingDestination-");
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
    var queue = new OperationQueue();
    var operations = new FileOperations(queue, deleteWorkers: 1);
    try
    {
        var from = root.CreateSubdirectory("source");
        var selectedFolder = from.CreateSubdirectory("tree");
        var target = Path.Join(root.FullName, "new", "nested");
        File.WriteAllBytes(Path.Join(from.FullName, "copy.bin"), [1]);
        File.WriteAllBytes(Path.Join(from.FullName, "move.bin"), [2]);
        using var rootHandle = ((EntryOpen.Opened)EntryHandle.OpenParent(root.FullName)).Entry;
        var volume = OperationVolume.Read(rootHandle) ?? throw new InvalidOperationException("Could not identify the fixture volume.");
        var blocked = queue.Enqueue(OperationLane.Transfers, volume.Devices);

        var copy = operations.StartCopy(new(from.FullName, target, TransferEntries("copy.bin"), ExistingFiles.Skip), deadline.Token);
        var move = operations.StartMove(new(from.FullName, target, TransferEntries("move.bin"), ExistingFiles.Skip), deadline.Token);
        try
        {
            while (true)
            {
                var observed = operations.ReadQueue();
                if (observed.Turns.Count(turn => (turn.Id == copy.Id || turn.Id == move.Id) && turn.Mode == TurnMode.Waiting) == 2)
                    break;
                Check(!copy.Completion.IsCompleted && !move.Completion.IsCompleted, "A transfer finished before destination admission.");
                await operations.WaitForQueueChangeAsync(observed.Sequence, deadline.Token);
            }
            Check(!Directory.Exists(Path.GetDirectoryName(target)), "Transfer preparation created a folder before disk admission.");
        }
        finally
        {
            queue.CompleteWork(blocked);
        }

        var reports = await Task.WhenAll(copy.Completion, move.Completion).WaitAsync(deadline.Token);
        Check(reports.All(static report => report is { Stopped: false, PreparationFailure: null, Counts.Completed: 1 }) &&
            File.ReadAllBytes(Path.Join(target, "copy.bin")) is [1] && File.ReadAllBytes(Path.Join(target, "move.bin")) is [2] &&
            !File.Exists(Path.Join(from.FullName, "move.bin")), "Copy and Move could not share the newly created destination.");

        var inside = Path.Join(selectedFolder.FullName, "new");
        var folder = new FolderEntry(selectedFolder.Name, FileAttributes.Directory, null, null);
        var refused = await operations.StartCopy(new(from.FullName, inside, [folder], ExistingFiles.Skip), deadline.Token)
            .Completion.WaitAsync(deadline.Token);
        Check(refused.PreparationFailure is EntryEditOutcome.DestinationInsideSource && !Directory.Exists(inside),
            "Copy created a destination inside a selected subtree before rejecting it.");

        var container = Path.Join(root.FullName, "backup", "daily");
        var mirror = await operations.StartMirror(new FolderReference(from.FullName), new TransferDestination.Folder(container), deadline.Token)
            .Completion.WaitAsync(deadline.Token);
        Check(mirror is { PreparationFailure: null, Mirror: { Failure: null, Removed: 0 } } &&
            File.Exists(Path.Join(container, from.Name, "copy.bin")) && !File.Exists(Path.Join(container, "copy.bin")),
            "Mirror failed to create its destination root inside the requested folder.");
    }
    finally
    {
        await operations.ShutdownAsync().WaitAsync(TimeSpan.FromSeconds(10));
        root.Delete(recursive: true);
    }
}

static async Task CheckNamedTransferAsync()
{
    var root = Directory.CreateTempSubdirectory("pSyCo-NamedTransfer-");
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
    var storage = Path.Join(root.FullName, "recovery");
    var operations = (await FileOperations.OpenAsync(storage, cancellationToken: deadline.Token)).Operations;
    try
    {
        var from = root.CreateSubdirectory("source");
        var to = root.CreateSubdirectory("destination");
        var input = Path.Join(from.FullName, "original.bin");
        var target = Path.Join(to.FullName, "new.bin");
        File.WriteAllBytes(input, [1, 2]);

        var intoFolder = new TransferSelection(from.FullName, new TransferDestination.Typed(to.FullName),
            TransferEntries("original.bin"), ExistingFiles.Ask);
        var ordinary = await operations.StartCopy(intoFolder, deadline.Token).Completion.WaitAsync(deadline.Token);
        Check(ordinary.Counts.Completed == 1 && File.ReadAllBytes(Path.Join(to.FullName, "original.bin")) is [1, 2],
            "A typed existing folder did not keep the source name.");

        var nestedTarget = Path.Join(to.FullName, "created", "named.bin");
        var renamed = await operations.StartCopy(intoFolder with { Destination = new TransferDestination.Typed(nestedTarget) },
            deadline.Token).Completion.WaitAsync(deadline.Token);
        Check(renamed.Counts.Completed == 1 && File.ReadAllBytes(nestedTarget) is [1, 2] &&
            !Directory.Exists(nestedTarget), "Copy treated a new item name as a folder or failed to create its parent.");

        var photographed = from.CreateSubdirectory("Photos");
        File.WriteAllBytes(Path.Join(photographed.FullName, "photo.bin"), [3]);
        var caseName = Path.Join(from.FullName, "photos");
        var moved = await operations.StartMove(new(from.FullName, new TransferDestination.Typed(caseName),
            [new FolderEntry("Photos", FileAttributes.Directory, null, null)], ExistingFiles.Ask), deadline.Token)
            .Completion.WaitAsync(deadline.Token);
        Check(moved.Counts.Completed == 1 && from.GetDirectories().Single().Name == "photos" &&
            File.ReadAllBytes(Path.Join(caseName, "photo.bin")) is [3], "Move entered the folder or lost a case-only rename.");

        File.WriteAllBytes(target, [4]);
        var named = operations.StartCopy(intoFolder with { Destination = new TransferDestination.Typed(target) }, deadline.Token);
        var waiting = await WaitForTransferAsync(named, static progress => progress.Questions.Count == 1, deadline.Token);
        var overlap = await operations.ReviewDeleteAsync(new FolderReference(to.FullName),
            TransferEntries("original.bin", "new.bin"), deadline.Token);
        Check(waiting.Questions.Values.Single().Destination == target &&
            overlap is { SelectedEntries: 1, Transfers: [{ SelectedEntries: 1 }] } && overlap.Transfers[0].Destination == target,
            "The conflict or Delete review associated the transfer with the original name instead of the destination name.");
        await named.StopAsync();
        Check((await named.Completion.WaitAsync(deadline.Token)).Stopped, "The named Copy did not stop at its unanswered question.");

        var saved = (await operations.ReadInterruptedOperationsAsync(deadline.Token)).Operations.Single();
        Check(saved is { Filter: null } && saved.Destination == target,
            "Recovery did not retain the resolved destination name, or named a filter the Copy does not have.");
        var continued = operations.ContinueTransfer(saved, deadline.Token);
        var question = (await WaitForTransferAsync(continued, static progress => progress.Questions.Count == 1, deadline.Token))
            .Questions.Values.Single();
        Check(question.Destination == target && continued.Answer(question.QuestionId, TransferDecision.KeepBoth),
            "Continue did not restore the named destination and its conflict.");
        var completed = await continued.Completion.WaitAsync(deadline.Token);
        Check(completed.Counts.Completed == 1 && File.ReadAllBytes(target) is [4] &&
            File.ReadAllBytes(Path.Join(to.FullName, "new (2).bin")) is [1, 2] &&
            !File.Exists(Path.Join(to.FullName, "original (2).bin")) && File.Exists(input),
            "Keep both numbered the wrong name or replaced a source or destination file.");
    }
    finally
    {
        await operations.ShutdownAsync().WaitAsync(TimeSpan.FromSeconds(10));
        root.Delete(recursive: true);
    }
}

static async Task CheckSyncAsync()
{
    var root = Directory.CreateTempSubdirectory("pSyCo-Sync-");
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
    try
    {
        var from = root.CreateSubdirectory("source");
        var to = root.CreateSubdirectory("destination");
        from.CreateSubdirectory("nested").CreateSubdirectory("empty");
        to.CreateSubdirectory("different-kind");
        File.WriteAllText(Path.Join(from.FullName, "different-kind"), "source file");
        File.WriteAllText(Path.Join(from.FullName, "ready.txt"), "new file");
        File.WriteAllText(Path.Join(from.FullName, "update.txt"), "new contents");
        File.WriteAllText(Path.Join(to.FullName, "update.txt"), "old");
        File.SetAttributes(Path.Join(to.FullName, "update.txt"), FileAttributes.Hidden);
        File.WriteAllText(Path.Join(to.FullName, "keep.txt"), "destination only");
        var operations = new FileOperations();

        var sync = operations.StartSync(from.FullName, to.FullName, deadline.Token);
        var waiting = await WaitForTransferAsync(sync, static progress => progress is { Counts.Completed: 3, Questions.Count: 1 }, deadline.Token);
        var question = waiting.Questions.Values.Single();
        Check(question is { CanReplace: true, ProtectedAttributes: FileAttributes.Hidden } &&
            File.ReadAllText(Path.Join(to.FullName, "update.txt")) == "old" &&
            File.ReadAllText(Path.Join(to.FullName, "ready.txt")) == "new file" &&
            sync.Answer(question.QuestionId, TransferDecision.Replace), "Sync did not set aside just the protected replacement.");
        var report = await sync.Completion.WaitAsync(deadline.Token);
        Check(report is { Stopped: false, PreparationFailure: null, Counts.Completed: 4,
                  Details: [TransferItem.Conflict { Reason: TransferConflict.DifferentKind }] } &&
              File.ReadAllText(Path.Join(to.FullName, "ready.txt")) == "new file" &&
              File.ReadAllText(Path.Join(to.FullName, "update.txt")) == "new contents" &&
              File.ReadAllText(Path.Join(to.FullName, "keep.txt")) == "destination only" &&
              Directory.Exists(Path.Join(to.FullName, "nested", "empty")) && Directory.Exists(Path.Join(to.FullName, "different-kind")),
            "Sync lost a ready entry, an empty folder or a destination-only entry, or overwrote a conflict.");

        var overlap = await operations.StartSync(from.FullName, Path.Join(from.FullName, "nested"), deadline.Token)
            .Completion.WaitAsync(deadline.Token);
        Check(overlap is { PreparationFailure: EntryEditOutcome.DestinationInsideSource, Counts.Completed: 0 } &&
              !File.Exists(Path.Join(from.FullName, "nested", "ready.txt")), "Sync started writing inside its source.");
    }
    finally
    {
        root.Delete(recursive: true);
    }
}

static async Task CheckMirrorReviewAsync()
{
    var root = Directory.CreateTempSubdirectory("pSyCo-MirrorReview-");
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
    try
    {
        var from = root.CreateSubdirectory("source");
        var to = root.CreateSubdirectory("destination");
        var sourceCommon = from.CreateSubdirectory("common");
        var targetCommon = to.CreateSubdirectory("common");
        File.WriteAllBytes(Path.Join(sourceCommon.FullName, "shared.bin"), [1]);
        File.WriteAllBytes(Path.Join(sourceCommon.FullName, "copy.bin"), [2]);
        File.WriteAllBytes(Path.Join(targetCommon.FullName, "shared.bin"), [3]);
        File.WriteAllBytes(Path.Join(targetCommon.FullName, "extra.bin"), [4, 5]);
        var former = to.CreateSubdirectory("former");
        File.WriteAllBytes(Path.Join(former.FullName, "child.bin"), [6, 7, 8]);
        former.CreateSubdirectory("empty");

        var operations = new FileOperations();
        var outcome = await operations.ReviewMirrorAsync(from.FullName, to.FullName, deadline.Token).WaitAsync(deadline.Token);
        using var review = outcome as MirrorReviewOutcome.Available
            ?? throw new InvalidOperationException($"Expected a Mirror review, received {outcome.GetType().Name}.");
        Check(review.Tally is { Files: 2, Folders: 2, Bytes: 5 } &&
              File.Exists(Path.Join(former.FullName, "child.bin")) && !File.Exists(Path.Join(targetCommon.FullName, "copy.bin")),
            "Mirror review miscounted destination-only entries or changed either tree.");

        using var source = ((EntryOpen.Opened)EntryHandle.OpenParent(from.FullName, EntryAccess.Traverse)).Entry;
        using var destination = ((EntryOpen.Opened)EntryHandle.OpenParent(to.FullName, EntryAccess.Traverse)).Entry;
        Check(source.ReadIdentity(out var sourceId) == 0 && review.Source == new TransferRoot(from.FullName, sourceId) &&
              destination.ReadIdentity(out var destinationId) == 0 && review.Destination == new TransferRoot(to.FullName, destinationId),
            "Mirror review lost the roots it compared.");

        var entries = review.ReadCandidates().ToArray();
        var paths = entries.Select(entry => entry.RelativePath).ToArray();
        var folder = Array.IndexOf(paths, "former");
        var child = Array.IndexOf(paths, Path.Join("former", "child.bin"));
        var empty = Array.IndexOf(paths, Path.Join("former", "empty"));
        Check(paths.Length == 4 && paths.Contains(Path.Join("common", "extra.bin")) &&
              child >= 0 && child < folder && empty >= 0 && empty < folder,
            "Mirror review omitted a candidate or offered a folder before its descendants.");

        using var branch = ((EntryOpen.Opened)destination.OpenChild("former", EntryAccess.Traverse)).Entry;
        using var retained = ((EntryOpen.Opened)branch.OpenChild("child.bin", EntryAccess.Inspect)).Entry;
        Check(retained.ReadTransferEntry("child.bin", out var metadata, out var tag) == 0 &&
              entries[child] == new MirrorEntry(paths[child], Identity: null, tag, metadata.Size, metadata.Modified),
            "Mirror review lost the reviewed file's kind, size or date.");
        File.WriteAllBytes(Path.Join(former.FullName, "child.bin"), [0]);
        Check(review.ReadCandidates().SequenceEqual(entries), "Reading the review replaced its captured entries with live data.");

        File.WriteAllBytes(Path.Join(from.FullName, "former"), [0]);
        var conflict = await operations.ReviewMirrorAsync(from.FullName, to.FullName, deadline.Token).WaitAsync(deadline.Token);
        using var unexpectedConflictReview = conflict as MirrorReviewOutcome.Available;
        Check(conflict is MirrorReviewOutcome.Unavailable { Reason: EntryEditOutcome.UnresolvedPath unresolved } &&
              unresolved.Path == former.FullName,
            "Mirror review offered a partial comparison after a kind conflict, or did not name the entry.");
        var overlap = await operations.ReviewMirrorAsync(to.FullName, former.FullName, deadline.Token).WaitAsync(deadline.Token);
        using var unexpectedOverlapReview = overlap as MirrorReviewOutcome.Available;
        Check(overlap is MirrorReviewOutcome.Unavailable { Reason: EntryEditOutcome.DestinationInsideSource },
            "Mirror review accepted overlapping roots.");
    }
    finally
    {
        root.Delete(recursive: true);
    }
}

static async Task CheckMirrorCleanupAsync()
{
    var root = Directory.CreateTempSubdirectory("pSyCo-MirrorCleanup-");
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
    string? protectedFile = null;
    try
    {
        var from = root.CreateSubdirectory("source");
        var to = root.CreateSubdirectory("destination");
        var removable = to.CreateSubdirectory("removable");
        File.WriteAllBytes(Path.Join(removable.FullName, "extra.bin"), [0]);
        var filled = to.CreateSubdirectory("filled");
        var lateChild = Path.Join(filled.FullName, "late.bin");
        var modified = Path.Join(to.FullName, "modified.bin");
        var nowShared = Path.Join(to.FullName, "now-shared.bin");
        var newlyProtected = Path.Join(to.FullName, "newly-protected.bin");
        protectedFile = Path.Join(to.FullName, "protected.bin");
        foreach (var file in new[] { modified, nowShared, newlyProtected, protectedFile })
            File.WriteAllBytes(file, [1]);
        const FileAttributes protection = FileAttributes.ReadOnly | FileAttributes.Hidden;
        File.SetAttributes(protectedFile, protection);

        var operations = new FileOperations();
        var required = from.CreateSubdirectory("required");
        var requiredSource = Path.Join(required.FullName, "copy.bin");
        var requiredOutput = Path.Join(to.FullName, "required", "copy.bin");
        File.WriteAllBytes(requiredSource, [3, 4]);
        var currentSource = Path.Join(from.FullName, "current.bin");
        var currentOutput = Path.Join(to.FullName, "current.bin");
        File.WriteAllBytes(currentSource, [5]);
        File.Copy(currentSource, currentOutput);
        File.SetLastWriteTimeUtc(currentOutput, File.GetLastWriteTimeUtc(currentSource));

        using var outputs = new MirrorOutputs();
        var transfer = await operations.StartSync(from.FullName, to.FullName, outputs, deadline.Token)
            .Completion.WaitAsync(deadline.Token);
        Check(outputs.Complete && transfer.Counts is { Completed: 2, AlreadyCurrent: 1 } &&
              outputs.Read().Count() == 2, "Sync did not retain exactly the outputs that it wrote.");

        var outcome = await operations.ReviewMirrorAsync(from.FullName, to.FullName, deadline.Token).WaitAsync(deadline.Token);
        using var review = outcome as MirrorReviewOutcome.Available
            ?? throw new InvalidOperationException($"Expected a Mirror review, received {outcome.GetType().Name}.");
        Check(review.Tally.ProtectedAttributes == protection, "Mirror review omitted the observed protection.");

        var heldOutput = Path.Join(root.FullName, "held-output.bin");
        File.Move(requiredOutput, heldOutput);
        using (var blocked = new MirrorCleanup(review, outputs))
        {
            Verify(blocked, deadline.Token);
            Check(blocked.VerificationFailure == new EntryEditOutcome.DestinationChanged(requiredOutput) &&
                  Directory.Exists(removable.FullName), "Mirror allowed cleanup with a required output missing.");
            CheckCleanupRefused(blocked, deadline.Token);
        }
        File.Move(heldOutput, requiredOutput);

        var heldSource = Path.Join(root.FullName, "held-source.bin");
        File.Move(requiredSource, heldSource);
        File.Copy(heldSource, requiredSource);
        File.SetLastWriteTimeUtc(requiredSource, File.GetLastWriteTimeUtc(heldSource));
        using (var blocked = new MirrorCleanup(review, outputs))
        {
            Verify(blocked, deadline.Token);
            Check(blocked.VerificationFailure == new EntryEditOutcome.SourceChanged(requiredSource) &&
                  Directory.Exists(removable.FullName), "Mirror accepted a replacement source with the original metadata.");
            CheckCleanupRefused(blocked, deadline.Token);
        }
        File.Delete(requiredSource);
        File.Move(heldSource, requiredSource);

        File.WriteAllBytes(lateChild, [2]);
        File.WriteAllBytes(modified, [2, 3]);
        File.WriteAllBytes(Path.Join(from.FullName, "now-shared.bin"), [1]);
        File.SetAttributes(newlyProtected, FileAttributes.System);

        using (var cleanup = new MirrorCleanup(review, outputs))
        {
            Verify(cleanup, deadline.Token);
            Check(cleanup.VerificationFailure is null, "Mirror refused the unchanged required outputs.");
            var outcomes = new List<EntryEditOutcome>();
            while (cleanup.RemoveNext(deadline.Token) is MirrorCleanupStep.Entries entries)
                outcomes.AddRange(entries.Outcomes);
            Check(outcomes.Count == 7 && outcomes.Count(entry => entry is EntryEditOutcome.Applied) == 3 &&
                  !Directory.Exists(removable.FullName), "Mirror cleanup did not remove an unchanged branch children first.");
            Check(outcomes.Contains(new EntryEditOutcome.DestinationChanged(modified)) && File.Exists(modified),
                "Mirror cleanup removed a modified entry.");
            Check(outcomes.Contains(new EntryEditOutcome.SourceChanged(Path.Join(from.FullName, "now-shared.bin"))) &&
                  File.Exists(nowShared), "Mirror cleanup removed an entry that now exists on the source.");
            Check(outcomes.Contains(new EntryEditOutcome.Applied(protectedFile)) && !File.Exists(protectedFile) &&
                  outcomes.Contains(new EntryEditOutcome.DestinationChanged(newlyProtected)) &&
                  File.Exists(newlyProtected) && File.Exists(lateChild),
                "Mirror did not distinguish the reviewed protected file from changed or unreviewed entries.");
        }

        // Stop comes while several extras are deleted at once.
        for (var index = 0; index < 100; index++)
            File.WriteAllBytes(Path.Join(to.FullName, $"many{index:D2}.bin"), [1]);
        File.Delete(Path.Join(from.FullName, "now-shared.bin"));
        using (var many = await operations.ReviewMirrorAsync(from.FullName, to.FullName, deadline.Token).WaitAsync(deadline.Token)
                   as MirrorReviewOutcome.Available ?? throw new InvalidOperationException("Expected a second Mirror review."))
        using (var stopping = new CancellationTokenSource())
        using (var stopped = new MirrorCleanup(many, outputs, progressed: () =>
               {
                   if (Directory.GetFiles(to.FullName, "many*").Length < 100)
                       stopping.Cancel();
               }))
        {
            Verify(stopped, deadline.Token);
            var removed = 0;
            while (!stopping.IsCancellationRequested && stopped.RemoveNext(stopping.Token) is MirrorCleanupStep.Entries entries)
                removed += entries.Outcomes.Count(static outcome => outcome is EntryEditOutcome.Applied { Path: var path } && path.Contains("many"));
            var left = Directory.GetFiles(to.FullName, "many*").Length;
            Check(left < 100 && removed == 100 - left, $"A stopped Mirror cleanup lost its results: {removed} removed, {left} left.");
        }
        File.WriteAllBytes(Path.Join(from.FullName, "now-shared.bin"), [1]);
        File.WriteAllBytes(nowShared, [1]);

        using var stale = new MirrorCleanup(review, outputs);
        Verify(stale, deadline.Token);
        Check(stale.VerificationFailure is null, "Mirror refused the required outputs before the source root changed.");
        Directory.Move(from.FullName, Path.Join(root.FullName, "original-source"));
        root.CreateSubdirectory("source");
        Check(stale.RemoveNext(deadline.Token) is MirrorCleanupStep.RootUnavailable &&
              stale.RemoveNext(deadline.Token) is MirrorCleanupStep.Complete && File.Exists(nowShared),
            "Mirror cleanup continued after a reviewed root was replaced.");
    }
    finally
    {
        if (protectedFile is not null && File.Exists(protectedFile))
            File.SetAttributes(protectedFile, FileAttributes.Normal);
        root.Delete(recursive: true);
    }

    static void Verify(MirrorCleanup cleanup, CancellationToken token)
    {
        while (cleanup.VerifyNext(token))
        {
        }
    }

    static void CheckCleanupRefused(MirrorCleanup cleanup, CancellationToken token)
    {
        try
        {
            cleanup.RemoveNext(token);
        }
        catch (InvalidOperationException)
        {
            return;
        }
        throw new InvalidOperationException("Mirror cleanup ran without verified output.");
    }
}

static async Task CheckMirrorOperationAsync()
{
    var root = Directory.CreateTempSubdirectory("pSyCo-MirrorOperation-");
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
    try
    {
        var from = root.CreateSubdirectory("source");
        var to = root.CreateSubdirectory("destination");
        var anotherSource = root.CreateSubdirectory("another-source");
        var anotherDestination = root.CreateSubdirectory("another-destination");
        File.WriteAllBytes(Path.Join(from.FullName, "copy.bin"), [1, 2, 3]);
        File.WriteAllBytes(Path.Join(anotherSource.FullName, "second.bin"), [4]);
        var extra = Path.Join(to.FullName, "extra.bin");
        File.WriteAllBytes(extra, [5, 6]);
        File.SetAttributes(extra, FileAttributes.Hidden | FileAttributes.System);
        var operations = new FileOperations();

        using var listedFolder = ((EntryOpen.Opened)EntryHandle.OpenParent(from.FullName)).Entry;
        var volume = listedFolder.ReadVolumeGuid() ?? throw new InvalidOperationException("Could not identify the fixture volume.");
        Check(listedFolder.ReadIdentity(out var identity) == 0, "Could not identify the listed folder.");
        var stale = new FolderReference(from.FullName, new FileIdentity(volume, identity.FileId ^ (UInt128)1));
        var staleMirror = operations.StartMirror(stale, to.FullName, deadline.Token);
        var staleSync = operations.StartSync(stale, to.FullName, deadline.Token);
        var refused = await Task.WhenAll(staleMirror.Completion, staleSync.Completion).WaitAsync(deadline.Token);
        Check(refused.All(static report => report.PreparationFailure is EntryEditOutcome.SourceChanged) &&
              staleMirror.ReadProgress().Progress.MirrorQuestion is null && !File.Exists(Path.Join(to.FullName, "copy.bin")) &&
              File.Exists(extra), "Sync or Mirror acted on a folder which no longer matched the captured identity.");

        var keep = operations.StartMirror(from.FullName, to.FullName, deadline.Token);
        var question = await ReadQuestionAsync(keep, deadline.Token);
        Check(question == new MirrorQuestion(from.FullName, to.FullName,
            new MirrorTally(1, 0, 2) { ProtectedAttributes = FileAttributes.Hidden | FileAttributes.System }),
            "Mirror offered incorrect scope or counts.");
        var second = await operations.StartSync(anotherSource.FullName, anotherDestination.FullName, deadline.Token)
            .Completion.WaitAsync(deadline.Token);
        Check(second.Counts.Completed == 1 && File.Exists(Path.Join(to.FullName, "copy.bin")) &&
              File.Exists(extra) && keep.ReadProgress().Progress is { MirrorCleanup: null, MirrorQuestion: var waiting } &&
              waiting == question,
            "Mirror waited for consent before copying or held the transfer lane while waiting.");
        Check(keep.Answer(MirrorDecision.KeepThem) && !keep.Answer(MirrorDecision.DeleteThem),
            "Mirror accepted a second answer to an answered question.");
        var kept = await keep.Completion.WaitAsync(deadline.Token);
        Check(kept is { Stopped: false, Mirror: { Removed: 0, Failure: null } } && File.Exists(extra) &&
              keep.ReadProgress().Progress.MirrorCleanup is null,
            "Keep them did not finish as Sync.");

        var changedExtra = Path.Join(to.FullName, "changed-extra.bin");
        File.WriteAllBytes(changedExtra, [7]);
        var nestedSource = from.CreateSubdirectory("nested");
        var nestedTarget = to.CreateSubdirectory("nested");
        var protectedTarget = Path.Join(nestedTarget.FullName, "protected.bin");
        File.WriteAllBytes(Path.Join(nestedSource.FullName, "protected.bin"), [1, 2, 3]);
        File.WriteAllBytes(protectedTarget, [0]);
        File.SetAttributes(protectedTarget, FileAttributes.Hidden);
        File.WriteAllBytes(Path.Join(from.FullName, "ready.bin"), [9]);
        var delete = operations.StartMirror(from.FullName, to.FullName, deadline.Token);
        var pending = await WaitForTransferAsync(delete, static progress => progress is
            { Counts.Completed: 1, Questions.Count: 1, MirrorQuestion.Tally: { Files: 2, Folders: 0 } }, deadline.Token);
        var replace = pending.Questions.Values.Single();
        File.WriteAllBytes(changedExtra, [8, 9]);
        Check(delete.Answer(MirrorDecision.DeleteThem), "Mirror refused current deletion consent.");
        Check(replace is { CanReplace: true, ProtectedAttributes: FileAttributes.Hidden } &&
            File.Exists(extra) && File.Exists(Path.Join(to.FullName, "ready.bin")) && File.ReadAllBytes(protectedTarget) is [0] &&
            delete.ReadProgress().Progress.MirrorCleanup is null && delete.Answer(replace.QuestionId, TransferDecision.Replace),
            "Mirror waited to copy a ready file or started cleanup before the protected replacement.");
        var removed = await delete.Completion.WaitAsync(deadline.Token);
        Check(removed is { Stopped: false, Mirror: { Removed: 1, Refusals: [EntryEditOutcome.DestinationChanged], Failure: null } } &&
              delete.ReadProgress().Progress is { MirrorCleanup: { Planned: 2, Processed: 2, Removed: 1 } } &&
              !File.Exists(extra) && File.Exists(changedExtra) && File.ReadAllBytes(protectedTarget) is [1, 2, 3],
            "Mirror did not count a refused candidate as checked while preserving it and removing the unchanged extra.");
        File.Delete(changedExtra);

        var empty = operations.StartMirror(from.FullName, to.FullName, deadline.Token);
        var emptyReport = await empty.Completion.WaitAsync(deadline.Token);
        Check(emptyReport.Mirror is { Reviewed: { Files: 0, Folders: 0 }, Removed: 0 } &&
              empty.ReadProgress().Progress.MirrorQuestion is null, "Mirror asked about an empty review.");

        File.WriteAllBytes(extra, [7]);
        var cancel = operations.StartMirror(from.FullName, to.FullName, deadline.Token);
        await ReadQuestionAsync(cancel, deadline.Token);
        Check(cancel.Answer(MirrorDecision.CancelMirror), "Mirror refused Cancel Mirror.");
        Check((await cancel.Completion.WaitAsync(deadline.Token)).Stopped && File.Exists(extra),
            "Cancel Mirror did not stop without removing the extra.");

        var stop = operations.StartMirror(from.FullName, to.FullName, deadline.Token);
        await ReadQuestionAsync(stop, deadline.Token);
        await stop.StopAsync();
        Check((await stop.Completion.WaitAsync(deadline.Token)).Stopped && File.Exists(extra) &&
              stop.ReadProgress().Progress.MirrorQuestion is null && !stop.Answer(MirrorDecision.DeleteThem),
            "Stop left a Mirror question open or allowed a late answer.");

        File.WriteAllBytes(Path.Join(nestedSource.FullName, "protected.bin"), [4, 5]);
        File.SetAttributes(protectedTarget, FileAttributes.Hidden);
        var numbered = operations.StartMirror(from.FullName, to.FullName, deadline.Token);
        pending = await WaitForTransferAsync(numbered, static progress => progress is
            { Questions.Count: 1, MirrorQuestion.Tally.Files: 1 }, deadline.Token);
        Check(numbered.Answer(MirrorDecision.DeleteThem) && numbered.Answer(pending.Questions.Keys.Single(), TransferDecision.KeepBoth),
            "Mirror refused an answer to a pending question.");
        var unresolved = await numbered.Completion.WaitAsync(deadline.Token);
        Check(unresolved.Mirror is { Removed: 0, Failure: EntryEditOutcome.DestinationChanged } && File.Exists(extra) &&
            File.ReadAllBytes(protectedTarget) is [1, 2, 3] &&
            File.ReadAllBytes(Path.Join(nestedTarget.FullName, "protected (2).bin")) is [4, 5],
            "Mirror treated a numbered copy as an updated destination and allowed cleanup.");
    }
    finally
    {
        deadline.Cancel();
        root.Delete(recursive: true);
    }

    static async Task<MirrorQuestion> ReadQuestionAsync(MirrorOperation operation, CancellationToken token)
    {
        while (true)
        {
            var observed = operation.ReadProgress();
            if (observed.Progress.MirrorQuestion is { } question)
                return question;
            if (observed.Ended)
                throw new InvalidOperationException("Mirror ended before asking about its extras.");
            await operation.WaitForProgressAsync(observed, token);
        }
    }
}

static async Task CheckTransferRecoveryAsync()
{
    var root = Directory.CreateTempSubdirectory("pSyCo-FolderRecovery-");
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
    try
    {
        var from = root.CreateSubdirectory("source");
        var to = root.CreateSubdirectory("destination");
        var storage = Path.Join(root.FullName, "recovery");
        var operations = (await FileOperations.OpenAsync(storage, cancellationToken: deadline.Token)).Operations;
        var file = Path.Join(from.FullName, "copy.bin");
        var copied = Path.Join(to.FullName, "copy.bin");
        var extra = Path.Join(to.FullName, "extra.bin");
        File.WriteAllBytes(file, [1, 2, 3]);
        File.WriteAllBytes(extra, [4]);

        var otherSession = (await FileOperations.OpenAsync(storage, cancellationToken: deadline.Token)).Operations;
        var mirror = operations.StartMirror(from.FullName, to.FullName, deadline.Token);
        while (true)
        {
            var observed = mirror.ReadProgress();
            if (observed.Progress is { Counts.Completed: 1, MirrorQuestion: not null })
                break;
            Check(!observed.Ended, "The tracked Mirror ended before copying and asking.");
            await mirror.WaitForProgressAsync(observed, deadline.Token);
        }
        var active = await otherSession.ReadInterruptedOperationsAsync(deadline.Token);
        Check(active is { Operations.IsEmpty: true, Issues.IsEmpty: true },
            "A second session offered a folder transfer that was still running.");

        await mirror.StopAsync();
        Check((await mirror.Completion.WaitAsync(deadline.Token)).Stopped && File.Exists(copied),
            "Stopping Mirror lost its finished copy.");
        var malformed = Guid.NewGuid();
        File.WriteAllBytes(Path.Join(storage, malformed.ToString("N") + ".transfer"), [1, 2]);
        File.WriteAllBytes(Path.Join(storage, Guid.NewGuid().ToString("N") + ".pending"), [1]);
        var restored = await otherSession.ReadInterruptedOperationsAsync(deadline.Token);
        var interrupted = restored.Operations.Single();
        Check(interrupted is { Kind: FileOperationKind.Mirror } && interrupted.Source == from.FullName &&
              interrupted.Destination == to.FullName && restored.Issues is [{ Id: var failed }] && failed == malformed &&
              File.Exists(extra), "Recovery lost the Mirror intent, hid a corrupt record or changed the destination.");

        var hiddenRoot = Path.Join(root.FullName, "original-destination");
        Directory.Move(to.FullName, hiddenRoot);
        var missing = await otherSession.ContinueTransfer(interrupted, deadline.Token).Completion.WaitAsync(deadline.Token);
        Check(missing.PreparationFailure is not null && !Directory.Exists(to.FullName),
            "Continue created a new root after losing the destination recorded for recovery.");
        Directory.CreateDirectory(to.FullName);
        var moved = await otherSession.ContinueTransfer(interrupted, deadline.Token).Completion.WaitAsync(deadline.Token);
        Check(moved.PreparationFailure is EntryEditOutcome.DestinationChanged && !File.Exists(copied),
            "Continue wrote to a replacement destination root.");
        Directory.Delete(to.FullName);
        Directory.Move(hiddenRoot, to.FullName);

        var timestamp = File.GetLastWriteTimeUtc(copied);
        File.WriteAllBytes(copied, [1, 0, 0]);
        File.SetLastWriteTimeUtc(copied, timestamp);
        var mismatch = (MirrorOperation)otherSession.ContinueTransfer(interrupted, deadline.Token);
        await AnswerWhenAskedAsync(mismatch, MirrorDecision.DeleteThem, deadline.Token);
        var conflicted = await mismatch.Completion.WaitAsync(deadline.Token);
        Check(conflicted.Details.Any(item => item is TransferItem.Conflict { Reason: TransferConflict.ContentMismatch }) &&
              File.Exists(extra) && File.ReadAllBytes(copied).SequenceEqual(new byte[] { 1, 0, 0 }),
            "Continue trusted matching size and date or removed an extra after an unresolved output.");

        File.WriteAllBytes(copied, [1, 2, 3]);
        File.SetLastWriteTimeUtc(copied, timestamp);
        if (new DriveInfo(Path.GetPathRoot(root.FullName)!).DriveFormat == "NTFS")
        {
            var zone = WindowsPath.Extend(file) + ":Zone.Identifier";
            File.WriteAllText(zone, "[ZoneTransfer]\r\nZoneId=3\r\n");
            File.SetLastWriteTimeUtc(file, timestamp);
            var missingStream = (MirrorOperation)otherSession.ContinueTransfer(interrupted, deadline.Token);
            await AnswerWhenAskedAsync(missingStream, MirrorDecision.DeleteThem, deadline.Token);
            var unverified = await missingStream.Completion.WaitAsync(deadline.Token);
            Check(unverified.Details is [{ } issue] && issue is TransferItem.Conflict { Reason: TransferConflict.UnverifiedContent } &&
                  unverified.Counts.AlreadyCurrent == 0 && File.Exists(extra),
                "Continued Mirror accepted matching main bytes while the copy lacked the source's alternate stream.");
            File.Delete(zone);
            File.SetLastWriteTimeUtc(file, timestamp);
        }

        var resumed = (MirrorOperation)otherSession.ContinueTransfer(interrupted, deadline.Token);
        while (true)
        {
            var observed = resumed.ReadProgress();
            if (observed.Progress.MirrorQuestion is not null)
                break;
            Check(!observed.Ended, "Continued Mirror ended without asking its fresh question.");
            await resumed.WaitForProgressAsync(observed, deadline.Token);
        }
        Check(File.Exists(extra) && await operations.DismissOperationAsync(interrupted.Id, deadline.Token) == InterruptedDismissal.InUse,
            "Continue reused deletion consent or released its claim while awaiting an answer.");
        var duplicate = await operations.ContinueTransfer(interrupted, deadline.Token).Completion.WaitAsync(deadline.Token);
        Check(duplicate.PreparationFailure is EntryEditOutcome.RecoveryFailed && File.Exists(extra),
            "Two sessions continued the same recovery record.");
        Check(resumed.Answer(MirrorDecision.KeepThem), "Continued Mirror rejected a fresh answer.");
        var continued = await resumed.Completion.WaitAsync(deadline.Token);
        Check(continued is { Stopped: false, Counts.AlreadyCurrent: 1, Mirror: { Removed: 0, Failure: null } } &&
              await operations.DismissOperationAsync(interrupted.Id, deadline.Token) == InterruptedDismissal.Missing && File.Exists(extra),
            "Successful Continue lost the answer or retained its recovery record.");

        Check(await otherSession.DismissOperationAsync(malformed, deadline.Token) == InterruptedDismissal.Dismissed &&
              await otherSession.DismissOperationAsync(malformed, deadline.Token) == InterruptedDismissal.Missing && File.Exists(copied) && File.Exists(extra),
            "Dismiss changed the files or failed to retire the record.");

        File.WriteAllBytes(Path.Join(from.FullName, "another.bin"), [5]);
        var synced = await operations.StartSync(from.FullName, to.FullName, deadline.Token).Completion.WaitAsync(deadline.Token);
        var afterward = await operations.ReadInterruptedOperationsAsync(deadline.Token);
        Check(synced.CompletedAll && afterward.Operations.IsEmpty,
            "A finished Sync left an interrupted record.");

        var overlap = await operations.StartSync(storage, to.FullName, deadline.Token).Completion.WaitAsync(deadline.Token);
        Check(overlap.PreparationFailure is EntryEditOutcome.RecoveryStorageOverlap,
            "A tracked Sync accepted its own recovery directory as a root.");
    }
    finally
    {
        root.Delete(recursive: true);
    }

    static async Task AnswerWhenAskedAsync(MirrorOperation operation, MirrorDecision decision, CancellationToken token)
    {
        while (true)
        {
            var observed = operation.ReadProgress();
            if (observed.Ended || observed.Progress.MirrorQuestion is not null && operation.Answer(decision))
                return;
            await operation.WaitForProgressAsync(observed, token);
        }
    }
}

static async Task CheckOperationShutdownAsync()
{
    var root = Directory.CreateTempSubdirectory("pSyCo-OperationShutdown-");
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
    try
    {
        var source = root.CreateSubdirectory("source").FullName;
        var destination = root.CreateSubdirectory("destination").FullName;
        var storage = Path.Join(root.FullName, "recovery");
        var ready = Path.Join(destination, "ready.bin");
        var conflict = Path.Join(destination, "conflict.bin");
        File.WriteAllBytes(Path.Join(source, "ready.bin"), [1]);
        File.WriteAllBytes(Path.Join(source, "conflict.bin"), [2]);
        File.WriteAllBytes(conflict, [3]);
        var first = await FileOperations.OpenAsync(storage, cancellationToken: deadline.Token);
        Check(first.Interrupted is { Operations.IsEmpty: true, Issues.IsEmpty: true }, "An empty store opened with interrupted work.");
        var operations = first.Operations;
        var request = new TransferSelection(source, destination, TransferEntries("conflict.bin", "ready.bin"), ExistingFiles.Ask);
        var copy = operations.StartCopy(request, deadline.Token);
        await WaitForTransferAsync(copy, static progress => progress is { Counts.Completed: 1, Questions.Count: 1 }, deadline.Token);
        Check(operations.ReadExit() is [{ Id: var id, Kind: FileOperationKind.Copy, HasRecoveryRecord: true }] && id == copy.Id,
            "Exit omitted the Copy that had finished a file while a question was pending.");

        var shutdown = operations.ShutdownAsync();
        Check(ReferenceEquals(shutdown, operations.ShutdownAsync()), "Repeated Exit started another shutdown.");
        try
        {
            operations.StartCopy(request, deadline.Token);
            throw new InvalidOperationException("Exit still accepted new operations.");
        }
        catch (ObjectDisposedException)
        {
        }
        Check(await shutdown.WaitAsync(deadline.Token) && copy.Completion.IsCompletedSuccessfully && (await copy.Completion).Stopped,
            "Exit did not settle an operation waiting for a conflict answer.");
        Check(operations.ReadExit().IsEmpty, "Exit still listed work that had already ended.");

        var reopened = await FileOperations.OpenAsync(storage, cancellationToken: deadline.Token);
        Check(reopened.Interrupted is { Operations: [{ Kind: FileOperationKind.Copy }], Issues.IsEmpty: true } &&
              reopened.Operations.ReadQueue().Turns.IsEmpty && File.ReadAllBytes(ready).SequenceEqual(new byte[] { 1 }) &&
              File.ReadAllBytes(conflict).SequenceEqual(new byte[] { 3 }),
            "Startup lost the interrupted operation, restarted it, or changed a completed file.");
        Check(await reopened.Operations.ShutdownAsync().WaitAsync(deadline.Token), "An idle session did not close.");
    }
    finally
    {
        root.Delete(recursive: true);
    }
}

static async Task CheckSelectionRecoveryAsync()
{
    var root = Directory.CreateTempSubdirectory("pSyCo-SelectionRecovery-");
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
    try
    {
        var from = root.CreateSubdirectory("source");
        var to = root.CreateSubdirectory("destination");
        var storage = Path.Join(root.FullName, "recovery");
        var original = (await FileOperations.OpenAsync(storage, cancellationToken: deadline.Token)).Operations;
        var restarted = (await FileOperations.OpenAsync(storage, cancellationToken: deadline.Token)).Operations;
        File.WriteAllBytes(Path.Join(from.FullName, "ready.bin"), [1]);
        var selected = Path.Join(from.FullName, "conflict.bin");
        File.WriteAllBytes(selected, [2, 3]);
        File.WriteAllBytes(Path.Join(to.FullName, "conflict.bin"), [4]);
        var folders = new Folders(index: null);
        await using var listing = await folders.OpenAsync(from.FullName, deadline.Token);
        var entries = listing.ReadPage(0, FolderListing.PageLimit).Rows.ToArray()
            .Select(static row => row.Entry).OrderByDescending(static row => row.Name).ToImmutableArray();
        Check(entries.Length == 2 && entries.All(static entry => entry.Identity.HasValue), "The fixture did not capture listing identities.");

        var rowsWithoutIdentity = entries.Select(static entry => entry with { Identity = null }).ToImmutableArray();
        var copy = original.StartCopy(new(from.FullName, to.FullName, rowsWithoutIdentity, ExistingFiles.Ask), deadline.Token);
        await WaitForTransferAsync(copy, static progress => progress is { Counts.Completed: 1, Questions.Count: 1 }, deadline.Token);
        var marks = TransferEntries("conflict.bin", "unrelated.bin");
        var sourceOverlap = await original.ReviewDeleteAsync(listing.Reference, marks, deadline.Token);
        Check(sourceOverlap is { SelectedEntries: 1, Transfers: [{ Kind: FileOperationKind.Copy, SelectedEntries: 1 }] } &&
              sourceOverlap.Transfers[0].Transfer == copy.Id,
            "Delete review missed the pending source or counted an unrelated mark.");
        ImmutableArray<FolderEntry> ancestorMarks =
        [
            new("source", FileAttributes.Directory, null, null),
            new("destination", FileAttributes.Directory, null, null),
            new("source-old", FileAttributes.Directory, null, null)
        ];
        var parentOverlap = await original.ReviewDeleteAsync(new(root.FullName), ancestorMarks, deadline.Token);
        Check(parentOverlap is { SelectedEntries: 2, Transfers: [{ SelectedEntries: 2 }] },
            "Delete review missed an ancestor of a transfer path or counted a sibling.");
        await using var ancestor = await folders.OpenAsync(root.FullName, deadline.Token);
        var aliasOfAncestor = ancestor.Reference with { Path = Path.Join(root.FullName, "alias") };
        Check(aliasOfAncestor.ResolvedPath is not null &&
              await original.ReviewDeleteAsync(aliasOfAncestor, ancestorMarks, deadline.Token) is
                  { SelectedEntries: 2, Transfers: [{ SelectedEntries: 2 }] },
            "Delete review could not find the source and destination through the captured ancestor location.");
        var alias = listing.Reference with { Path = Path.Join(root.FullName, "other-path") };
        var replaced = listing.Reference with { Identity = entries[0].Identity };
        Check(alias.Identity.HasValue &&
              await original.ReviewDeleteAsync(alias, marks, deadline.Token) is { SelectedEntries: 1 } &&
              await original.ReviewDeleteAsync(replaced, marks, deadline.Token) is { SelectedEntries: 0 },
            "Delete review missed an aliased folder or matched the path of a replaced folder.");
        await copy.StopAsync();
        Check((await copy.Completion.WaitAsync(deadline.Token)).Stopped, "The tracked Copy did not stop.");
        Check(await original.ReviewDeleteAsync(listing.Reference, marks, deadline.Token) is { SelectedEntries: 0, Transfers.IsEmpty: true },
            "A stopped Copy still appeared in Delete review.");
        var saved = (await restarted.ReadInterruptedOperationsAsync(deadline.Token)).Operations.Single();
        Check(saved.Kind == FileOperationKind.Copy, "Recovery lost the selected Copy operation.");
        using (var append = File.Open(Path.Join(storage, saved.Id.ToString("N") + ".transfer"), FileMode.Append))
            append.Write([1, 2, 3]);

        var parked = Path.Join(root.FullName, "original.bin");
        File.Move(selected, parked);
        File.WriteAllBytes(selected, [2, 3]);
        var stale = await restarted.ContinueTransfer(saved, deadline.Token).Completion.WaitAsync(deadline.Token);
        Check(stale.Counts.AlreadyCurrent == 1 &&
              stale.Details.Any(static item => item is TransferItem.Edit { Outcome: EntryEditOutcome.SourceChanged }),
            "Continue lost a captured identity after a partial append, read a replacement, or recopied a finished entry.");
        File.Delete(selected);
        File.Move(parked, selected);

        var unrelated = Path.Join(root.FullName, "unrelated");
        var resumed = restarted.ContinueTransfer(saved with { Source = unrelated, Destination = unrelated }, deadline.Token);
        var waiting = await WaitForTransferAsync(resumed, static progress => progress.Questions.Count == 1, deadline.Token);
        var resumedOverlap = await restarted.ReviewDeleteAsync(new(to.FullName), marks, deadline.Token);
        Check(resumedOverlap is { SelectedEntries: 1, Transfers: [{ SelectedEntries: 1 }] } &&
              resumedOverlap.Transfers[0].Transfer == resumed.Id && resumedOverlap.Transfers[0].Destination == saved.Destination &&
              await restarted.ReviewDeleteAsync(new(unrelated), marks, deadline.Token) is { SelectedEntries: 0, Transfers.IsEmpty: true },
            "Delete review did not use the source and destination of the claimed recovery record.");
        Check(resumed.Answer(waiting.Questions.Keys.Single(), TransferDecision.KeepBoth),
            "Continue did not restore the existing-file policy.");
        var done = await resumed.Completion.WaitAsync(deadline.Token);
        Check(done is { Stopped: false, Counts: { Completed: 1, AlreadyCurrent: 1 } } &&
              File.ReadAllBytes(Path.Join(to.FullName, "conflict.bin")).SequenceEqual(new byte[] { 4 }) &&
              File.ReadAllBytes(Path.Join(to.FullName, "conflict (2).bin")).SequenceEqual(new byte[] { 2, 3 }) &&
              (await restarted.ReadInterruptedOperationsAsync(deadline.Token)).Operations.IsEmpty,
            "Continued Copy overwrote an entry, failed to keep both, or retained a completed record.");

        var moveTarget = root.CreateSubdirectory("move-destination");
        var current = Path.Join(moveTarget.FullName, "conflict.bin");
        File.WriteAllBytes(current, [4]);
        var move = original.StartMove(new(from.FullName, moveTarget.FullName, entries, ExistingFiles.Ask), deadline.Token);
        await WaitForTransferAsync(move, static progress => progress is { Counts.Completed: 1, Questions.Count: 1 }, deadline.Token);
        await move.StopAsync();
        Check((await move.Completion.WaitAsync(deadline.Token)).Stopped, "The tracked Move did not stop.");
        var savedMove = (await restarted.ReadInterruptedOperationsAsync(deadline.Token)).Operations.Single();
        Check(savedMove.Kind == FileOperationKind.Move, "Recovery lost the selected Move operation.");

        File.Copy(selected, current, overwrite: true);
        File.SetLastWriteTimeUtc(current, File.GetLastWriteTimeUtc(selected));
        var continuingMove = restarted.ContinueTransfer(savedMove, deadline.Token);
        var moveScope = await continuingMove.DetachTakenAsync().WaitAsync(deadline.Token);
        Check(moveScope?.Folders is [var movedFolder] && movedFolder.Folder.Path == from.FullName &&
            // The record keeps what identifies an entry and what the transfer decides by, not the date it was created.
            movedFolder.Entries.SequenceEqual(entries.Select(static entry => entry with { Created = null })) &&
            await continuingMove.DetachTakenAsync() is null,
            "Continue did not hand off the saved Move entries exactly once.");
        var continuedMove = await continuingMove.Completion.WaitAsync(deadline.Token);
        Check(continuedMove.Counts.AlreadyCurrent == 1 && File.Exists(selected) &&
              File.Exists(Path.Join(moveTarget.FullName, "ready.bin")) &&
              (await restarted.ReadInterruptedOperationsAsync(deadline.Token)).Operations.IsEmpty,
            "Continued Move removed a source based on an existing output, lost the finished move or kept its record.");
    }
    finally
    {
        root.Delete(recursive: true);
    }
}

static async Task CheckPartialCopyRecoveryAsync()
{
    const int firstBlock = 128 * 1024;
    var root = Directory.CreateTempSubdirectory("pSyCo-PartialCopy-");
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
    try
    {
        var from = root.CreateSubdirectory("source").FullName;
        var to = root.CreateSubdirectory("destination").FullName;
        var storage = Path.Join(root.FullName, "recovery");
        var input = Path.Join(from, "interrupted.bin");
        var output = Path.Join(to, "interrupted.bin");
        var bytes = new byte[2 * firstBlock + 11];
        bytes.AsSpan().Fill(17);
        File.WriteAllBytes(input, bytes);
        var incomplete = bytes.ToArray();
        incomplete[firstBlock + 7] = 3;
        File.WriteAllBytes(output, incomplete);
        File.SetLastWriteTimeUtc(input, new DateTime(2025, 3, 1, 12, 0, 0, DateTimeKind.Utc));
        File.WriteAllBytes(Path.Join(from, "ready.bin"), [5]);

        var operations = (await FileOperations.OpenAsync(storage, cancellationToken: deadline.Token)).Operations;
        var copy = operations.StartCopy(new(from, to, TransferEntries("interrupted.bin", "ready.bin"), ExistingFiles.Ask), deadline.Token);
        await WaitForTransferAsync(copy, static progress => progress is { Questions.Count: 1, Counts.Completed: 1 }, deadline.Token);
        await copy.StopAsync();
        Check((await copy.Completion.WaitAsync(deadline.Token)).Stopped, "The partial-copy fixture did not stop.");
        File.SetLastWriteTimeUtc(output, File.GetLastWriteTimeUtc(input));
        var restarted = (await FileOperations.OpenAsync(storage, cancellationToken: deadline.Token)).Operations;
        var saved = (await restarted.ReadInterruptedOperationsAsync(deadline.Token)).Operations.Single();

        var stale = restarted.ContinueTransfer(saved, deadline.Token);
        var question = await WaitForTransferAsync(stale, static progress => progress.Questions.Count == 1, deadline.Token);
        Check(question.Questions.Values.Single().CanReplace, "A confirmed content mismatch did not offer Replace.");
        var parked = Path.Join(root.FullName, "original-output.bin");
        File.Move(output, parked);
        File.WriteAllBytes(output, [6]);
        Check(stale.Answer(question.Questions.Keys.Single(), TransferDecision.Replace), "The resumed copy rejected Replace.");
        var refused = await stale.Completion.WaitAsync(deadline.Token);
        Check(refused.Details is [TransferItem.Edit { Outcome: EntryEditOutcome.DestinationChanged }, TransferItem.Kept { AlreadyCurrent: true }] &&
              File.ReadAllBytes(output).SequenceEqual(new byte[] { 6 }), "Continue changed a replacement destination.");
        File.Delete(output);
        File.Move(parked, output);

        var resumed = restarted.ContinueTransfer(saved, deadline.Token);
        question = await WaitForTransferAsync(resumed, static progress => progress.Questions.Count == 1, deadline.Token);
        Check(resumed.Answer(question.Questions.Keys.Single(), TransferDecision.Replace), "The resumed copy rejected the fresh answer.");
        var report = await resumed.Completion.WaitAsync(deadline.Token);
        var progress = resumed.ReadProgress().Progress;
        Check(report.Counts is { Completed: 1, AlreadyCurrent: 1 } &&
              progress.BytesTransferred == (ulong)(bytes.Length - firstBlock) && progress.BytesSettled == (ulong)bytes.Length + 1 &&
              File.ReadAllBytes(output).SequenceEqual(bytes) && File.GetLastWriteTimeUtc(output) == File.GetLastWriteTimeUtc(input) &&
              (await restarted.ReadInterruptedOperationsAsync(deadline.Token)).Operations.IsEmpty,
            "Continue failed to keep the verified first block or finish the interrupted output.");
    }
    finally
    {
        root.Delete(recursive: true);
    }
}

static async Task CheckNumberedFragmentRecoveryAsync()
{
    const int block = 128 * 1024;
    const string name = "data.bin";
    const string numbered = "data (2).bin";
    var root = Directory.CreateTempSubdirectory("pSyCo-NumberedFragment-");
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
    var token = deadline.Token;
    try
    {
        var source = root.CreateSubdirectory("source").FullName;
        var destination = root.CreateSubdirectory("destination").FullName;
        var storage = root.CreateSubdirectory("recovery").FullName;
        var input = Path.Join(source, name);
        var output = Path.Join(destination, numbered);
        var existing = Path.Join(destination, name);
        var bytes = new byte[2 * block + 7];
        bytes.AsSpan().Fill(17);
        File.WriteAllBytes(input, bytes);
        File.WriteAllBytes(output, bytes.AsSpan(0, block));
        File.WriteAllBytes(existing, [8]);

        var recovery = new OperationRecovery(storage);
        var scope = new TransferScope(OperationId.Create(), FileOperationKind.Copy,
            new TransferSource.Selection(source, TransferEntries(name)), destination);
        Guid id;
        using (var sourceHandle = ((EntryOpen.Opened)EntryHandle.OpenParent(source)).Entry)
        using (var targetHandle = ((EntryOpen.Opened)EntryHandle.OpenParent(destination)).Entry)
        {
            Check(sourceHandle.ReadIdentity(out var from) == 0, "Could not identify the source folder.");
            Check(targetHandle.ReadIdentity(out var to) == 0, "Could not identify the destination folder.");
            var sourceVolume = OperationVolume.Read(sourceHandle) ?? throw new InvalidOperationException("Unknown source volume.");
            var destinationVolume = OperationVolume.Read(targetHandle) ?? throw new InvalidOperationException("Unknown destination volume.");
            using var record = recovery.Prepare(scope, [new(new(source, from), sourceVolume.Id, TransferEntries(name))],
                new(destination, to), destinationVolume.Id, ExistingFiles.KeepBoth, token);
            id = record.Id;
            var sourceIdentity = ReadIdentity(sourceHandle, name);
            var targetIdentity = ReadIdentity(targetHandle, numbered);
            Check(record.BeforeChange(token, new OperationRecovery.Capture(0, sourceIdentity)) is null &&
                record.SaveFragment(new(from, name, sourceIdentity), new(to, numbered, targetIdentity)) is null,
                "Could not save the captured source and numbered output.");
        }

        var parked = Path.Join(root.FullName, "parked.bin");
        var recordPath = Path.Join(storage, $"{id:N}.transfer");
        var validLength = new FileInfo(recordPath).Length;
        using (var torn = new FileStream(recordPath, FileMode.Append))
        {
            using var writer = new BinaryWriter(torn);
            writer.Write(-1);
            writer.Write(128);
            writer.Write(new byte[22]);
        }
        File.Move(output, parked);
        File.WriteAllBytes(output, [9]);
        var opened = await FileOperations.OpenAsync(storage, cancellationToken: token);
        var saved = opened.Interrupted.Operations.Single(operation => operation.Id == id);
        var stale = await opened.Operations.ContinueTransfer(saved, token).Completion.WaitAsync(token);
        Check(stale.Details is [TransferItem.Edit { Outcome: EntryEditOutcome.DestinationChanged }] &&
            File.ReadAllBytes(output) is [9] && !File.Exists(Path.Join(destination, "data (3).bin")) &&
            new FileInfo(recordPath).Length == validLength,
            "Continue changed a replacement output, created another numbered copy, or retained a torn record append.");

        File.Delete(output);
        File.Move(parked, output);
        var resumed = opened.Operations.ContinueTransfer(saved, token);
        var finished = await resumed.Completion.WaitAsync(token);
        Check(finished.Counts.Completed == 1 && resumed.ReadProgress().Progress.BytesTransferred == (ulong)(bytes.Length - block) &&
            File.ReadAllBytes(output).SequenceEqual(bytes) && File.ReadAllBytes(existing) is [8] &&
            !File.Exists(Path.Join(destination, "data (3).bin")) &&
            (await opened.Operations.ReadInterruptedOperationsAsync(token)).Operations.IsEmpty,
            "Continue did not reuse the verified prefix and original numbered name.");
        await opened.Operations.ShutdownAsync();
    }
    finally
    {
        root.Delete(recursive: true);
    }

    static EntryIdentity ReadIdentity(EntryHandle parent, string name)
    {
        using var entry = ((EntryOpen.Opened)parent.OpenChild(name, EntryAccess.Inspect)).Entry;
        return entry.ReadIdentity(out var identity) == 0 ? identity : throw new InvalidOperationException("Could not identify " + name);
    }
}

static async Task CheckDeleteRecoveryAsync()
{
    var root = Directory.CreateTempSubdirectory("pSyCo-DeleteRecovery-");
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
    try
    {
        var source = root.CreateSubdirectory("source").FullName;
        var storage = Path.Join(root.FullName, "recovery");
        var completed = Path.Join(source, "completed.bin");
        var selected = Path.Join(source, "selected.bin");
        var original = Path.Join(root.FullName, "original.bin");
        File.WriteAllBytes(completed, [1]);
        File.WriteAllBytes(selected, [2]);
        ImmutableArray<FolderEntry> rows;
        FolderReference location;
        await using (var listing = await new Folders(index: null).OpenAsync(source, deadline.Token))
        {
            location = listing.Reference;
            rows = listing.ReadPage(0, FolderListing.PageLimit).Rows.ToArray().Select(static row => row.Entry).ToImmutableArray();
        }
        var captured = rows.Single(row => row.Name == "selected.bin");
        Check(captured.Identity.HasValue, "The Delete fixture did not capture the original identity.");
        File.Move(selected, original);
        File.WriteAllBytes(selected, [3]);

        var initial = (await FileOperations.OpenAsync(storage, cancellationToken: deadline.Token)).Operations;
        var delete = initial.StartDelete(source,
            [rows.Single(row => row.Name == "completed.bin") with { Identity = null }, captured], deadline.Token);
        var partial = await delete.Completion.WaitAsync(deadline.Token);
        Check(partial is { Items: 1, Failure: null, Issues: [{ Outcome: DeleteOutcome.Changed }] } && !File.Exists(completed),
            "Tracked Delete failed to remove an independent entry or report the replaced selection.");

        var restarted = (await FileOperations.OpenAsync(storage, cancellationToken: deadline.Token)).Operations;
        var saved = (await restarted.ReadInterruptedOperationsAsync(deadline.Token)).Operations.Single();
        Check(saved is { Kind: FileOperationKind.Delete, Destination: null } && saved.Source == source,
            "Recovery lost the saved Delete scope.");
        var parked = Path.Join(root.FullName, "original-folder");
        Directory.Move(source, parked);
        Directory.CreateDirectory(source);
        File.WriteAllBytes(selected, [4]);
        var staleSelection = await restarted.StartDelete(location, [captured with { Identity = null }], deadline.Token)
            .Completion.WaitAsync(deadline.Token);
        Check(staleSelection is { Items: 0, Issues: [{ Outcome: DeleteOutcome.Changed }] } && File.Exists(selected),
            "An ordinary Delete used a replaced folder when only the folder's captured identity was available.");
        var rejected = restarted.ContinueDelete(saved, deadline.Token);
        var changedParent = await rejected.Completion.WaitAsync(deadline.Token);
        Check(changedParent is { Items: 0, Issues: [{ Outcome: DeleteOutcome.Changed }] } && File.Exists(selected) &&
            await rejected.DetachTakenAsync() is null,
            "Continue changed a replacement parent.");
        File.Delete(selected);
        Directory.Delete(source);
        Directory.Move(parked, source);

        var changedEntry = await restarted.ContinueDelete(saved, deadline.Token).Completion.WaitAsync(deadline.Token);
        Check(changedEntry is { Items: 0, Failure: null, Issues: [{ Outcome: DeleteOutcome.Changed }] } &&
              File.ReadAllBytes(selected).SequenceEqual(new byte[] { 3 }),
            "Continue changed a replacement entry or counted an already absent entry.");

        var listed = rows.Single(row => row.Name == "completed.bin");
        File.WriteAllBytes(completed, [5, 6]);
        var changedFile = await restarted.ContinueDelete(saved, deadline.Token).Completion.WaitAsync(deadline.Token);
        Check(changedFile is { Items: 0, Issues.Count: 2 } && File.Exists(completed),
            "Continue deleted a new file that has the name of a file selected without an identity.");
        File.WriteAllBytes(completed, [1]);
        File.SetLastWriteTimeUtc(completed, listed.Modified!.Value.UtcDateTime);
        var sameFile = await restarted.ContinueDelete(saved, deadline.Token).Completion.WaitAsync(deadline.Token);
        Check(sameFile is { Items: 1, Issues: [{ Outcome: DeleteOutcome.Changed }] } && !File.Exists(completed),
            "Continue refused a file with the name, size and date of a file selected without an identity.");
        File.Delete(selected);
        File.Move(original, selected);

        var finished = await restarted.ContinueDelete(saved, deadline.Token).Completion.WaitAsync(deadline.Token);
        Check(finished is { Items: 1, Failure: null, Issues.Count: 0, Stopped: false } && !File.Exists(selected) &&
              (await restarted.ReadInterruptedOperationsAsync(deadline.Token)).Operations.IsEmpty,
            "Continue failed to remove the original entry and retire its recovery record.");
    }
    finally
    {
        root.Delete(recursive: true);
    }
}

static async Task CheckHeldDeleteRecoveryAsync()
{
    var root = Directory.CreateTempSubdirectory("pSyCo-HeldDeleteRecovery-");
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
    try
    {
        var source = root.CreateSubdirectory("source").FullName;
        var storage = root.CreateSubdirectory("recovery").FullName;
        var recovery = new OperationRecovery(storage);
        using var parent = ((EntryOpen.Opened)EntryHandle.OpenParent(source)).Entry;
        Check(parent.ReadIdentity(out var parentId) == 0, "Could not identify the fixture folder.");
        var volume = OperationVolume.Read(parent) ?? throw new InvalidOperationException("Could not identify the fixture volume.");
        using var ready = Capture(parent, source, "ready.bin");
        using var held = Capture(parent, source, "held.bin");
        using var written = Capture(parent, source, "written.bin");
        var nested = Directory.CreateDirectory(Path.Join(source, "nested"));
        var readyChild = Path.Join(nested.FullName, "ready.bin");
        File.WriteAllBytes(readyChild, [1]);
        DeleteRoot ancestor;
        DeleteRoot heldChild;
        DeleteRoot writtenChild;
        using (var nestedHandle = ((EntryOpen.Opened)parent.OpenChild(nested.Name, EntryAccess.Traverse)).Entry)
        {
            Check(nestedHandle.ReadIdentity(out var nestedId) == 0, "Could not identify the nested fixture folder.");
            ancestor = new(new(nested.Name, FileAttributes.Directory, null, null), nestedId);
            heldChild = Capture(nestedHandle, nested.FullName, "held.bin");
            writtenChild = Capture(nestedHandle, nested.FullName, "written.bin");
        }
        Guid transferId;
        var scope = new TransferScope(OperationId.Create(), FileOperationKind.Sync, new TransferSource.Folder(source), source);
        using (var transfer = recovery.Prepare(scope, [new(new(source, parentId), volume.Id, [])], new(source, parentId),
               volume.Id, ExistingFiles.UpdateChanged, deadline.Token))
        {
            transferId = transfer.Id;
            Check(transfer.BeforeChange(deadline.Token) is null, "The held transfer could not be saved.");
        }
        ImmutableArray<OperationRecovery.SavedDependency> dependencies =
        [
            new(Guid.NewGuid(), OperationRecovery.TransferAccess.Read),
            new(transferId, OperationRecovery.TransferAccess.Write)
        ];
        using (var record = recovery.PrepareDelete(new([new(new(source, parentId), volume.Id, [ready, held, written, ancestor])])
        {
            Holds = new Dictionary<int, ImmutableArray<OperationRecovery.SavedDependency>> { [1] = dependencies, [2] = [dependencies[1]] },
            HeldChildren = new Dictionary<int, ImmutableArray<OperationRecovery.SavedChild>>
            {
                [3] = [new(heldChild.Row, heldChild.Identity!.Value, dependencies),
                    new(writtenChild.Row, writtenChild.Identity!.Value, [dependencies[1]])]
            }
        }, deadline.Token))
            Check(record.BeforeChange(deadline.Token) is null, "The held Delete could not be saved.");

        var session = await FileOperations.OpenAsync(storage, cancellationToken: deadline.Token);
        var interrupted = session.Interrupted.Operations.Single(static entry => entry.Kind == FileOperationKind.Delete);
        Check(recovery.Claim(interrupted.Id, FileOperationKind.Delete, deadline.Token, out var claimed) is null && claimed is not null,
            "The saved held Delete could not be claimed.");
        using (claimed)
            Check(claimed?.Intent is OperationRecovery.Saved.Delete { Holds: { } holds, HeldChildren: { } children } &&
                  holds.Count == 2 && holds[1].SequenceEqual(dependencies) &&
                  children[3] is [var read, var write] && read.Identity == heldChild.Identity &&
                  read.Transfers.SequenceEqual(dependencies) && write.Identity == writtenChild.Identity && write.Transfers is [var target] &&
                  target == dependencies[1], "The saved Delete lost a held entry or changed its access direction.");

        var damagedId = Guid.NewGuid();
        var damagedPath = Path.Join(storage, damagedId.ToString("N") + ".transfer");
        File.Copy(Path.Join(storage, interrupted.Id.ToString("N") + ".transfer"), damagedPath);
        using (var stream = File.Open(damagedPath, FileMode.Open))
            stream.SetLength(stream.Length - 1);
        var damaged = await session.Operations.ContinueDelete(interrupted with { Id = damagedId }, deadline.Token)
            .Completion.WaitAsync(deadline.Token);
        Check(damaged is { Items: 0, Failure: EntryEditOutcome.RecoveryFailed } && File.Exists(Path.Join(source, held.Row.Name)),
            "Continue used a truncated recovery record.");
        var continued = session.Operations.ContinueDelete(interrupted, deadline.Token);
        var deleteScope = await continued.DetachTakenAsync().WaitAsync(deadline.Token);
        Check(deleteScope?.Folders is [var takenFolder] && takenFolder.Folder.Path == source &&
            takenFolder.Folder.Identity is not null && takenFolder.Entries.Select(row => row.Name).ToHashSet()
                .SetEquals([ready.Row.Name, held.Row.Name, written.Row.Name, nested.Name]),
            "Continue did not publish the verified Delete scope before waiting for the transfer.");
        while (true)
        {
            var snapshot = session.Operations.ReadQueue();
            if (snapshot.Turns.Any(turn => turn.Id == continued.Id && turn.BlockingRecovery == transferId))
                break;
            await session.Operations.WaitForQueueChangeAsync(snapshot.Sequence, deadline.Token);
        }
        Check(!File.Exists(Path.Join(source, ready.Row.Name)) && File.Exists(Path.Join(source, held.Row.Name)) &&
              File.Exists(Path.Join(source, written.Row.Name)) && !File.Exists(readyChild) &&
              File.Exists(Path.Join(nested.FullName, heldChild.Row.Name)) && File.Exists(Path.Join(nested.FullName, writtenChild.Row.Name)),
            "A pending transfer blocked independent work or released held entries early.");
        Check(await session.Operations.DismissOperationAsync(transferId, deadline.Token) == InterruptedDismissal.Dismissed,
            "Could not dismiss the held transfer.");
        var report = await continued.Completion.WaitAsync(deadline.Token);
        Check(report is { Stopped: false, Items: 4, Issues.Count: 2 } &&
              report.Issues.All(static issue => issue.Outcome is DeleteOutcome.KeptForTransfer) &&
              report.Issues.Select(static issue => issue.Path).ToHashSet().SetEquals(
                  [Path.Join(source, held.Row.Name), Path.Join(nested.FullName, heldChild.Row.Name)]) &&
              !File.Exists(Path.Join(source, written.Row.Name)) && File.Exists(Path.Join(source, held.Row.Name)) &&
              !File.Exists(Path.Join(nested.FullName, writtenChild.Row.Name)) && File.Exists(Path.Join(nested.FullName, heldChild.Row.Name)),
            "Dismiss did not release the written entries and preserve sources with no read proof.");
        await session.Operations.ShutdownAsync();

        static DeleteRoot Capture(EntryHandle containing, string directory, string name)
        {
            File.WriteAllBytes(Path.Join(directory, name), [1]);
            using var file = ((EntryOpen.Opened)containing.OpenChild(name, EntryAccess.Inspect)).Entry;
            Check(file.ReadIdentity(out var id) == 0, "Could not identify the fixture file.");
            return new DeleteRoot(new FolderEntry(name, FileAttributes.Normal, 1, null), id);
        }
    }
    finally
    {
        root.Delete(recursive: true);
    }
}

static async Task CheckDirectoryReadAheadAsync()
{
    const int noMoreFiles = 18;
    var root = Directory.CreateTempSubdirectory("pSyCo-ReadAhead-");
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
    try
    {
        var primary = root.CreateSubdirectory("primary");
        var sibling = root.CreateSubdirectory("sibling");
        var names = new HashSet<string>(StringComparer.Ordinal);
        var suffix = new string('x', 200);
        for (var index = 0; index < 160; index++)
        {
            var name = $"{index:D3}-{suffix}";
            File.WriteAllBytes(Path.Join(primary.FullName, name), []);
            names.Add(name);
        }
        File.WriteAllBytes(Path.Join(sibling.FullName, "other.txt"), []);

        using var parent = ((EntryOpen.Opened)EntryHandle.OpenParent(primary.FullName, EntryAccess.List)).Entry;
        using var other = ((EntryOpen.Opened)EntryHandle.OpenParent(sibling.FullName, EntryAccess.List)).Entry;
        using var ahead = new DirectoryReadAhead();
        using var scan = new DirectoryScan(parent, readAhead: ahead);
        using var competing = new DirectoryScan(other, readAhead: ahead);
        Check(await scan.MoveNextAsync(deadline.Token) && names.Remove(scan.Current.Name),
            "The first directory page was unavailable without read-ahead.");
        scan.ReadAhead();
        var pending = ahead.Pending(scan) ?? throw new InvalidOperationException("No directory page was scheduled.");
        Check(await competing.MoveNextAsync(deadline.Token) && competing.Current.Name == "other.txt",
            "A sibling could not use its own directory cursor while the next page was reserved.");
        competing.ReadAhead();
        Check(ahead.Pending(competing) is null && await pending.WaitAsync(deadline.Token) == 0,
            "One transfer reserved more than one lookahead page or the fixture did not span multiple pages.");

        while (await scan.MoveNextAsync(deadline.Token))
        {
            Check(names.Remove(scan.Current.Name), "Read-ahead returned a duplicate or an unexpected entry.");
            scan.ReadAhead();
        }
        Check(names.Count == 0 && ahead.Pending(scan) is null, "Read-ahead skipped an entry or kept the slot after the last page.");
        competing.ReadAhead();
        var abandoned = ahead.Pending(competing) ?? throw new InvalidOperationException("The page slot was not available again.");
        competing.Dispose();
        other.Dispose();
        Check(await abandoned.WaitAsync(deadline.Token) == noMoreFiles, "An abandoned read lost its cursor handle before Windows returned.");

        using var fresh = ((EntryOpen.Opened)EntryHandle.OpenParent(sibling.FullName, EntryAccess.List)).Entry;
        using var hinted = new DirectoryScan(fresh, readAhead: ahead);
        hinted.ReadAhead();
        Check(ahead.Pending(hinted) is not null && await hinted.MoveNextAsync(deadline.Token) && hinted.Current.Name == "other.txt",
            "A copy ready before enumeration could not start the first native page.");
    }
    finally
    {
        root.Delete(recursive: true);
    }
}

static async Task CheckMoveMergeAsync()
{
    var operations = new FileOperations();
    var root = Directory.CreateTempSubdirectory("pSyCo-Merge-");
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
    try
    {
        var from = root.CreateSubdirectory("source");
        var to = root.CreateSubdirectory("destination");
        var source = from.CreateSubdirectory("project");
        var target = to.CreateSubdirectory("project");
        var sourceNested = source.CreateSubdirectory("nested");
        var targetNested = target.CreateSubdirectory("nested");
        await File.WriteAllTextAsync(Path.Join(sourceNested.FullName, "conflict.txt"), "incoming");
        await File.WriteAllTextAsync(Path.Join(targetNested.FullName, "conflict.txt"), "keep");
        File.SetAttributes(Path.Join(targetNested.FullName, "conflict.txt"), FileAttributes.Hidden);
        await File.WriteAllTextAsync(Path.Join(sourceNested.FullName, "moved.txt"), "nested contents");
        const int siblings = 360;
        var suffix = new string('x', 100) + ".tmp";
        for (var i = 0; i < siblings; i++)
            await File.WriteAllTextAsync(Path.Join(sourceNested.FullName, $"{i:D4}-{suffix}"), "sibling");
        var sourceClean = source.CreateSubdirectory("clean");
        var targetClean = target.CreateSubdirectory("clean");
        await File.WriteAllTextAsync(Path.Join(sourceClean.FullName, "only.txt"), "only contents");

        var move = operations.StartMove(new(from.FullName, to.FullName, TransferEntries("project"), ExistingFiles.UpdateChanged), deadline.Token);
        var waiting = await WaitForTransferAsync(move,
            progress => progress.Questions.Count == 1 && progress.Counts.Completed == siblings + 3, deadline.Token);
        Check(move.Answer(waiting.Questions.Keys.Single(), TransferDecision.Skip), "Merge could not skip a protected destination.");
        var result = await move.Completion.WaitAsync(deadline.Token);
        Check(result is { Stopped: false, PreparationFailure: null, Details.Length: 3 } &&
            result.Counts.Completed == siblings + 3 &&
            result.Details.Any(item => item is TransferItem.Folder { Completed: false, SourceRemoved: false } && item.Source == source.FullName) &&
            result.Details.Any(item => item is TransferItem.Folder { Completed: false, SourceRemoved: false } && item.Source == sourceNested.FullName) &&
            result.Details.Count(item => item is TransferItem.Kept { AlreadyCurrent: false }) == 1,
            "Merge did not count completed work and retain only the partial branches and their conflict.");
        Check(!Directory.Exists(sourceClean.FullName) && Directory.Exists(sourceNested.FullName) &&
            !File.Exists(Path.Join(sourceNested.FullName, "moved.txt")) &&
            await File.ReadAllTextAsync(Path.Join(targetClean.FullName, "only.txt")) == "only contents" &&
            await File.ReadAllTextAsync(Path.Join(targetNested.FullName, "moved.txt")) == "nested contents" &&
            await File.ReadAllTextAsync(Path.Join(targetNested.FullName, "conflict.txt")) == "keep" &&
            await File.ReadAllTextAsync(Path.Join(sourceNested.FullName, "conflict.txt")) == "incoming",
            "Merge touched a colliding file, lost a moved child, or removed a non-empty source folder.");
        Check(!Directory.EnumerateFiles(sourceNested.FullName, "*.tmp").Any() &&
            Directory.EnumerateFiles(targetNested.FullName, "*.tmp").Count() == siblings,
            "Move skipped a sibling while enumerating and removing children across directory pages.");

        var ancestor = root.CreateSubdirectory("a");
        var selected = ancestor.CreateSubdirectory("a");
        var inside = selected.CreateSubdirectory("a");
        await File.WriteAllTextAsync(Path.Join(inside.FullName, "blocked.txt"), "retained");
        await File.WriteAllTextAsync(Path.Join(selected.FullName, "sibling.txt"), "move out");

        var overlap = await operations.StartMove(new(ancestor.FullName, root.FullName, TransferEntries("a"), ExistingFiles.UpdateChanged)).Completion;
        Check(overlap.Details.Any(item => item is TransferItem.Edit { Outcome: EntryEditOutcome.DestinationInsideSource } &&
                  item.Source == inside.FullName) &&
              File.Exists(Path.Join(inside.FullName, "blocked.txt")) &&
              await File.ReadAllTextAsync(Path.Join(ancestor.FullName, "sibling.txt")) == "move out",
            "An ancestor merge moved a child back into the selected tree or skipped its safe sibling.");

        var redirected = from.CreateSubdirectory("redirected");
        var outside = root.CreateSubdirectory("outside");
        await File.WriteAllTextAsync(Path.Join(redirected.FullName, "incoming.txt"), "incoming");
        try
        {
            Directory.CreateSymbolicLink(Path.Join(to.FullName, "redirected"), outside.FullName);
            var linked = await operations.StartMove(new(from.FullName, to.FullName, TransferEntries("redirected"), ExistingFiles.UpdateChanged)).Completion;
            Check(linked.Details is [TransferItem.Conflict { Reason: TransferConflict.DifferentKind }] &&
                  File.Exists(Path.Join(redirected.FullName, "incoming.txt")) &&
                  !File.Exists(Path.Join(outside.FullName, "incoming.txt")),
                "Merge treated a directory link as an existing target folder.");
        }
        catch (IOException error) when (error.HResult == unchecked((int)0x80070522))
        {
            Console.WriteLine("SKIP: Windows denied permission to create the merge symlink fixture.");
        }
    }
    finally
    {
        root.Delete(recursive: true);
    }

    Console.WriteLine("PASS: nested Move merges, preserved conflicts, and source-tree containment.");
}

static async Task CheckTransferProgressAsync()
{
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
    var begin = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var end = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var estimateReady = new TaskCompletionSource<TransferEstimate?>(TaskCreationOptions.RunContinuationsAsynchronously);
    var transfer = new Operation<TransferProgress, TransferReport>(async (current, token) =>
    {
        await begin.Task.WaitAsync(token);
        current.Update(32UL, static (progress, bytes) => progress with { BytesTransferred = bytes });
        current.Update(new TransferCounts(Completed: 1), static (progress, counts) => progress with { Counts = counts });
        await end.Task.WaitAsync(token);
        return new TransferReport([], Stopped: false, Counts: current.ReadProgress().Progress.Counts);
    }, deadline.Token);
    transfer.UpdateInBackground(stop => estimateReady.Task.WaitAsync(stop),
        static (progress, estimate) => progress with { Estimate = estimate }, deadline.Token);

    var initial = transfer.ReadProgress();
    var update = transfer.WaitForProgressAsync(initial, deadline.Token);
    using var observation = new CancellationTokenSource();
    var cancelledWait = transfer.WaitForProgressAsync(initial, observation.Token);
    await observation.CancelAsync();
    Check(cancelledWait.IsCanceled && !update.IsCompleted && !transfer.Completion.IsCompleted,
        "Cancelling a progress observer stopped the transfer or another observer.");

    begin.SetResult();
    await update;
    var observed = transfer.ReadProgress();
    while (observed.Progress.Counts.Completed == 0)
    {
        await transfer.WaitForProgressAsync(observed, deadline.Token);
        observed = transfer.ReadProgress();
    }
    Check(observed == new OperationSnapshot<TransferProgress>(new(new TransferCounts(Completed: 1), 32), Ended: false) &&
          transfer.WaitForProgressAsync(initial, deadline.Token).IsCompletedSuccessfully,
        "Live progress waited for the estimate or lost a byte or item count.");

    var estimate = new TransferEstimate(4, 515);
    var estimateUpdate = transfer.WaitForProgressAsync(observed, deadline.Token);
    estimateReady.SetResult(estimate);
    await estimateUpdate;
    observed = observed with { Progress = observed.Progress with { Estimate = estimate } };
    Check(transfer.ReadProgress() == observed, "The estimate must publish without changing the actual counts.");

    var terminal = transfer.WaitForProgressAsync(observed, deadline.Token);
    end.SetResult();
    await terminal;
    var report = await transfer.Completion;
    Check(transfer.ReadProgress() == (observed with { Ended = true }) && report.Counts == observed.Progress.Counts,
        "Transfer completion did not wake the observer with the final counters.");

    var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var estimating = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var cancelledEstimate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var pending = new TaskCompletionSource<TransferEstimate?>(TaskCreationOptions.RunContinuationsAsynchronously);
    var fast = new Operation<TransferProgress, TransferReport>(async (_, token) =>
    {
        await finish.Task.WaitAsync(deadline.Token);
        return new TransferReport([], Stopped: token.IsCancellationRequested);
    }, deadline.Token);
    fast.UpdateInBackground<TransferEstimate>(async stop =>
    {
        estimating.SetResult();
        try
        {
            return await pending.Task.WaitAsync(stop);
        }
        finally
        {
            if (stop.IsCancellationRequested)
                cancelledEstimate.TrySetResult();
        }
    }, static (progress, found) => progress with { Estimate = found }, deadline.Token);
    await estimating.Task.WaitAsync(deadline.Token);
    await fast.StopAsync().WaitAsync(deadline.Token);
    Check(!fast.Completion.IsCompleted, "Issuing Stop waited for an outstanding worker.");
    finish.SetResult();
    Check(await fast.Completion.WaitAsync(deadline.Token) is { Stopped: true }, "An outstanding estimate held completion.");
    await cancelledEstimate.Task.WaitAsync(deadline.Token);
    Check(fast.ReadProgress() is { Ended: true, Progress.Estimate: null }, "The ended transfer accepted an estimate.");
}

static void CheckFolderComparison()
{
    var date = DateTimeOffset.UnixEpoch;
    FolderEntry FileEntry(string name, int days, long size = 1) =>
        new(name, FileAttributes.Normal, size, date.AddDays(days));
    FolderEntry[] left =
    [
        FileEntry("left.txt", 0), FileEntry("newer.txt", 3), FileEntry("right-newer.txt", 1),
        FileEntry("same-time.txt", 0, 2), FileEntry("REPORT.TXT", 1),
        FileEntry("case.txt", 2), FileEntry("CASE.txt", 1),
        new("unknown.txt", FileAttributes.Normal, 1, null), new("folder", FileAttributes.Directory, null, date),
        FileEntry("equal.txt", 2, 5), FileEntry("EQUAL-CASE.txt", 2, 5),
    ];
    FolderEntry[] right =
    [
        FileEntry("right.txt", 0), FileEntry("newer.txt", 1), FileEntry("right-newer.txt", 4),
        FileEntry("same-time.txt", 0, 3), FileEntry("report.txt", 0), FileEntry("Case.txt", 2),
        FileEntry("unknown.txt", 5), new("folder", FileAttributes.Directory, null, date),
        FileEntry("equal.txt", 2, 5), FileEntry("equal-case.txt", 2, 5),
    ];
    var differences = FolderComparison.Compare(left, right);
    Check(differences.Left.ToHashSet().SetEquals(["left.txt", "newer.txt", "REPORT.TXT"]) &&
          differences.Right.ToHashSet().SetEquals(["right.txt", "right-newer.txt"]),
        "Folder comparison marked a directory, an older or equal-time file, or an ambiguous name.");
    Check(differences.LeftSame.ToHashSet().SetEquals(["equal.txt", "EQUAL-CASE.txt"]) &&
          differences.RightSame.ToHashSet().SetEquals(["equal.txt", "equal-case.txt"]),
        "Folder comparison called a directory, an older file, a file of another size or an unknown date equal.");
    Console.WriteLine("PASS: folder comparison marks new files, establishes which side is newer, and finds the equal files.");
}

static System.Collections.Immutable.ImmutableArray<FolderEntry> TransferEntries(params string[] names) =>
    [.. names.Select(name => new FolderEntry(name, 0, null, null))];

static void Check(bool condition, string message)
{
    if (!condition)
        throw new InvalidOperationException(message);
}
