using System.Collections.Immutable;
using Syno.Files;
using Syno.Index;

/// <summary>What a Copy or Move costs, as the dialog shows it before the start.</summary>
internal static class TransferFactsChecks
{
    internal static async Task RunAsync()
    {
        CheckFit();
        CheckClaim();
        var root = Directory.CreateTempSubdirectory("pSyCo-Facts-");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try
        {
            await CheckSelectedFilesAsync(root, deadline.Token);
            await CheckDestinationsAsync(root, deadline.Token);
            await CheckClaimedRoomAsync(root, deadline.Token);
            await CheckReplacedMoveAsync(root, deadline.Token);
        }
        finally
        {
            root.Delete(recursive: true);
        }
        Console.WriteLine("PASS: what each rule replaces, keeps and writes, which entries fit, and the room that other copies will still take.");
    }

    // One large item must not refuse the copy of the others, and an item of unknown size must not be left out on a guess.
    private static void CheckFit()
    {
        var facts = new TransferFacts([File("a", 4), File("large", 50), Unknown("folder"), File("b", 6), File("c", 1)])
        {
            Drive = new("F:", Size: 100, Free: 30, Room: 10, LargestFile: null)
        };
        Check(Fit(facts).SequenceEqual([null, NoFit.NoSpace, null, null, NoFit.NoSpace]),
            "An entry that does not fit took the room of the ones after it, or one of unknown size was refused.");
        Check(facts.Fit(ExistingFiles.UpdateNewer, static index => index != 0)[4] is null, "An entry that is not wanted took room.");

        var replaced = new EntryCost
        {
            Folder = "C:", Entry = new("old", default, 5, null),
            Files = new() { Older = new(1, 5, ExistingBytes: 10), IsComplete = true }
        };
        Check(replaced.Uses(ExistingFiles.UpdateNewer).Exact == -5 && replaced.Uses(ExistingFiles.KeepBoth).Exact == 5 &&
              replaced.Uses(ExistingFiles.Skip).Exact == 0, "A rule does not count what it writes and frees.");
        Check(Fit(new TransferFacts([replaced, File("new", 5)]) { Drive = new("F:", 100, 0, 0, null) }).SequenceEqual([null, null]),
            "A replaced file did not give its room back, so an update of a full drive was refused.");
        Check(Fit(new TransferFacts([File("a", 6), File("b", 5), File("c", 4)]) { Drive = new("F:", 100, 9, 9, LargestFile: 5) })
                .SequenceEqual([NoFit.FileTooLarge, null, null]), "A file above the limit of the drive took the room of the ones that it holds.");
    }

    private static void CheckClaim()
    {
        var claim = new TransferClaim(new("f"), net: 50, gross: 100);
        Check(claim.Left(0) == 50 && claim.Left(40) == 30 && claim.Left(100) == 0 && claim.Left(120) == 0,
            "Bytes that are written already were counted again.");
    }

    private static async Task CheckSelectedFilesAsync(DirectoryInfo root, CancellationToken token)
    {
        var from = root.CreateSubdirectory("from").FullName;
        var to = root.CreateSubdirectory("to").FullName;
        var date = new DateTime(2025, 3, 1, 12, 0, 0, DateTimeKind.Utc);
        Write(from, "older.txt", 10, date);
        Write(to, "OLDER.txt", 4, date.AddDays(-1));
        Write(from, "newer.txt", 10, date);
        Write(to, "newer.txt", 5, date.AddDays(1));
        Write(from, "same.txt", 10, date);
        Write(to, "same.txt", 10, date);
        Write(from, "resized.txt", 10, date);
        Write(to, "resized.txt", 6, date);
        Write(from, "new.txt", 10, date);
        Write(from, "other", 10, date);
        Directory.CreateDirectory(Path.Join(to, "other"));

        var facts = await ReadAsync(from, new TransferDestination.Folder(to), token, Rows(from));
        var older = facts.Entries.Single(static cost => cost.Entry.Name == "older.txt");
        var newer = ExistingCounts.Sum(facts.Entries.Select(static cost => cost.Replaces(ExistingFiles.UpdateNewer)));
        var different = ExistingCounts.Sum(facts.Entries.Select(static cost => cost.Replaces(ExistingFiles.UpdateChanged)));
        var kept = ExistingCounts.Sum(facts.Entries.Select(static cost => cost.Keeps(ExistingFiles.UpdateNewer)));
        Check(older is { Existing: ExistingKind.File, ExistingSize: 4 } && newer.All.Exact == 1 && newer.Older.Exact == 1 &&
              different.All.Exact == 3 && kept is { Newer.Exact: 1, Same.Exact: 1, Resized.Exact: 1 },
            "The facts do not give each file the class of the one at the destination.");
        Check(facts.Fit(ExistingFiles.UpdateNewer, static _ => true) is var fit &&
              fit.Count(static answer => answer == NoFit.DifferentKind) == 1 && fit.Count(static answer => answer is null) == 5,
            "A file whose name a folder has was not refused, or another entry was.");
        Check(facts is { Refusal: null, WaitsFor: null, Drive: { Free: > 0, Size: > 0, Room: > 0 } }, "The facts do not describe the drive.");

        var home = await ReadAsync(from, new TransferDestination.Folder(from), token, Rows(from));
        Check(home.Entries.All(static cost => cost.IsNumbered && cost.Replaces(ExistingFiles.UpdateChanged).All.Exact == 0),
            "A copy into its own folder seemed to replace the files themselves.");
        Check(home.Entries.Single(static cost => cost.Entry.Name == "new.txt").Uses(ExistingFiles.Skip).Least >= 0 &&
              home.Entries.Single(static cost => cost.Entry.Name == "new.txt").Uses(ExistingFiles.Skip).Most == 10,
            "Skip seemed to write nothing for a copy into its own folder.");

        var moved = await new FileOperations().ReadTransferFactsAsync(new(from, to, Rows(from), ExistingFiles.UpdateNewer), FileOperationKind.Move, token);
        Check(moved.Entries.Single(static cost => cost.Entry.Name == "new.txt").Uses(ExistingFiles.UpdateNewer).Exact == 0,
            "A Move within one volume seemed to write its files again.");
    }

    private static async Task CheckDestinationsAsync(DirectoryInfo root, CancellationToken token)
    {
        var album = root.CreateSubdirectory("album");
        var inside = await ReadAsync(root.FullName, new TransferDestination.Folder(album.CreateSubdirectory("deep").FullName), token,
            [new FolderEntry(album.Name, album.Attributes, null, null)]);
        Check(inside.Fit(ExistingFiles.UpdateNewer, static _ => true) is [NoFit.InsideItself], "A folder seemed to fit inside itself.");

        var from = root.CreateSubdirectory("single").FullName;
        Write(from, "a.txt", 3, DateTime.UtcNow);
        var missing = await ReadAsync(from, new TransferDestination.Folder(Path.Join(root.FullName, "none", "deep")), token, Rows(from));
        Check(missing is { Refusal: null, Drive: not null, Entries: [{ Existing: ExistingKind.None, Size.Exact: 3 }] },
            "A destination that does not exist yet has no facts.");
        Check(!Directory.Exists(Path.Join(root.FullName, "none")), "Reading the facts created the destination.");

        var named = await ReadAsync(from, new TransferDestination.Typed(Path.Join(from, "b.txt")), token, Rows(from));
        Check(named.Entries is [{ Existing: ExistingKind.None, IsNumbered: false }], "A copy under a new name did not use that name.");

        var refused = await ReadAsync(from, new TransferDestination.Folder(Path.Join(from, "a.txt")), token, Rows(from));
        Check(refused is { Refusal: not null, Drive: null, Entries: [{ Size.Least: 3 }] }, "A destination that is a file was not refused.");
    }

    // A copy that is accepted first will still take its room, so a later one must not be told that the room is free.
    private static async Task CheckClaimedRoomAsync(DirectoryInfo root, CancellationToken token)
    {
        var from = root.CreateSubdirectory("claims").FullName;
        var to = root.CreateSubdirectory("claimed").FullName;
        Write(from, "a.bin", 1000, DateTime.UtcNow);
        using var handle = EntryHandle.OpenParent(to) is EntryOpen.Opened opened ? opened.Entry : throw new InvalidOperationException("Missing fixture folder.");
        var volume = OperationVolume.Read(handle) ?? throw new InvalidOperationException("Missing fixture volume.");
        var queue = new OperationQueue();
        var occupying = queue.Enqueue(OperationLane.Transfers, volume.Devices);
        var operations = new FileOperations(queue, deleteWorkers: 1);
        var selection = new TransferSelection(from, to, Rows(from), ExistingFiles.UpdateNewer);
        const ulong claimed = 1UL << 40;
        var first = operations.StartCopy(selection with { Claim = new(volume.Id, claimed, claimed) }, token);
        while (queue.Snapshot() is var snapshot && !snapshot.Turns.Any(turn => turn.Turn == first.Id))
            await queue.WaitForChangeAsync(snapshot.Sequence, token);

        var facts = await operations.ReadTransferFactsAsync(selection, FileOperationKind.Copy, token);
        Check(facts.WaitsFor == first.Id && facts.Drive is { Free: { } free, Room: { } room } && room == (free > claimed ? free - claimed : 0),
            "The room did not leave out what an accepted copy will still write, or the facts did not name the copy that writes the same files first.");
        var elsewhere = selection with { Destination = new TransferDestination.Folder(root.CreateSubdirectory("elsewhere").FullName) };
        facts = await operations.ReadTransferFactsAsync(elsewhere, FileOperationKind.Copy, token);
        Check(facts.WaitsFor == occupying, "The facts did not name the operation that has the drive.");
        Check(queue.Report(queue.Observe(occupying)!.Value.Status.Grant!.Value, WorkerUpdate.Finished), "Could not release the slot.");
        await first.Completion.WaitAsync(token);
        facts = await operations.ReadTransferFactsAsync(selection, FileOperationKind.Copy, token);
        Check(facts is { WaitsFor: null, Drive: { } drive } && drive.Room == drive.Free, "A copy that ended still held its room or its drive.");

        // Halfway, only what is left counts, and the copy that would be replaced counts nothing.
        Write(from, "b.bin", 1000, DateTime.UtcNow);
        System.IO.File.Delete(Path.Join(to, "a.bin"));
        Write(to, "b.bin", 10, DateTime.UtcNow.AddDays(-1));
        operations = new();
        selection = new(from, to, Rows(from), ExistingFiles.Ask);
        var asking = operations.StartCopy(selection with { Claim = new(volume.Id, 2000, 2000) }, token);
        while (asking.ReadProgress() is { Progress: not { Counts.Completed: 1, Questions.Count: 1 }, Ended: false } seen)
            await asking.WaitForProgressAsync(seen, token);
        facts = await operations.ReadTransferFactsAsync(elsewhere, FileOperationKind.Copy, token);
        var replacing = await operations.ReadTransferFactsAsync(elsewhere, FileOperationKind.Copy, token, asking.Id);
        await asking.StopAsync();
        Check(facts.Drive is { Free: { } now, Room: { } left } && now - left == 1000 && replacing.Drive is { } whole && whole.Room == whole.Free,
            "The room is not less by exactly what a copy still has to write, or the copy that is replaced still holds its own.");
    }

    // The changed Move stays on one drive, so it ends without a place in the queue. The old one must not run after it.
    private static async Task CheckReplacedMoveAsync(DirectoryInfo root, CancellationToken token)
    {
        var from = root.CreateSubdirectory("edited").FullName;
        var first = root.CreateSubdirectory("first choice").FullName;
        var second = root.CreateSubdirectory("second choice").FullName;
        Write(from, "a.bin", 1000, DateTime.UtcNow);
        using var handle = EntryHandle.OpenParent(from) is EntryOpen.Opened opened ? opened.Entry : throw new InvalidOperationException("Missing fixture folder.");
        var volume = OperationVolume.Read(handle) ?? throw new InvalidOperationException("Missing fixture volume.");
        var queue = new OperationQueue();
        var occupying = queue.Enqueue(OperationLane.Transfers, volume.Devices);
        var operations = new FileOperations(queue, deleteWorkers: 1);
        var selection = new TransferSelection(from, first, Rows(from), ExistingFiles.UpdateNewer);
        var copy = operations.StartCopy(selection, token);
        while (queue.Snapshot() is var snapshot && !snapshot.Turns.Any(turn => turn.Turn == copy.Id))
            await queue.WaitForChangeAsync(snapshot.Sequence, token);

        var refused = operations.Replace(copy.Id, selection with { Destination = new TransferDestination.Folder(Path.Join(from, "a.bin")) },
            FileOperationKind.Copy, token) ?? throw new InvalidOperationException("A waiting copy could not be replaced.");
        Check((await refused.Completion.WaitAsync(token)).PreparationFailure is not null, "A copy into a file was not refused.");
        TransferRun? changed;
        // This destination is refused only when it would be created.
        System.IO.Directory.CreateDirectory(Path.Join(from, "sub"));
        var inside = new TransferSelection(from, Path.Join(from, "sub", "new"), [new("sub", FileAttributes.Directory, null, null)], ExistingFiles.UpdateNewer);
        while ((changed = operations.Replace(copy.Id, inside, FileOperationKind.Copy, token)) is null)
            await Task.Delay(10, token);
        Check((await changed.Completion.WaitAsync(token)).PreparationFailure is not null && !copy.Completion.IsCompleted &&
              queue.Snapshot().Turns.Any(turn => turn.Turn == copy.Id), "A changed copy without a destination ended the one that it was made from.");
        while ((changed = operations.Replace(copy.Id, selection with { Destination = new TransferDestination.Folder(second) }, FileOperationKind.Move, token)) is null)
            await Task.Delay(10, token);
        Check((await changed.Completion.WaitAsync(token)).Counts.Completed == 1 && (await copy.Completion.WaitAsync(token)).Stopped &&
              System.IO.File.Exists(Path.Join(second, "a.bin")) && !Directory.EnumerateFileSystemEntries(first).Any(),
            "The Move that replaced a waiting copy did not run alone.");
        Check(operations.Replace(copy.Id, selection, FileOperationKind.Copy, token) is null, "A copy that ended was replaced.");

        // The Move needs no place in the queue, but it stays paused as the copy was.
        selection = new(second, first, Rows(second), ExistingFiles.UpdateNewer);
        copy = operations.StartCopy(selection, token);
        while (queue.Snapshot() is var waiting && !waiting.Turns.Any(turn => turn.Turn == copy.Id))
            await queue.WaitForChangeAsync(waiting.Sequence, token);
        Check(queue.SetPaused(copy.Id, true), "Could not pause a waiting copy.");
        changed = operations.Replace(copy.Id, selection with { Destination = new TransferDestination.Folder(from) }, FileOperationKind.Move, token)
            ?? throw new InvalidOperationException("A paused copy could not be replaced.");
        await copy.Completion.WaitAsync(token);
        Check(queue.Snapshot().Turns.Any(turn => turn.Turn == changed.Id && turn.IsPaused) && System.IO.File.Exists(Path.Join(second, "a.bin")),
            "A paused copy that became a Move started by itself.");
        await changed.StopAsync();
        queue.CompleteWork(occupying);
    }

    private static Task<TransferFacts> ReadAsync(string from, TransferDestination to, CancellationToken token, ImmutableArray<FolderEntry> rows) =>
        new FileOperations().ReadTransferFactsAsync(new(from, to, rows, ExistingFiles.UpdateNewer), FileOperationKind.Copy, token);

    private static ImmutableArray<FolderEntry> Rows(string folder) => [.. new DirectoryInfo(folder).GetFiles()
        .Select(static file => new FolderEntry(file.Name, file.Attributes, file.Length, new DateTimeOffset(file.LastWriteTimeUtc)))];

    private static NoFit?[] Fit(TransferFacts facts) => [.. facts.Fit(ExistingFiles.UpdateNewer, static _ => true)];

    private static EntryCost File(string name, ulong size) => new()
    {
        Folder = "C:", Entry = new(name, default, (long)size, null), Files = new() { Missing = new(1, size), IsComplete = true }
    };

    private static EntryCost Unknown(string name) => new() { Folder = "C:", Entry = new(name, FileAttributes.Directory, null, null) };

    private static void Write(string folder, string name, int size, DateTime modified)
    {
        var path = Path.Join(folder, name);
        System.IO.File.WriteAllBytes(path, new byte[size]);
        System.IO.File.SetLastWriteTimeUtc(path, modified);
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
