using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading.Channels;
using Syno.Index;

namespace Syno.Files;

public readonly record struct OperationTurn(OperationId Id, OperationLane Lane, TurnMode Mode, bool IsPaused,
    TransferLocations? StalledTransfer)
{
    public bool CanOrder => Mode.CanOrder();
    public OperationId? BlockingTransfer { get; init; }
    public Guid? BlockingRecovery { get; init; }

    /// <summary>The operation that this one waits for: it holds a drive that this one needs, or uses the same files.</summary>
    public OperationId? WaitsFor { get; init; }

    /// <summary>The drives that the operation works on, also one that it does not hold.</summary>
    public ImmutableArray<DriveUse> Drives { get; init; }
}

public sealed record OperationQueueSnapshot(long Sequence, ImmutableArray<OperationTurn> Turns);

public readonly record struct ExitOperation(OperationId Id, FileOperationKind Kind, string Source, string? Destination)
{
    public bool HasRecoveryRecord { get; init; }
}

/// <param name="Left">The transfers whose files stood in the list when the last session closed.</param>
public sealed record OpenedFileOperations(FileOperations Operations, OperationRecoverySnapshot Interrupted, ImmutableArray<LeftTransfer> Left);

/// <summary>Owns one scheduler for the lifetime of the engine's file operations.</summary>
public sealed class FileOperations
{
    public const FileAttributes ProtectedAttributes = FileAttributes.ReadOnly | FileAttributes.Hidden | FileAttributes.System;

    private static readonly TimeSpan ExitLimit = TimeSpan.FromSeconds(10);
    private readonly OperationQueue _queue;
    private readonly TransferOperation _transfers;
    private readonly DeleteOperation _deletes;
    private readonly RenameOperation _renames;
    private readonly ChecksumOperation _checksums;
    private readonly ArchiveOperation _archives;
    private readonly AttributeOperation _attributes;
    private readonly DuplicateOperation _duplicates;
    private readonly HolderSearch _holders;
    private readonly OperationRecovery? _recovery;
    private readonly DriveMemory _drives;
    private string? _leftFile;
    private readonly Lock _submissions = new();
    private readonly Dictionary<Task, AcceptedOperation?> _active = [];
    private readonly CancellationTokenSource _closing = new();
    private CancellationTokenSource _transferStop = new();
    private CancellationTokenSource _deleteStop = new();
    private Task<bool>? _shutdown;

    public FileOperations(IndexClient? index = null) : this(new OperationQueue(), Environment.ProcessorCount, index) { }

    internal FileOperations(OperationQueue queue, int deleteWorkers, IndexClient? index = null,
        OperationRecovery? recovery = null, DriveMemory? drives = null)
    {
        _queue = queue;
        _drives = drives ?? new();
        _transfers = new TransferOperation(queue, index, recovery, recovery is null ? default : _closing.Token) { Drives = _drives };
        _transfers.ScopeCaptured += PublishScope;
        _deletes = new DeleteOperation(queue, deleteWorkers, recovery, index);
        _renames = new RenameOperation(recovery, _closing.Token);
        _checksums = new ChecksumOperation(queue);
        _archives = new ArchiveOperation(queue, recovery, recovery is null ? default : _closing.Token);
        _attributes = new AttributeOperation(queue, index);
        _duplicates = new DuplicateOperation(queue, new FileSearch(index));
        _holders = new HolderSearch(index);
        _recovery = recovery;
    }

    /// <summary>Measures how busy a drive is.</summary>
    /// <param name="description">What <see cref="Devices.DescribeAsync"/> says of it.</param>
    public DriveMeter Meter(DeviceId device, DeviceDescription description) =>
        new(device, description.Kind == DeviceKind.HardDisk, Devices.NameOf(device, description.Model, description.Serial), _drives);

    /// <summary>How many files a drive copies at once.</summary>
    /// <returns>Null when no copy of this session uses the drive.</returns>
    public AtOnce? ReadAtOnce(DeviceId device) => _drives.AtOnceOf(device);

    /// <summary>Sets how many files a drive copies at once. The copies that run follow, and the next sessions keep it.</summary>
    /// <param name="files">Null finds the fastest number again: the copy that runs, or the next one, measures it.</param>
    public Task SetAtOnceAsync(DeviceId device, int? files) => Task.Run(() =>
    {
        if (files is { } number)
            _drives.Choose(device, number);
        else
            _drives.Detect(device);
        _drives.Save();
    });

    /// <summary>Finds the programs that use the files and folders or what lies below them, in one search for all of them.</summary>
    /// <param name="paths">Full paths. One that is gone has no users.</param>
    /// <remarks>Call it after an operation met files in use, or when a person asks; never before an operation.</remarks>
    public Task<HolderReport> FindHoldersAsync(IReadOnlyList<string> paths, CancellationToken cancellationToken = default) =>
        RequestAsync(stop => _holders.FindAsync(paths, stop), cancellationToken);

    /// <summary>Loads the previous session's interrupted operations before exposing the engine for submissions.</summary>
    public static Task<OpenedFileOperations> OpenAsync(string directory, IndexClient? index = null,
        CancellationToken cancellationToken = default) => Task.Run(() =>
    {
        var recovery = new OperationRecovery(Path.GetFullPath(directory));
        var interrupted = recovery.Read(cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        var operations = new FileOperations(new OperationQueue(), Environment.ProcessorCount, index, recovery,
            DriveMemory.Load(Path.Join(Path.GetFullPath(directory), "drives.json")));
        var file = Path.Join(Path.GetFullPath(directory), "left.json");
        var left = LeftTransfers.Load(file);
        // A list that could not be read now is not replaced either.
        operations._leftFile = left is null ? null : file;
        return new OpenedFileOperations(operations, interrupted, left ?? []);
    }, cancellationToken);

    public Task<OperationRecoverySnapshot> ReadInterruptedOperationsAsync(CancellationToken cancellationToken = default) =>
        RequestAsync(stop => Task.Run(() => Recovery.Read(stop), stop), cancellationToken);

    /// <remarks>A Multi-Rename first returns each entry at a temporary name to its old name. A copy out first removes the
    /// files it left under a temporary name.</remarks>
    public Task<InterruptedDismissal> DismissOperationAsync(Guid id, CancellationToken cancellationToken = default) =>
        RequestAsync(stop => Task.Run(() => Recovery.Dismiss(id,
            static lease => lease.Intent is OperationRecovery.Saved.Extract ? ArchiveOperation.Restore(lease) : RenameOperation.Restore(lease),
            stop), stop), cancellationToken);

    /// <summary>Claims the saved transfer and continues it on the existing transfer lane.</summary>
    /// <remarks>A resumed Mirror also accepts the cleanup decision through <see cref="MirrorOperation"/>.</remarks>
    public TransferRun ContinueTransfer(InterruptedOperation interrupted,
        CancellationToken cancellationToken = default)
    {
        _ = Recovery;
        return Submit(() => _transfers.Continue(interrupted, cancellationToken, _transferStop.Token),
            static operation => operation.Completion,
            operation => Describe(operation, interrupted.Kind, interrupted.Source, interrupted.Destination));
    }

    /// <remarks>Call after the person chooses to continue permanently deleting the saved files and folder contents.</remarks>
    public Operation<DeleteProgress, DeleteReport> ContinueDelete(InterruptedOperation interrupted,
        CancellationToken cancellationToken = default)
    {
        _ = Recovery;
        if (interrupted.Kind != FileOperationKind.Delete)
            throw new ArgumentException("The interrupted operation is not a Delete.", nameof(interrupted));
        return Submit(() => _deletes.Continue(interrupted.Id, cancellationToken, _deleteStop.Token),
            static operation => operation.Completion,
            operation => Describe(operation, FileOperationKind.Delete, interrupted.Source, null));
    }

    /// <summary>Copies out the saved selection again. A file with the entry's size and time is kept as already current.</summary>
    /// <param name="password">The archive's password, asked again because the record never holds it.</param>
    public ExtractRun ContinueExtract(InterruptedOperation interrupted, string? password = null,
        CancellationToken cancellationToken = default)
    {
        if (interrupted.Kind != FileOperationKind.Extract)
            throw new ArgumentException("The interrupted operation is not a copy out.", nameof(interrupted));
        var recovery = Recovery;
        return Submit(() => _archives.Continue(recovery, interrupted, password, cancellationToken, _transferStop.Token),
            static operation => operation.Completion,
            operation => Describe(operation, FileOperationKind.Extract, interrupted.Source, interrupted.Destination));
    }

    /// <summary>Moves each entry that the interrupted Multi-Rename left at a temporary name to its new name.</summary>
    public Operation<RenameProgress, RenameReport> ContinueRename(InterruptedOperation interrupted,
        CancellationToken cancellationToken = default) =>
        Submit(() => _renames.Continue(interrupted, cancellationToken), static operation => operation.Completion,
            operation => Describe(operation, FileOperationKind.Rename, interrupted.Source, null));

    /// <summary>Renames the captured rows to their accepted preview names. It takes no disk and starts at once.</summary>
    /// <remarks>Pass the rows and the names that the preview gave them, in the same order.</remarks>
    public Operation<RenameProgress, RenameReport> StartRename(ImmutableArray<RenameRow> rows, ImmutableArray<RenameName> names,
        CancellationToken cancellationToken = default) =>
        Submit(() => _renames.Start(rows, names, cancellationToken), static operation => operation.Completion,
            operation => Describe(operation, FileOperationKind.Rename, rows.IsDefaultOrEmpty ? string.Empty : rows[0].Parent, null));

    /// <summary>Reverses the renames of a batch from this engine session, newest first.</summary>
    public Operation<RenameProgress, RenameReport> UndoRename(RenameReport report, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(report);
        return Submit(() => _renames.Undo(report, cancellationToken), static operation => operation.Completion,
            operation => Describe(operation, FileOperationKind.Rename,
                report.Moves.IsEmpty ? string.Empty : Path.GetDirectoryName(report.Moves[0].From)!, null));
    }

    private OperationRecovery Recovery => _recovery ??
        throw new InvalidOperationException("This engine session has no recovery directory.");

    internal bool HasRecovery => _recovery is not null;

    /// <summary>Reads what a Copy or Move of the selection would cost. It changes nothing and opens no file.</summary>
    /// <param name="kind">Copy or Move. Ask for a Sync or Mirror as for a Copy of its source folder.</param>
    /// <param name="replaced">The transfer that has not started and that the selection would replace: its room is free again. Null for
    /// a new transfer.</param>
    public Task<TransferFacts> ReadTransferFactsAsync(TransferSelection selection, FileOperationKind kind,
        CancellationToken cancellationToken = default, OperationId? replaced = null)
    {
        var source = selection.DescribeSource();
        return RequestAsync(stop => Task.Run(() => _transfers.ReadFactsAsync(source, selection.Destination, selection.Policy,
            kind == FileOperationKind.Move ? TransferAction.Move : TransferAction.Copy, replaced, volume => ReadAhead(volume, replaced), stop), stop), cancellationToken);
    }

    /// <returns>The bytes that the accepted transfers but one will still write to the volume, as far as they are known.</returns>
    private ulong ReadAhead(OperationVolume volume, OperationId? except)
    {
        AcceptedOperation?[] accepted;
        lock (_submissions)
            accepted = [.. _active.Where(static entry => !entry.Key.IsCompleted).Select(static entry => entry.Value)];
        return accepted.OfType<AcceptedOperation>().Where(operation => operation.Id != except).Aggregate(0UL, (sum, operation) => sum + Math.Min(operation.LeftToWrite(volume), ulong.MaxValue - sum));
    }

    public TransferRun StartMove(TransferSelection selection, CancellationToken cancellationToken = default) =>
        StartTransfer(selection, TransferAction.Move, cancellationToken);

    public TransferRun StartCopy(TransferSelection selection, CancellationToken cancellationToken = default) =>
        StartTransfer(selection, TransferAction.Copy, cancellationToken);

    /// <summary>Starts a Copy or Move in the place of one that has not started: it takes the place in the queue and the pause, and the
    /// earlier one ends. When the new one ends before it reached its destination, because it cannot go there or the person stopped
    /// it, the earlier one goes on. When Windows refused it a folder, it takes the place and lists its entries for a retry.</summary>
    /// <returns>Null when the earlier one has started or ended; then nothing changes.</returns>
    public TransferRun? Replace(OperationId earlier, TransferSelection selection, FileOperationKind kind, CancellationToken cancellationToken = default)
    {
        if (!_queue.Hold(earlier))
            return null;
        TransferRun run;
        try
        {
            run = StartTransfer(selection, kind == FileOperationKind.Move ? TransferAction.Move : TransferAction.Copy, cancellationToken, earlier);
        }
        catch
        {
            _queue.Release(earlier);
            throw;
        }
        // A Move within one volume does its work without a place.
        _ = run.Completion.ContinueWith(completed =>
        {
            if (completed.IsCompletedSuccessfully && run.CanRetry && completed.Result.PreparationFailure is null)
                _queue.Stop(earlier);
            else
                _queue.Release(earlier);
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        return run;
    }

    /// <remarks>Entries from several folders run as one operation: one turn that holds every source volume and the
    /// destination, one report and one recovery record. A source folder that cannot be read is reported and the others
    /// run. Two selected entries with one name each keep their content: the second gets a number, or the Skip policy skips it.</remarks>
    private TransferRun StartTransfer(TransferSelection selection, TransferAction action, CancellationToken token, OperationId? replaces = null)
    {
        var source = selection.DescribeSource();
        return Submit(() => _transfers.Start(source, selection.Destination, selection.Policy, action, token, _transferStop.Token, replaces),
            static operation => operation.Completion,
            operation => DescribeTransfer(operation, action == TransferAction.Move ? FileOperationKind.Move : FileOperationKind.Copy,
                source, selection.Destination.Path, selection.Claim));
    }

    /// <summary>Runs a Move again for entries that it left because programs used them. The other entries stay as they are,
    /// and a file that is already at the destination is not copied again.</summary>
    /// <param name="entries">Entries of <see cref="TransferReport.Blocked"/>, after the programs let go of them.</param>
    public TransferRun FinishMove(TransferReport earlier, IReadOnlyCollection<BlockedEntry> entries,
        CancellationToken cancellationToken = default)
    {
        if (earlier.Request is not { } request || entries.Count == 0)
            throw new ArgumentException("The Move left no entry in use.", nameof(entries));
        var paths = new EntryPaths(entries);
        var record = earlier.IsCoveredBy(paths) ? earlier.RecoveryId : null;
        return Finish(request.Narrow(paths), new(paths, earlier.Details, request.Name)
        {
            TakenOver = () => Supersede(record)
        }, cancellationToken);
    }

    /// <summary>Runs a Copy or Move again for items that it could not do, also while it still waits for answers. The other
    /// entries stay as they are.</summary>
    /// <param name="earlier">A run whose <see cref="TransferRun.CanRetry"/> is true.</param>
    /// <param name="items">Items of the run's <see cref="TransferProgress.Failures"/> or of its report.</param>
    /// <param name="existing">What happens to the files that the items meet at the destination; null keeps the rule of the
    /// earlier run.</param>
    /// <param name="asAdministrator">Runs the items in a second process of this program with administrator rights, for which Windows
    /// asks the person. After a No the items stay as they were.</param>
    public TransferRun Retry(TransferRun earlier, IReadOnlyCollection<TransferItem> items, CancellationToken cancellationToken = default,
        ExistingFiles? existing = null, StartAsAdministrator? asAdministrator = null)
    {
        if (earlier.Accepted is not { } request || items.Count == 0)
            throw new ArgumentException("The transfer left no item to try again.", nameof(items));
        string[] sources = [.. items.Select(static item => item.Source)];
        var paths = new EntryPaths(sources);
        var rest = request.Narrow(paths) with { Policy = existing ?? request.Policy };
        return Finish(rest, new(paths, items, request.Name)
        {
            TakenOver = () => Release(earlier, sources), RecordOwner = asAdministrator is null ? null : earlier.RecordOwner ?? earlier
        }, cancellationToken, asAdministrator is null ? null
            : stop => Administrator.Session.StartAsync(AdministratorOrders.For(rest, items), asAdministrator, stop));
    }

    /// <summary>Gives up items that a Copy or Move could not do. Once nothing else is left of it, the next session does not
    /// offer to continue it.</summary>
    public void Release(TransferRun earlier, IEnumerable<string> sources) => Supersede(earlier.Release(sources));

    /// <summary>Saves the files that the transfers still list, for the next session. Call it after <see cref="ShutdownAsync"/>, because
    /// only then it is known what each run did.</summary>
    public void SaveLeft(IEnumerable<LeftFiles> left)
    {
        if (_leftFile is { } file)
            LeftTransfers.Save(file, left);
    }

    private void Supersede(Guid? record)
    {
        if (record is { } unneeded)
            _recovery?.Supersede(unneeded);
    }

    /// <summary>Does the orders of the window in the process that has administrator rights.</summary>
    internal Task ServeAsync(AdministratorOrders orders, Stream pipe)
    {
        if (orders.Delete is { } deletion)
        {
            var delete = FinishDelete(deletion.Folders, deletion.Entries, leftovers: null, ask: null, CancellationToken.None);
            return Administrator.ServeAsync(delete, _queue, pipe, static progress => new() { Delete = progress }, static report => new()
            {
                EndedDelete = new(report.Items, report.Bytes, report.Stopped, [.. report.Issues], report.Failure, [.. report.Finished])
            });
        }

        var ordered = orders.Transfer ?? throw new JsonException();
        var accepted = ordered.Accept();
        accepted.SelectedNames.NoteGiven();
        var run = Finish(accepted, new(new EntryPaths(ordered.Entries), ordered.Items, ordered.Name) { TakenOver = static () => { } }, CancellationToken.None, serves: true);
        var (failures, handled) = (0, 0);
        return Administrator.ServeAsync(run, _queue, pipe, progress => new() { Transfer = Read(progress) }, report => new()
        {
            EndedTransfer = new(report.Details, report.Stopped, report.PreparationFailure, report.Counts, report.DestinationFailure, report.Unreached,
                [.. accepted.Names.Where(static name => name.IsNumberedFolder), .. accepted.SelectedNames.Given], Read(run.ReadProgress().Progress))
        });

        AdministratorUpdate.TransferChange Read(TransferProgress progress)
        {
            var change = AdministratorUpdate.TransferChange.From(progress, failures, handled);
            (failures, handled) = (progress.Failures.Count, progress.Handled.Count);
            return change;
        }
    }

    private TransferRun Finish(AcceptedTransfer rest, UnfinishedTransfer unfinished, CancellationToken token,
        Func<CancellationToken, Task<(Administrator.Session?, int)>>? ask = null, bool serves = false) =>
        Submit(() => _transfers.Finish(rest, unfinished, token, _transferStop.Token, ask, serves), static operation => operation.Completion,
            operation => DescribeTransfer(operation, rest.Action == TransferAction.Move ? FileOperationKind.Move : FileOperationKind.Copy,
                rest.Source, rest.Destination));

    public TransferRun StartSync(string source, string destination,
        CancellationToken cancellationToken = default) =>
        StartSync(new TransferSource.Folder(source), new TransferDestination.Root(destination), cancellationToken);

    /// <summary>Synchronizes to an explicit destination root and verifies the captured source identity when available.</summary>
    public TransferRun StartSync(FolderReference source, string destination,
        CancellationToken cancellationToken = default) =>
        StartSync(source, new TransferDestination.Root(destination), cancellationToken);

    public TransferRun StartSync(FolderReference source, TransferDestination destination,
        CancellationToken cancellationToken = default) =>
        StartSync(new TransferSource.Folder(source.Path, source.Identity), destination, cancellationToken);

    /// <summary>Synchronizes by the rule of a comparison the person saw, and acts as it listed each file that is still
    /// as it was listed. A file that changed after the comparison is compared again and counted in
    /// <see cref="TransferReport.ChangedAfterComparison"/>. An interrupted run continues by the rule alone.</summary>
    public TransferRun StartSync(FolderReference source, string destination, ComparedTrees compared,
        CancellationToken cancellationToken = default) =>
        StartSync(ComparedSource(source, compared), new TransferDestination.Root(destination), cancellationToken);

    private static TransferSource.Folder ComparedSource(FolderReference source, ComparedTrees compared) =>
        new(source.Path, source.Identity) { Match = compared.Match, Compared = compared.Entries };

    internal TransferRun StartSync(string source, string destination, MirrorOutputs outputs,
        CancellationToken token) => StartSync(new TransferSource.Folder(source), new TransferDestination.Root(destination), token, outputs);

    private TransferRun StartSync(TransferSource.Folder source, TransferDestination destination,
        CancellationToken token, MirrorOutputs? outputs = null) =>
        Submit(() => _transfers.StartSync(source, destination, token, _transferStop.Token, outputs), static operation => operation.Completion,
            operation => DescribeTransfer(operation, FileOperationKind.Sync, source, destination.Path));

    public MirrorOperation StartMirror(string source, string destination, CancellationToken cancellationToken = default) =>
        StartMirror(new FolderReference(source), destination, cancellationToken);

    /// <summary>Mirrors to an explicit destination root, checking the captured source identity before any changes.</summary>
    public MirrorOperation StartMirror(FolderReference source, string destination, CancellationToken cancellationToken = default) =>
        StartMirror(source, new TransferDestination.Root(destination), cancellationToken);

    public MirrorOperation StartMirror(FolderReference source, TransferDestination destination, CancellationToken cancellationToken = default) =>
        StartMirror(new TransferSource.Folder(source.Path, source.Identity), destination, cancellationToken);

    /// <summary>Mirrors as <see cref="StartSync(FolderReference, string, ComparedTrees, CancellationToken)"/> synchronizes,
    /// then asks before it deletes the destination's extra entries.</summary>
    public MirrorOperation StartMirror(FolderReference source, string destination, ComparedTrees compared,
        CancellationToken cancellationToken = default) =>
        StartMirror(ComparedSource(source, compared), new TransferDestination.Root(destination), cancellationToken);

    private MirrorOperation StartMirror(TransferSource.Folder folder, TransferDestination destination, CancellationToken cancellationToken) =>
        Submit(() => _transfers.StartMirror(folder, destination, cancellationToken, _transferStop.Token),
            static operation => operation.Completion,
            operation => DescribeTransfer(operation, FileOperationKind.Mirror, folder, destination.Path));

    /// <summary>Reviews the destination-only entries between two existing folders. Dispose the available review.</summary>
    public Task<MirrorReviewOutcome> ReviewMirrorAsync(string source, string destination,
        CancellationToken cancellationToken = default) =>
        RequestAsync(stop => MirrorReview.ReadAsync(source, destination, _queue, stop), cancellationToken);

    /// <summary>Compares the source tree with the destination tree by the rule Sync applies, as work of the
    /// transfer lane. It yields pages while it reads, then one <see cref="TreeComparisonStep.Compared"/> or
    /// <see cref="TreeComparisonStep.Failed"/>, and it ends without either when it is stopped.</summary>
    /// <param name="listSame">Lists the files that are the same; otherwise they are only counted.</param>
    /// <param name="match">The rule that calls two files the same. By content reads only files that the size and date
    /// rule already calls the same.</param>
    public async IAsyncEnumerable<TreeComparisonStep> CompareTreesAsync(string source, string destination, bool listSame,
        FileMatch match, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var pages = Channel.CreateBounded<TreeComparisonStep.Page>(
            new BoundedChannelOptions(2) { SingleReader = true, SingleWriter = true });
        var comparing = RequestAsync(token => TreeComparison.ReadAsync(source, destination, listSame, match, _queue, pages.Writer, token),
            stop.Token);
        try
        {
            await foreach (var page in pages.Reader.ReadAllAsync(stop.Token).ConfigureAwait(false))
                yield return page;
            if (await comparing.ConfigureAwait(false) is { } outcome)
                yield return outcome;
        }
        finally
        {
            await stop.CancelAsync().ConfigureAwait(false);
            await ((Task)comparing).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    /// <remarks>Call after the person confirms replacing any checksum files that exist.</remarks>
    public Operation<ChecksumProgress, ChecksumCreateReport> StartCreateChecksums(ChecksumCreation request,
        CancellationToken cancellationToken = default) =>
        Submit(() => _checksums.Create(request, cancellationToken, _transferStop.Token), static operation => operation.Completion);

    public Operation<ChecksumProgress, ChecksumVerifyReport> StartVerifyChecksums(ImmutableArray<ChecksumSource> sources,
        CancellationToken cancellationToken = default) =>
        Submit(() => _checksums.Verify(sources, cancellationToken, _transferStop.Token), static operation => operation.Completion);

    /// <summary>Finds the files below the folders that are copies of each other. It lists them from the index where the
    /// index holds the whole folder, else from the disk, and reads contents in the Transfers lane on their devices, so
    /// it waits behind a copy on the same disk. A stop keeps the groups confirmed so far.</summary>
    /// <exception cref="ArgumentException">A folder is not a valid path, or the request asks for nothing to compare.</exception>
    public DuplicateFinding StartFindDuplicates(DuplicateSearch request,
        CancellationToken cancellationToken = default) =>
        Submit(() => _duplicates.Start(request, cancellationToken, _transferStop.Token), static operation => operation.Completion);

    /// <summary>Writes each requested archive in turn as one operation, as Pack with separate archives asks. A source
    /// folder that cannot be opened fails only its archives. The report has one part for each request, in order.</summary>
    public Operation<ArchiveProgress, ImmutableArray<ArchiveCreateReport>> StartCreateArchive(ImmutableArray<ArchiveCreation> requests,
        CancellationToken cancellationToken = default) =>
        Submit(() => _archives.Create(requests, cancellationToken, _transferStop.Token), static operation => operation.Completion);

    /// <summary>Tests the opened archive as Total Commander's Test archive does: reads every file and reports the damaged
    /// ones. It writes nothing and runs in the Transfers lane on the archive's devices.</summary>
    public Operation<ArchiveProgress, ArchiveTestReport> StartTestArchive(OpenedArchive archive,
        CancellationToken cancellationToken = default) =>
        Submit(() => _archives.Test(archive, cancellationToken, _transferStop.Token), static operation => operation.Completion);

    /// <summary>Copies out of each selected archive in turn as one operation, as Unpack of several archives asks. An archive
    /// that cannot be opened or read is reported, and the others still run. The report has one part for each selection, in
    /// order.</summary>
    public ExtractRun StartExtract(ImmutableArray<ExtractSelection> selections,
        CancellationToken cancellationToken = default) =>
        Submit(() => _archives.Extract(selections, cancellationToken, _transferStop.Token), static operation => operation.Completion,
            operation => Describe(operation, FileOperationKind.Extract,
                SourceFolder.CommonFolder(selections.Select(static selection => selection.Archive.Path)),
                SourceFolder.CommonFolder(selections.Select(static selection => selection.Destination))));

    /// <summary>Sets and clears attributes and the modified time of the selected rows. It waits in the Transfers lane.</summary>
    /// <remarks>Pass the folder reference captured with the selection. It never enters a link to a folder.</remarks>
    public Operation<AttributeProgress, AttributeReport> StartChangeAttributes(FolderReference folder,
        ImmutableArray<FolderEntry> entries, AttributeChange change, CancellationToken cancellationToken = default) =>
        StartChangeAttributes([new SourceFolder(folder, entries)], change, cancellationToken);

    /// <summary>Changes the entries of several folders as one operation: one turn that holds every volume and one report.
    /// A folder that cannot be opened is reported and the others change.</summary>
    /// <remarks>Name each folder once, with the reference captured with its entries.</remarks>
    public Operation<AttributeProgress, AttributeReport> StartChangeAttributes(ImmutableArray<SourceFolder> folders,
        AttributeChange change, CancellationToken cancellationToken = default)
    {
        if (folders.IsDefaultOrEmpty)
            throw new ArgumentException("Attributes requires a folder.", nameof(folders));
        var source = SourceFolder.CommonFolder(folders.Select(static folder => folder.Folder.Path));
        return Submit(() => _attributes.Start(new(folders, change), cancellationToken, _transferStop.Token),
            static operation => operation.Completion, operation => Describe(operation, FileOperationKind.Attributes, source, null));
    }

    /// <remarks>Call after confirming permanent Delete with the selected rows from the captured folder.</remarks>
    public Operation<DeleteProgress, DeleteReport> StartDelete(string folder, ImmutableArray<FolderEntry> entries,
        CancellationToken cancellationToken = default) => StartDelete(new FolderReference(folder), entries, cancellationToken);

    /// <remarks>Call after confirming permanent Delete. Pass the folder reference captured with the selection.</remarks>
    public Operation<DeleteProgress, DeleteReport> StartDelete(FolderReference folder, ImmutableArray<FolderEntry> entries,
        CancellationToken cancellationToken = default) => StartDelete([new SourceFolder(folder, entries)], cancellationToken);

    /// <summary>Deletes the entries of several folders permanently as one operation: one turn that holds every volume,
    /// one report and one recovery record. A folder that cannot be read is reported and the others run.</summary>
    /// <remarks>Call after confirming permanent Delete. Name each folder once. The review of overlaps with transfers
    /// covers one folder, so this Delete is never queued behind a transfer.</remarks>
    public Operation<DeleteProgress, DeleteReport> StartDelete(ImmutableArray<SourceFolder> folders,
        CancellationToken cancellationToken = default)
    {
        if (folders.IsDefaultOrEmpty)
            throw new ArgumentException("A Delete requires a folder.", nameof(folders));
        var source = SourceFolder.CommonFolder(folders.Select(static folder => folder.Folder.Path));
        return Submit(() => _deletes.Start(new(folders), cancellationToken, _deleteStop.Token),
            static operation => operation.Completion, operation => Describe(operation, FileOperationKind.Delete, source, null));
    }

    /// <summary>Runs a confirmed Delete again for entries that it left because programs used them, and removes the folders
    /// above them that are empty then. Everything else in the selected folders stays.</summary>
    /// <param name="entries">Entries of <see cref="DeleteReport.Blocked"/>, after the programs let go of them.</param>
    /// <param name="asAdministrator">As for <see cref="Retry"/>.</param>
    public Operation<DeleteProgress, DeleteReport> FinishDelete(DeleteReport earlier, IReadOnlyCollection<BlockedEntry> entries,
        CancellationToken cancellationToken = default, StartAsAdministrator? asAdministrator = null) =>
        FinishDelete(earlier.Sources, entries, earlier.Leftovers, asAdministrator is null ? null
            : (folders, stop) => Administrator.Session.StartAsync(AdministratorOrders.For(folders, entries), asAdministrator, stop), cancellationToken);

    /// <param name="ask">Has Windows ask the person about the entries of the given folders, for a run as administrator.</param>
    private Operation<DeleteProgress, DeleteReport> FinishDelete(ImmutableArray<SourceFolder> folders, IReadOnlyCollection<BlockedEntry> entries,
        DeleteLeftovers? leftovers, Func<ImmutableArray<SourceFolder>, CancellationToken, Task<(Administrator.Session?, int)>>? ask,
        CancellationToken cancellationToken)
    {
        var paths = new EntryPaths(entries);
        ImmutableArray<SourceFolder> rest = [.. folders
            .Select(folder => folder with { Entries = paths.Narrow(folder.Folder.Path, folder.Entries) })
            .Where(static folder => !folder.Entries.IsEmpty)];
        if (rest.IsEmpty)
            throw new ArgumentException("The Delete left no entry in use.", nameof(entries));
        var selection = new DeleteSelection(rest)
        {
            Unfinished = paths,
            Leftovers = leftovers,
            Ask = ask is null ? null : stop => ask(rest, stop)
        };
        var source = SourceFolder.CommonFolder(rest.Select(static folder => folder.Folder.Path));
        return Submit(() => _deletes.Start(selection, cancellationToken, _deleteStop.Token),
            static operation => operation.Completion, operation => Describe(operation, FileOperationKind.Delete, source, null));
    }

    /// <summary>Gives up entries that a Delete could not remove. Once nothing else is left of it, the next session does not offer to
    /// continue it.</summary>
    public void Release(DeleteReport earlier, IEnumerable<string> entries)
    {
        if (earlier.Leftovers is { } leftovers && leftovers.Settle(entries, []))
            Supersede(leftovers.Record);
    }

    /// <remarks>Call after confirming Queue. A review can be accepted once in the session that provided it.</remarks>
    public Operation<DeleteProgress, DeleteReport> QueueDelete(DeleteOverlaps review, CancellationToken cancellationToken = default) =>
        Submit(() =>
        {
            if (review.Reviewed is not { } selection || selection.Session != this || !selection.TryAccept())
                throw new InvalidOperationException("This Delete review cannot be queued in this session.");
            return _deletes.Start(new([new SourceFolder(selection.Folder, selection.Entries)], selection), cancellationToken,
                _deleteStop.Token);
        }, static operation => operation.Completion,
            operation => Describe(operation, FileOperationKind.Delete, review.Reviewed!.Folder.Path, null));

    /// <summary>Counts overlaps with the transfers of this session and the interrupted Copy, Move, Sync and Mirror
    /// operations, using held folder identities and paths known when the review starts.</summary>
    /// <remarks>Pass the folder reference captured with the selection. The review opens neither folder; it reads
    /// the recovery records of interrupted operations.</remarks>
    public Task<DeleteOverlaps> ReviewDeleteAsync(FolderReference folder, ImmutableArray<FolderEntry> entries,
        CancellationToken cancellationToken = default) => RequestAsync(stop =>
    {
        ImmutableArray<ActiveTransfer> running;
        lock (_submissions)
            running = [.. _active.Where(static entry => !entry.Key.IsCompleted && entry.Value?.Transfer is not null)
                .Select(static entry => new RunningTransfer(entry.Value!.Transfer!, (Task<TransferReport>)entry.Key))];
        return Task.Run(() =>
        {
            ImmutableArray<ActiveTransfer> interrupted = _recovery is { } recovery
                ? [.. recovery.ReadInterruptedTransfers(stop).Select(record =>
                    InterruptedTransfer.From(record.Id, record.Saved, recovery.ObserveTransfer(record.Id)))]
                : [];
            return DeleteOverlapReview.Read(folder, entries, running.AddRange(interrupted), this, stop);
        }, stop);
    }, cancellationToken);

    private void PublishScope(Operation<TransferProgress, TransferReport> operation, TransferScope scope)
    {
        lock (_submissions)
        {
            if (_active.TryGetValue(operation.Completion, out var accepted) && accepted is not null)
                accepted.Transfer = scope;
        }
    }

    /// <summary>Captures accepted work and the recovery records it currently owns without reading storage.</summary>
    public ImmutableArray<ExitOperation> ReadExit()
    {
        lock (_submissions)
            return [.. _active.Where(static entry => !entry.Key.IsCompleted && entry.Value is not null)
                .Select(static entry => entry.Value!.ReadExit())];
    }

    /// <remarks>Includes prepared turns in queue order. The operation handle also covers preparation and completion.</remarks>
    public OperationQueueSnapshot ReadQueue()
    {
        var snapshot = _queue.Snapshot();
        return new(snapshot.Sequence, snapshot.Turns.Select(static turn =>
            new OperationTurn(turn.Turn, turn.Lane, turn.Mode, turn.IsPaused, turn.StalledTransfer)
            {
                BlockingTransfer = turn.BlockingTransfer,
                BlockingRecovery = turn.Blocker?.Interrupted,
                WaitsFor = turn.WaitsFor,
                Drives = turn.Drives
            }).ToImmutableArray());
    }

    public Task WaitForQueueChangeAsync(long sequence, CancellationToken cancellationToken = default) =>
        _queue.WaitForChangeAsync(sequence, cancellationToken);

    public bool SetPaused(OperationId operation, bool paused)
    {
        lock (_submissions)
            return _shutdown is null && _queue.SetPaused(operation, paused);
    }

    /// <remarks>Pass null to move the operation to the end of its lane.</remarks>
    public bool MoveBefore(OperationId operation, OperationId? before)
    {
        lock (_submissions)
            return _shutdown is null && _queue.MoveBefore(operation, before);
    }

    /// <remarks>Signals operations already accepted in this lane, including preparation. Their handles report completion.</remarks>
    public Task StopLaneAsync(OperationLane lane)
    {
        lock (_submissions)
        {
            if (_shutdown is not null)
                return Task.CompletedTask;
            CancellationTokenSource stopped;
            switch (lane)
            {
                case OperationLane.Transfers:
                    stopped = _transferStop;
                    _transferStop = new();
                    break;
                case OperationLane.Deletes:
                    stopped = _deleteStop;
                    _deleteStop = new();
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(lane));
            }
            _queue.StopLane(lane);
            var request = CancelAsync(stopped);
            Track(request);
            return request;
        }
    }

    /// <summary>Stops accepting requests and signals accepted work to stop.</summary>
    /// <returns>True if admitted work and cancellation have settled within ten seconds.</returns>
    public Task<bool> ShutdownAsync()
    {
        lock (_submissions)
            return _shutdown ??= FinishShutdownAsync([.. _active.Keys]);
    }

    private async Task<bool> FinishShutdownAsync(Task[] pending)
    {
        var cancelling = Task.Run(async () =>
        {
            var closing = CancelAsync(_closing);
            _queue.StopLane(OperationLane.Deletes);
            _queue.StopLane(OperationLane.Transfers);
            await Task.WhenAll(closing, CancelAsync(_transferStop), CancelAsync(_deleteStop)).ConfigureAwait(false);
        });
        var settled = Task.WhenAll(pending.Append(cancelling)).ContinueWith(static completed => { _ = completed.Exception; },
            CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        try
        {
            await settled.ContinueWith(_ => _drives.Save(), CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default)
                .WaitAsync(ExitLimit).ConfigureAwait(false);
            return true;
        }
        catch (TimeoutException)
        {
            return false;
        }
    }

    private T Submit<T>(Func<T> start, Func<T, Task> completion, Func<T, AcceptedOperation>? describe = null)
    {
        lock (_submissions)
        {
            ObjectDisposedException.ThrowIf(_shutdown is not null, this);
            var operation = start();
            Track(completion(operation), describe?.Invoke(operation));
            return operation;
        }
    }

    private Task<T> RequestAsync<T>(Func<CancellationToken, Task<T>> run, CancellationToken token) =>
        Submit(async () =>
        {
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(token, _closing.Token);
            return await run(stop.Token).ConfigureAwait(false);
        }, static completion => completion);

    private void Track(Task task, AcceptedOperation? operation = null)
    {
        if (!_active.TryAdd(task, operation))
            return;
        _ = task.ContinueWith(static (completed, owner) =>
        {
            _ = completed.Exception;
            var session = (FileOperations)owner!;
            lock (session._submissions)
                session._active.Remove(completed);
        }, this, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    private static async Task CancelAsync(CancellationTokenSource source)
    {
        using (source)
            await source.CancelAsync().ConfigureAwait(false);
    }

    private static AcceptedOperation Describe<TProgress, TReport>(Operation<TProgress, TReport> operation,
        FileOperationKind kind, string source, string? destination) where TProgress : struct =>
        new(new(operation.Id, kind, source, destination), () => operation.HasRecoveryRecord);

    private static AcceptedOperation DescribeTransfer(Operation<TransferProgress, TransferReport> operation,
        FileOperationKind kind, TransferSource source, string destination, TransferClaim? claim = null)
    {
        var accepted = Describe(operation, kind, source.Path, destination);
        accepted.Transfer = new(operation.Id, kind, source, destination);
        accepted.Claim = claim;
        accepted.ReadTransfer = () => operation.ReadProgress().Progress;
        return accepted;
    }

    private sealed class AcceptedOperation(ExitOperation request, Func<bool> hasRecoveryRecord)
    {
        internal OperationId Id => request.Id;
        internal TransferScope? Transfer { get; set; }
        internal TransferClaim? Claim { get; set; }
        internal Func<TransferProgress>? ReadTransfer { get; set; }

        /// <summary>The bytes that a transfer will still write to the volume, by its claim. One without a claim, such as a Sync or
        /// a continued transfer, takes nothing here: its total also counts the files that the destination already has.</summary>
        internal ulong LeftToWrite(OperationVolume volume) =>
            Claim is { } claim && claim.Volume == volume.Id && ReadTransfer?.Invoke() is { } progress
                ? claim.Left(progress.BytesSettled + progress.BytesTaken) : 0;

        internal ExitOperation ReadExit() => request with
        {
            Source = Transfer?.Source.Path ?? request.Source,
            Destination = Transfer is { DestinationName: { } name } transfer ? Path.Join(transfer.Destination, name)
                : Transfer?.Destination ?? request.Destination,
            HasRecoveryRecord = hasRecoveryRecord()
        };
    }
}
