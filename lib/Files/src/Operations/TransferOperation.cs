using System.Collections.Immutable;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Text.Json.Serialization;
using Syno.Index;
using static Syno.Files.EntryEdits;

namespace Syno.Files;

/// <param name="Sources">The selected entries by the folder that holds them, each folder once. A Copy or Move takes
/// the entries of every folder into <paramref name="Destination"/> as one operation.</param>
public sealed record TransferSelection(ImmutableArray<SourceFolder> Sources, TransferDestination Destination, ExistingFiles Policy)
{
    public TransferSelection(FolderReference Source, TransferDestination Destination, ImmutableArray<FolderEntry> Entries,
        ExistingFiles Policy) : this([new SourceFolder(Source, Entries)], Destination, Policy) { }

    public TransferSelection(string Source, TransferDestination Destination, ImmutableArray<FolderEntry> Entries, ExistingFiles Policy)
        : this(new FolderReference(Source), Destination, Entries, Policy) { }

    public TransferSelection(string Source, string Destination, ImmutableArray<FolderEntry> Entries, ExistingFiles Policy)
        : this(new FolderReference(Source), new TransferDestination.Folder(Destination), Entries, Policy) { }

    /// <summary>Copy or Move takes only the files that match, in the selection and in every folder below it.
    /// The entries it leaves out stay where they are and are counted in <see cref="TransferCounts.LeftOut"/>.</summary>
    public NameMask? Filter { get; init; }

    /// <summary>Each entry keeps its folder's path below this folder, so an entry of "C:\Base\a\b" goes to
    /// "Destination\a\b", and missing folders are created. Null puts every entry directly into the destination.</summary>
    /// <remarks>An entry whose folder is not below it stays where it is and is reported.</remarks>
    public string? RelativeBase { get; init; }

    /// <summary>Reads each copied file back from the disk and compares it with the source. A copy that differs stays
    /// and is reported; a Move then keeps its source.</summary>
    public bool Verify { get; init; }

    /// <summary>What the transfer will write, from <see cref="TransferFacts.Claim"/>; null when nobody asked.</summary>
    public TransferClaim? Claim { get; init; }

    internal TransferSource DescribeSource()
    {
        if (Sources.IsDefaultOrEmpty)
            throw new ArgumentException("A transfer requires a source folder.", nameof(Sources));
        SourceFolder[] selected = [.. Sources.Where(static source => !source.Entries.IsDefaultOrEmpty)];
        return selected.Length > 1 ? new TransferSource.Selections([.. selected.Select(Part)])
            : Part(selected.Length == 1 ? selected[0] : Sources[0]);

        TransferSource.Selection Part(SourceFolder source) => new(source.Folder.Path, source.Entries, source.Folder.Identity)
        {
            Filter = Filter,
            RelativeBase = RelativeBase,
            Verify = Verify
        };
    }
}

internal enum TransferAction { Copy, Move }
internal abstract record TransferSource(string Path, FileIdentity? Identity)
{
    internal sealed record Selection(string Path, ImmutableArray<FolderEntry> Entries, FileIdentity? Identity = null)
        : TransferSource(Path, Identity)
    {
        internal NameMask? Filter { get; init; }
        internal string? RelativeBase { get; init; }
        internal bool Verify { get; init; }

        /// <summary>The rule of the Sync or Mirror whose failures these are; the default for the person's own selection.</summary>
        internal FileMatch Match { get; init; }

        internal ImmutableArray<FolderEntry> Taken => Filter?.TakenFrom(Entries) ?? Entries;
    }
    internal sealed record Folder(string Path, FileIdentity? Identity = null) : TransferSource(Path, Identity)
    {
        /// <summary>The rule that calls a destination file current; the recovery record keeps it.</summary>
        internal FileMatch Match { get; init; }

        /// <summary>The entries of the comparison the person saw, which a new run follows; null compares every file
        /// by <see cref="Match"/>.</summary>
        internal IReadOnlyList<TreeEntry>? Compared { get; init; }
    }

    /// <summary>The selections of several folders that one Copy or Move takes into one destination.</summary>
    /// <remarks><see cref="TransferSource.Path"/> is the folder that holds them all, for display.</remarks>
    internal sealed record Selections(ImmutableArray<Selection> Folders)
        : TransferSource(SourceFolder.CommonFolder(Folders.Select(static folder => folder.Path)), Identity: null);

    /// <summary>The folders the transfer reads, in order.</summary>
    internal ImmutableArray<TransferSource> Parts => this is Selections several
        ? ImmutableArray<TransferSource>.CastUp(several.Folders) : [this];

    /// <summary>The copy filter, which every selection of one request shares.</summary>
    internal NameMask? CopyFilter => (Parts[0] as Selection)?.Filter;

    /// <summary>The folder below which entries keep their folder paths, which every selection of one request shares.</summary>
    internal string? KeptFoldersBase => (Parts[0] as Selection)?.RelativeBase;

    /// <summary>Whether each copy is read back and compared, which every selection of one request shares.</summary>
    internal bool Verifies => (Parts[0] as Selection)?.Verify == true;

    /// <summary>The rule that calls a destination file current, which every selection of one request shares.</summary>
    internal FileMatch MatchRule => Parts[0] switch
    {
        Folder folder => folder.Match,
        Selection selection => selection.Match,
        _ => default
    };

    /// <summary>The entries a Move takes from each folder.</summary>
    internal TakenEntries TakenFolders =>
        new([.. Parts.OfType<Selection>().Select(static part => new SourceFolder(new FolderReference(part.Path, part.Identity), part.Taken))]);
}

public enum TransferConflict { Replacement, DifferentKind, AmbiguousName, ContentMismatch, UnverifiedContent }

public abstract record TransferItem(string Source)
{
    /// <summary>Whether the transfer could not do the item itself. A folder that only holds such an item has not failed.</summary>
    public bool HasFailed => this is Conflict or
        Edit { Outcome: not (EntryEditOutcome.Applied or EntryEditOutcome.Unchanged) } or
        Copied { RemovalFailure: not (EntryEditOutcome.Applied or EntryEditOutcome.Unchanged) };

    /// <summary>The file that this transfer wrote at the destination and that is not known to be a whole copy. Another try
    /// replaces it whatever the policy for existing files is, because it is not the person's file.</summary>
    [JsonInclude]
    internal EntryIdentity? Leftover { get; init; }

    /// <summary>An output left with part of the source's bytes, which the recovery record names for Continue.</summary>
    /// <param name="Failure">The outcome to report for a copy that failed or a resume that did not finish; null for a
    /// copy that was stopped.</param>
    internal sealed record InterruptedOutput(string Source, EntryIdentity Identity, EntryEditOutcome? Failure = null)
        : TransferItem(Source);
    public sealed record Edit(string Source, EntryEditOutcome Outcome) : TransferItem(Source);
    public sealed record Kept(string Source, bool AlreadyCurrent) : TransferItem(Source)
    {
        /// <summary>The file at the destination that "replace older files" kept because the source is not newer; null for
        /// another reason to keep one.</summary>
        [JsonInclude]
        public KeptFile? Existing { get; internal init; }

        /// <summary>The destination has the copy that this transfer made before its drive went away.</summary>
        internal bool IsOwn { get; init; }
    }
    public sealed record Conflict(string Source, string Destination, TransferConflict Reason) : TransferItem(Source);
    public sealed record Folder(string Source, string Destination, bool Completed, bool SourceRemoved) : TransferItem(Source);
    public sealed record Copied(string Source, string Destination, EntryEditOutcome RemovalFailure) : TransferItem(Source)
    {
        /// <summary>The confirmed copy; null when it was not confirmed, and then the source must stay.</summary>
        [JsonInclude]
        internal ConfirmedCopy? Output { get; init; }
    }
}

/// <param name="IsSameDate">Both files have one date and different sizes; otherwise the kept file is newer.</param>
public sealed record KeptFile(string Path, FileVersion Source, FileVersion Version, bool IsSameDate);

/// <param name="Source">The source file as it was when it was copied.</param>
internal sealed record ConfirmedCopy(EntryIdentity Identity, TransferEntry Source);

/// <param name="LeftOut">Entries the copy filter left out; a folder it leaves out by name counts once, without its contents.
/// A folder left out because it would stay empty counts once, after the entries inside it.</param>
public readonly record struct TransferCounts(long Completed = 0, long AlreadyCurrent = 0, long Skipped = 0, long LeftOut = 0)
{
    internal TransferCounts Add(TransferCounts counts) => new(Completed + counts.Completed,
        AlreadyCurrent + counts.AlreadyCurrent, Skipped + counts.Skipped, LeftOut + counts.LeftOut);
}

/// <summary>The selected work as estimated from the listing and the index.</summary>
public readonly record struct TransferEstimate(ulong Items, ulong Bytes);

/// <remarks>BytesReady includes the verified prefix of a continued file. TotalBytes is unknown
/// until the copy reports its size and includes all streams when Windows copies the file.</remarks>
public readonly record struct TransferFileProgress(string Name, ulong BytesReady = 0, ulong? TotalBytes = null)
{
    /// <summary>The bytes read back and compared so far, once the copy is written and its read-back has started;
    /// null before that and when the transfer does not verify.</summary>
    public ulong? BytesVerified { get; init; }
    /// <summary>What the copy takes of the drive: the whole file as soon as its size is known, because Windows gives it that size
    /// at the start.</summary>
    internal ulong BytesTaken => Math.Max(TotalBytes ?? 0, BytesReady);
}

/// <remarks>BytesTransferred counts newly written bytes reported by the copy, including unfinished copies.</remarks>
public readonly record struct TransferProgress(TransferCounts Counts, ulong BytesTransferred, TransferEstimate? Estimate = null)
    : IQuestionProgress<TransferProgress>
{
    /// <summary>The copy that started last, while it runs.</summary>
    public TransferFileProgress? CurrentFile { get; internal init; }
    internal TransferStallWatch.CopyFile? CurrentCopy { get; init; }
    /// <summary>Known bytes from settled outcomes, including files kept, skipped or left out by the filter.</summary>
    /// <remarks>A settled copy adds at least the bytes it made ready, so BytesSettled plus BytesInFlight never
    /// decreases; a failed copy adds only those.</remarks>
    public ulong BytesSettled { get; internal init; }
    /// <summary>The ready bytes of every copy that has started and is not settled yet,
    /// including the verified prefix of a continued file.</summary>
    public ulong BytesInFlight { get; internal init; }
    /// <summary>The <see cref="TransferFileProgress.BytesTaken"/> of the same copies.</summary>
    internal ulong BytesTaken { get; init; }
    /// <summary>True when each copy is read back and compared; the read-back is as much work as the copy.</summary>
    public bool Verifies { get; internal init; }
    /// <summary>The bytes the read-back has finished with: those read back and compared, and the settled bytes of every
    /// file that needed no read-back, such as a skipped one. It reaches <see cref="BytesSettled"/> at the end.</summary>
    public ulong BytesVerified { get; internal init; }
    internal ImmutableDictionary<TransferQuestionId, TransferQuestion>? PendingQuestions { get; init; }
    public ImmutableDictionary<TransferQuestionId, TransferQuestion> Questions =>
        PendingQuestions ?? ImmutableDictionary<TransferQuestionId, TransferQuestion>.Empty;
    internal ImmutableList<TransferFailure>? FoundFailures { get; init; }
    /// <summary>The items that the transfer could not do so far or left because the file at the destination is not older, in
    /// the order it met them. A file that waits for an answer is a question instead.</summary>
    public ImmutableList<TransferFailure> Failures => FoundFailures ?? ImmutableList<TransferFailure>.Empty;
    internal ImmutableList<string>? HandledEntries { get; init; }
    /// <summary>The source paths that the person waits for and that the transfer is finished with: files whose question was
    /// answered, and the entries a <see cref="FileOperations.Retry"/> was started for. One that failed again is in
    /// <see cref="Failures"/> instead, and one that the transfer did not reach is in neither. A path can stand here twice.</summary>
    public ImmutableList<string> Handled => HandledEntries ?? ImmutableList<string>.Empty;
    TransferProgress IQuestionProgress<TransferProgress>.WithQuestions(
        ImmutableDictionary<TransferQuestionId, TransferQuestion>? pending) => this with { PendingQuestions = pending };
    public MirrorQuestion? MirrorQuestion { get; internal init; }
    /// <summary>The drive or share that went away and that the transfer waits for, such as "E:"; null when it waits for none.</summary>
    public string? Unreachable { get; internal init; }
    /// <summary>Windows asks the person whether the files may be done as administrator.</summary>
    public bool AwaitsPermission { get; internal init; }
    /// <summary>The approved cleanup once the source transfer has finished.</summary>
    public MirrorCleanupProgress? MirrorCleanup { get; internal init; }

    /// <summary>The start of a run that goes on after a lost drive. It meets every entry again that is still at the source,
    /// so only what a Move took from there stays counted. The person's answers that were carried out stay so.</summary>
    internal TransferProgress GoOn(bool isMove)
    {
        var settled = isMove ? Math.Min(BytesSettled, BytesTransferred) : 0;
        return new(isMove ? new(Counts.Completed) : default, BytesTransferred, Estimate)
        {
            BytesSettled = settled,
            BytesVerified = Verifies ? settled : 0,
            HandledEntries = HandledEntries
        };
    }
}

/// <remarks>Details include selected roots and descendants that need attention.</remarks>
public sealed record TransferReport(ImmutableArray<TransferItem> Details, bool Stopped,
    EntryEditOutcome? PreparationFailure = null, TransferCounts Counts = default)
{
    internal sealed record Replacement(EntryIdentity Before, EntryIdentity After);
    internal readonly record struct ReplacedName(UInt128 FolderId, string Name);

    internal IReadOnlyDictionary<ReplacedName, Replacement?>? Replacements { get; init; }
    public MirrorReport? Mirror { get; internal init; }

    /// <summary>The entries a Sync or Mirror found other than the comparison it started from listed them, and compared
    /// again by its rule: a changed size or date, a new entry or a missing destination file.</summary>
    public long ChangedAfterComparison { get; internal init; }

    /// <summary>The entries a Sync or Mirror's comparison listed to copy that were no longer in the source folders the
    /// run read, so the run did not copy them.</summary>
    public long LeftSourceAfterComparison { get; internal init; }
    public EntryEditOutcome? RecoveryFailure { get; internal init; }

    /// <summary>What a run waits for because a drive or share of it went away; null for a run that ended for another reason.</summary>
    internal TransferReach? Lost { get; init; }

    /// <summary>The recovery record that this run left for what it did not finish.</summary>
    internal Guid? RecoveryId { get; init; }

    /// <summary>The entries of a Move that a program using them can have kept, for <see cref="FileOperations.FinishMove"/>.</summary>
    public ImmutableArray<BlockedEntry> Blocked { get; private init; } = [];

    /// <summary>What a Move ran with; null for another transfer, and when it did not reach its destination.</summary>
    internal AcceptedTransfer? Request { get; private init; }

    internal TransferReport From(AcceptedTransfer request) => this with
    {
        Request = request,
        Blocked = [.. Details.Select(static item => item switch
        {
            TransferItem.Edit edit => BlockedEntry.From(edit.Source, edit.Outcome),
            TransferItem.Copied { Output: not null } copied => BlockedEntry.From(copied.Source, copied.RemovalFailure),
            _ => null
        }).OfType<BlockedEntry>()]
    };

    /// <summary>The selected entries that a full disk kept the transfer from, in whole or in part.</summary>
    internal ImmutableArray<string> Unreached { get; init; } = [];

    /// <summary>Whether a run for these entries takes over everything that this one left.</summary>
    internal bool IsCoveredBy(EntryPaths entries) => !Stopped && PreparationFailure is null && Unreached.All(entries.Covers) &&
        Details.All(item => item is TransferItem.Edit { Outcome: EntryEditOutcome.Applied or EntryEditOutcome.Unchanged } or
            TransferItem.Folder or TransferItem.Kept || entries.Covers(item.Source));

    /// <summary>Why the transfer ended before it reached every entry; null when it reached them all or was stopped.</summary>
    public EntryEditOutcome.DestinationFull? DestinationFailure { get; internal init; }
    internal bool CompletedAll => !Stopped && PreparationFailure is null && DestinationFailure is null && Details.IsEmpty &&
        Counts.Skipped == 0;
    internal bool CanRetireRecovery => !Stopped && Lost is null && PreparationFailure is null && DestinationFailure is null &&
        Details.All(static item => item is TransferItem.Edit { Outcome: EntryEditOutcome.Applied or EntryEditOutcome.Unchanged } or
            TransferItem.Folder { Completed: true } or TransferItem.Kept);
}

/// <summary>What a Copy or Move runs with, to run it again for entries that it left.</summary>
/// <param name="Destination">The folder that the entries go into. The text the person typed can name another folder once
/// the transfer has created something there.</param>
/// <param name="Name">The new name of a single entry; null when the entries keep their names.</param>
internal sealed record AcceptedTransfer(TransferSource Source, string Destination, string? Name, ExistingFiles Policy, TransferAction Action,
    SelectedNames SelectedNames)
{
    /// <summary>A link that another user can have made led to these folders. An administrator process must not go there, because its
    /// orders name the folders themselves and Windows cannot refuse the link any more.</summary>
    internal bool IsLedByOthers { get; init; }

    /// <summary>What <see cref="SelectedNames"/> knows of these entries, for another process or session.</summary>
    internal ImmutableArray<OperationRecovery.SavedName> Names => [.. SelectedNames.NamesFor(Source.Parts.Cast<TransferSource.Selection>()
        .Select(static part => (part.Path, part.Entries)), Destination)];

    /// <summary>Gives the entries their names before another process works on them, because this one learns only at the end which
    /// names it used.</summary>
    /// <returns>The names that the entries did not have before.</returns>
    internal ImmutableArray<(string Path, string Source)> ClaimNames() => [.. Source.Parts.Cast<TransferSource.Selection>()
        .SelectMany(part => part.Entries.Select(entry => (Path.Join(Destination, Name ?? entry.Name), Path.Join(part.Path, entry.Name))))
        .Where(name => SelectedNames.Claim(name.Item1, name.Item2))];

    /// <summary>A Copy that does what a Sync of a whole folder does. A Copy does not follow a link that it is given, so it gets the
    /// folder behind it.</summary>
    /// <returns>Null for the root of a drive, which no other folder holds, and for a link that <see cref="RealFolder"/> cannot
    /// follow.</returns>
    internal static AcceptedTransfer? OfFolder(string source, string destination, FileMatch match)
    {
        var (from, to) = (RealFolder.Follow(source, out var isSourceOfOthers), RealFolder.Follow(destination, out var isDestinationOfOthers));
        if (from is null || to is null || Path.GetDirectoryName(from) is not { } parent || Path.GetDirectoryName(to) is not { } target)
            return null;
        var selection = new TransferSource.Selection(parent, [new(Path.GetFileName(from), FileAttributes.Directory, null, null)]) { Match = match };
        return new(selection, target, Path.GetFileName(to), ExistingFiles.UpdateChanged, TransferAction.Copy, new(selection))
        {
            IsLedByOthers = isSourceOfOthers || isDestinationOfOthers
        };
    }

    /// <summary>A Copy of what a Sync or Mirror could not do. It keeps the rule, because two files with one size and date can still
    /// differ.</summary>
    /// <returns>Null when nothing is left.</returns>
    internal static AcceptedTransfer? OfFailures(IEnumerable<TransferFailure> failures, string source, FileIdentity? identity, string destination,
        FileMatch match)
    {
        var entries = new Dictionary<string, FolderEntry>(StringComparer.Ordinal);
        foreach (var failure in failures)
        {
            var below = failure.Item.Source[source.Length..].TrimStart(Path.DirectorySeparatorChar);
            var separator = below.IndexOf(Path.DirectorySeparatorChar);
            var name = separator < 0 ? below : below[..separator];
            // The size tells a file from an entry whose kind the run did not learn, which may be a link.
            var kind = separator >= 0 ? FileAttributes.Directory : failure.Size is null ? FileAttributes.ReparsePoint : FileAttributes.Normal;
            if (name.Length != 0)
                entries.TryAdd(name, new(name, kind, separator < 0 ? failure.Size : null, null));
        }
        if (entries.Count == 0)
            return null;
        var selection = new TransferSource.Selection(source, [.. entries.Values], identity) { Match = match };
        return new(selection, destination, Name: null, ExistingFiles.UpdateChanged, TransferAction.Copy, new(selection));
    }

    /// <summary>The same request for only the entries that lead to <paramref name="paths"/>.</summary>
    internal AcceptedTransfer Narrow(EntryPaths paths)
    {
        TransferSource.Selection[] parts = [.. Source.Parts.OfType<TransferSource.Selection>()
            .Select(part => part with { Entries = paths.Narrow(part.Path, part.Entries) }).Where(static part => !part.Entries.IsEmpty)];
        return this with { Source = parts is [var only] ? only : new TransferSource.Selections([.. parts]) };
    }
}

/// <summary>Runs a selected transfer while holding both parent directories.</summary>
internal sealed partial class TransferOperation(OperationQueue queue, IndexClient? index, OperationRecovery? recovery = null,
    CancellationToken closing = default)
{
    private const EntryAccess DirectoryAccess = EntryAccess.List | EntryAccess.Traverse;
    private static readonly TimeSpan EstimateTimeout = TimeSpan.FromSeconds(3);
    /// <summary>What the copies find of the drives.</summary>
    internal DriveMemory Drives { get; init; } = new();

    /// <summary>The most files whose names are in use that the crew leaves open for the walk. A server limits how many one
    /// computer holds open.</summary>
    internal static int MostOpenFiles { get; set; } = 1024;

    internal event Action<Operation<TransferProgress, TransferReport>, TransferScope>? ScopeCaptured;

    /// <remarks>Stop interrupts a copy or prevents the next edit. A name conflict preserves the source and other entries continue.</remarks>
    /// <param name="source">The selection of one folder, or of several folders that go to one destination.</param>
    /// <param name="replaces">The held transfer whose place in the queue this one takes; null for a new one.</param>
    internal TransferRun Start(TransferSource source, TransferDestination destination, ExistingFiles policy, TransferAction action,
        CancellationToken token, CancellationToken laneToken, OperationId? replaces = null)
    {
        var answers = new TransferAnswers();
        var request = new TransferRequest(source, destination, policy, action) { Replaces = replaces };
        var kind = action == TransferAction.Move ? FileOperationKind.Move : FileOperationKind.Copy;
        return new TransferRun(answers, async (operation, stop) => End(operation, await GoOnWhenBackAsync(kind, operation, answers,
            () => RunAsync(request, operation, answers, stop, waitsForDrives: true), stop).ConfigureAwait(false)), token, laneToken)
        {
            Taken = action == TransferAction.Move ? Task.FromResult<TakenEntries?>(source.TakenFolders) : null
        };
    }

    /// <summary>Runs a Copy or Move again for what an earlier run left.</summary>
    /// <param name="ask">Has Windows ask the person, for a run as administrator; null for an ordinary run.</param>
    /// <param name="serves">Does the work for the window, which pauses the turn and sees from it whether the work stands still.</param>
    internal TransferRun Finish(AcceptedTransfer rest, UnfinishedTransfer unfinished, CancellationToken token, CancellationToken laneToken,
        Func<CancellationToken, Task<(Administrator.Session?, int)>>? ask = null, bool serves = false)
    {
        var answers = new TransferAnswers();
        // Another retry of this request can start before the second process says which names it used.
        var claimed = ask is null ? [] : rest.ClaimNames();
        var request = new TransferRequest(rest.Source, new TransferDestination.Root(rest.Destination), rest.Policy, rest.Action)
        {
            Unfinished = unfinished,
            SelectedNames = rest.SelectedNames,
            IsLedByOthers = rest.IsLedByOthers,
            TakesTurn = serves
        };
        return new TransferRun(answers, async (operation, stop) =>
        {
            var report = End(operation, await (ask is null ? RunAsync(request, operation, answers, stop)
                : RunAsAdministratorAsync(rest, claimed, ask, operation, answers, stop)).ConfigureAwait(false));
            if (report.RecoveryId is not null || report.CanRetireRecovery)
                unfinished.TakenOver();
            else if (unfinished.RecordOwner?.Release(operation.ReadProgress().Progress.Handled) is { } record)
                recovery?.Supersede(record);
            return report;
        }, token, laneToken)
        {
            RecordOwner = unfinished.RecordOwner,
            Taken = rest.Action == TransferAction.Move ? Task.FromResult<TakenEntries?>(rest.Source.TakenFolders) : null
        };
    }

    // This run writes no recovery record of its own. The one of the earlier run says what is left until everything is done.
    private async Task<TransferReport> RunAsAdministratorAsync(AcceptedTransfer rest, ImmutableArray<(string Path, string Source)> claimed,
        Func<CancellationToken, Task<(Administrator.Session?, int)>> ask, Operation<TransferProgress, TransferReport> operation,
        TransferAnswers answers, CancellationToken stop)
    {
        Administrator.Session? session = null;
        var refused = Administrator.Cancelled;
        operation.Update(true, static (progress, asks) => progress with { AwaitsPermission = asks });
        try
        {
            (session, refused) = await ask(stop).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
        }
        operation.Update(false, static (progress, asks) => progress with { AwaitsPermission = asks });
        if (session is null)
        {
            foreach (var (path, source) in claimed)
                rest.SelectedNames.Release(path, source);
            return refused == Administrator.Cancelled ? new([], Stopped: true)
                : new([], Stopped: false, new EntryEditOutcome.Refused(Environment.ProcessPath!, refused));
        }
        await using var closing = session.ConfigureAwait(false);
        try
        {
            return await FollowAsync(rest, session, operation, answers, stop).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            return new([], Stopped: true);
        }
    }

    /// <summary>Holds the drives while the second process works, and shows what it tells.</summary>
    /// <remarks>Windows can refuse this process the folders, so only the second one opens them.</remarks>
    private async Task<TransferReport> FollowAsync(AcceptedTransfer rest, Administrator.Session session,
        Operation<TransferProgress, TransferReport> operation, TransferAnswers answers, CancellationToken stop)
    {
        ((TransferRun)operation).Accepted = rest;
        TransferSource.Selection[] parts = [.. rest.Source.Parts.Cast<TransferSource.Selection>()];
        var places = new List<FolderPlace>(parts.Length);
        foreach (var path in parts.Select(static part => part.Path).Append(rest.Destination))
        {
            if (FolderPlace.Find(path) is not { } place)
                return new([], Stopped: false, new EntryEditOutcome.UnresolvedPath(path));
            places.Add(place);
        }
        var to = places[^1];
        places.RemoveAt(parts.Length);
        ScopeCaptured?.Invoke(operation, new(operation.Id, rest.Action == TransferAction.Move ? FileOperationKind.Move : FileOperationKind.Copy,
            rest.Source, rest.Destination)
        {
            SourceIdentity = rest.Source.Identity,
            ResolvedSource = parts.Length == 1 ? places[0].ResolvedPath : null,
            ResolvedDestination = to.ResolvedPath,
            DestinationName = rest.Name
        });

        var volumes = places.Select(static place => place.Volume);
        var used = UsedFiles.OfTransfer(parts.Zip(places, static (part, place) => (place.UsedPath, (IEnumerable<string>?)part.Entries.Select(static entry => entry.Name))),
            rest.Action, to.UsedPath, NamesWritten(rest.Source, rest.Policy, rest.Name,
                places.Exists(place => place.UsedPath.Equals(to.UsedPath, StringComparison.OrdinalIgnoreCase))));
        var turn = queue.Enqueue(OperationLane.Transfers, OperationVolume.HeldBy(volumes, to.Volume), operation.Id, used,
            OperationVolume.UsedBy(volumes, to.Volume));
        var report = await queue.RunAsync(turn, WorkAsync, stop).ConfigureAwait(false);
        return rest.Action == TransferAction.Move ? report.From(rest) : report;

        async Task<TransferReport> WorkAsync(OperationWork work, CancellationToken workerToken)
        {
            var end = await session.RunAsync(work, answers.Ready, told => Show(told.Transfer!), workerToken).ConfigureAwait(false);
            // A later run must know that a file at the destination can be the only copy of another selected entry.
            // A process that was lost says nothing, so any name can be taken.
            rest.SelectedNames.Restore(end?.EndedTransfer?.Names ?? [], isContinued: end?.EndedTransfer is null);
            if (end?.EndedTransfer is not { } done)
                return new([], Stopped: session.Lost is null, session.Lost);
            Show(done.Last);
            return done.Report;
        }

        void Show(AdministratorUpdate.TransferChange change) => operation.Update(change, static (shown, told) => told.ApplyTo(shown));
    }

    /// <returns>Null when the transfer can write any name: that of an entry that gets a number, or that keeps its folders, is not
    /// known yet.</returns>
    private static IEnumerable<string>? NamesWritten(TransferSource source, ExistingFiles policy, string? name, bool isWithinFolder) =>
        source is TransferSource.Folder || source.KeptFoldersBase is not null || policy == ExistingFiles.KeepBoth || isWithinFolder ? null
        : name is not null ? [name]
        : source.Parts.SelectMany(static part => ((TransferSource.Selection)part).Entries).Select(static entry => entry.Name);

    /// <summary>Ends a run whose recovery record is written and closed.</summary>
    private TransferReport End(Operation<TransferProgress, TransferReport> operation, TransferReport report)
    {
        if (((TransferRun)operation).End(report) is { } record)
            recovery?.Supersede(record);
        return report;
    }

    internal TransferRun StartSync(TransferSource.Folder source, TransferDestination destination, CancellationToken token,
        CancellationToken laneToken, MirrorOutputs? outputs = null)
    {
        var answers = new TransferAnswers();
        var request = new TransferRequest(source, destination, ExistingFiles.UpdateChanged, TransferAction.Copy);
        return new(answers, async (operation, stop) =>
        {
            // A Mirror's outputs belong to one run, so it does not wait for a drive that went away.
            var report = outputs is null
                ? await GoOnWhenBackAsync(FileOperationKind.Sync, operation, answers,
                    () => RunAsync(request, operation, answers, stop, waitsForDrives: true), stop).ConfigureAwait(false)
                : await RunAsync(request, operation, answers, stop, outputs).ConfigureAwait(false);
            outputs?.Finish(report);
            return End(operation, report);
        }, token, laneToken);
    }

    internal MirrorOperation StartMirror(TransferSource.Folder source, TransferDestination destination, CancellationToken token, CancellationToken laneToken)
    {
        var answers = new TransferAnswers();
        var request = new TransferRequest(source, destination, ExistingFiles.UpdateChanged, TransferAction.Copy);
        return StartMirror(answers, (operation, outputs, consent, stop) => RunAsync(request, operation, answers, stop, outputs, consent),
            token, laneToken);
    }

    internal TransferRun Continue(InterruptedOperation interrupted,
        CancellationToken token, CancellationToken laneToken)
    {
        var kind = interrupted.Kind;
        var answers = new TransferAnswers();
        var taken = kind == FileOperationKind.Move
            ? new TaskCompletionSource<TakenEntries?>(TaskCreationOptions.RunContinuationsAsynchronously) : null;
        return kind switch
        {
            FileOperationKind.Mirror => StartMirror(answers, (operation, outputs, consent, stop) =>
                RunSavedAsync(interrupted.Id, kind, operation, answers, stop, outputs, consent), token, laneToken),
            FileOperationKind.Copy or FileOperationKind.Move or FileOperationKind.Sync => new TransferRun(answers,
                async (operation, stop) =>
                {
                    try
                    {
                        return End(operation, await GoOnWhenBackAsync(kind, operation, answers,
                            () => RunSavedAsync(interrupted.Id, kind, operation, answers, stop,
                                started: from => taken?.TrySetResult(from.TakenFolders)), stop).ConfigureAwait(false));
                    }
                    finally
                    {
                        taken?.TrySetResult(null);
                    }
                }, token, laneToken) { Taken = taken?.Task },
            _ => throw new ArgumentOutOfRangeException(nameof(interrupted))
        };
    }

    /// <summary>Runs a transfer. When a drive or share of it goes away, waits until it is back and goes on as Continue does,
    /// because every folder that the run held open is lost with the drive.</summary>
    /// <param name="start">The first run, and the next one when the lost run had changed nothing yet.</param>
    private async Task<TransferReport> GoOnWhenBackAsync(FileOperationKind kind, Operation<TransferProgress, TransferReport> operation,
        TransferAnswers answers, Func<Task<TransferReport>> start, CancellationToken stop)
    {
        var report = await start().ConfigureAwait(false);
        while (report.Lost is { } reach)
        {
            if (report.RecoveryId is { } id)
                report = await RunSavedAsync(id, kind, operation, answers, stop, reach: reach).ConfigureAwait(false);
            else if (await WaitUntilBackAsync(reach, kind, operation, stop).ConfigureAwait(false))
                report = await start().ConfigureAwait(false);
            else
                return report with { Stopped = true, Lost = null };
        }
        return report;
    }

    /// <returns>False when the operation stops first.</returns>
    private static async Task<bool> WaitUntilBackAsync(TransferReach reach, FileOperationKind kind, Operation<TransferProgress, TransferReport> operation,
        CancellationToken stop)
    {
        try
        {
            await reach.WaitAsync(name => operation.Update(name, static (progress, missing) => progress with { Unreachable = missing }), stop)
                .ConfigureAwait(false);
            operation.Update(kind == FileOperationKind.Move, static (progress, isMove) => progress.GoOn(isMove));
            return true;
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            return false;
        }
    }

    /// <summary>Runs the transfer that a recovery record describes.</summary>
    /// <param name="reach">What to wait for before the run. The record is claimed meanwhile, so nothing else continues it.</param>
    /// <param name="started">Receives the saved sources once the record is claimed.</param>
    private async Task<TransferReport> RunSavedAsync(Guid id, FileOperationKind kind, Operation<TransferProgress, TransferReport> operation,
        TransferAnswers answers, CancellationToken stop, MirrorOutputs? outputs = null, MirrorConsent? consent = null,
        TransferReach? reach = null, Action<TransferSource>? started = null)
    {
        try
        {
            stop.ThrowIfCancellationRequested();
            var failure = recovery!.Claim(id, kind, stop, out var claim);
            if (failure is not null)
                return new TransferReport([], false, failure);
            using var saved = claim!;
            saved.ObserveRecord(operation.SetRecoveryRecord);
            var restored = (OperationRecovery.Saved.Transfer)saved.Intent;
            var from = restored.DescribeSource();
            started?.Invoke(from);
            if (reach is not null && !await WaitUntilBackAsync(reach, kind, operation, stop).ConfigureAwait(false))
                return saved.Finish(new TransferReport([], true, Counts: operation.ReadProgress().Progress.Counts));
            var request = new TransferRequest(from, new TransferDestination.Root(restored.Destination.Path), restored.Policy,
                kind == FileOperationKind.Move ? TransferAction.Move : TransferAction.Copy);
            // A retry that waits meanwhile has the names of the run before.
            if (from is not TransferSource.Folder && (operation as TransferRun)?.Accepted is { } earlier)
                request = request with { SelectedNames = earlier.SelectedNames, IsLedByOthers = earlier.IsLedByOthers };
            request.SelectedNames.Restore(restored.Names, isContinued: true);
            ScopeCaptured?.Invoke(operation, new(operation.Id, kind, request.Source, request.Destination.Path)
            {
                DestinationName = restored.DestinationName
            });
            while (true)
            {
                var report = await RunAsync(request, operation, answers, stop, outputs, consent, saved, waitsForDrives: consent is null,
                    lost: reach).ConfigureAwait(false);
                // The drive can go away again before the run has opened its folders.
                if (reach is null || report.PreparationFailure is null || reach.IsThere())
                    return saved.Finish(report);
                if (!await WaitUntilBackAsync(reach, kind, operation, stop).ConfigureAwait(false))
                    return saved.Finish(new TransferReport([], true, Counts: operation.ReadProgress().Progress.Counts));
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            return new TransferReport([], true);
        }
    }

    private static MirrorOperation StartMirror(TransferAnswers answers,
        Func<Operation<TransferProgress, TransferReport>, MirrorOutputs, MirrorConsent, CancellationToken, Task<TransferReport>> run,
        CancellationToken token, CancellationToken laneToken)
    {
        var consent = new MirrorConsent();
        return new MirrorOperation(answers, consent, async (operation, stop) =>
        {
            using var outputs = new MirrorOutputs();
            try
            {
                return await run(operation, outputs, consent, stop).ConfigureAwait(false);
            }
            finally
            {
                consent.Close(operation);
            }
        }, token, laneToken);
    }

    private async Task<TransferReport> RunAsync(TransferRequest request, Operation<TransferProgress, TransferReport> progress,
        TransferAnswers answers, CancellationToken token, MirrorOutputs? outputs = null, MirrorConsent? consent = null,
        OperationRecovery.Lease? restored = null, bool waitsForDrives = false, TransferReach? lost = null)
    {
        var (from, targetPath, _, action) = request;
        var sync = from is TransferSource.Folder;
        var previous = (OperationRecovery.Saved.Transfer?)restored?.Intent;
        var requested = from.Parts;
        var sources = new List<SourcePart>(requested.Length);
        // The entries of a folder that cannot be used are reported one by one, so the person can try them again, and the other
        // folders still run.
        var unavailable = ImmutableArray.CreateBuilder<TransferItem>();
        // Where a retry puts them when this run does not reach its destination.
        var place = targetPath.Path;
        var destinationName = previous?.DestinationName ?? request.Unfinished?.Name;
        try
        {
            token.ThrowIfCancellationRequested();
            if (from is TransferSource.Selection selected && selected.Entries.IsDefaultOrEmpty)
                return new TransferReport([], false);

            for (var index = 0; index < requested.Length; index++)
            {
                var part = requested[index];
                if (OpenSource(part, index) is { } failure && Drop(part, failure) is { } refused)
                    return refused;
            }

            OperationVolume? anchorVolume = null;

            token.ThrowIfCancellationRequested();
            EditParentOpen destinationOpen;
            if (sync && targetPath is not TransferDestination.Root)
                destinationOpen = OpenSynchronizationDestination(from.Path, targetPath);
            else if (targetPath is TransferDestination.Typed typed && from is TransferSource.Selection selection)
            {
                if (selection.Entries is not [var item])
                    return End(new EntryEditOutcome.InvalidParent(typed.Path));
                var resolved = OpenSelectedDestination(sources.FirstOrDefault()?.Parent, typed, item);
                destinationOpen = resolved.Parent;
                destinationName = resolved.Name;
            }
            else
                destinationOpen = OpenParent(targetPath.Path, EntryAccess.Traverse);
            place = destinationOpen switch
            {
                EditParentOpen.Opened { Parent.Path: var path } => path,
                EditParentOpen.Failed { Outcome: EntryEditOutcome.Refused { Path: var path } } => path,
                _ => place
            };
            if (sources.Count == 0)
            {
                (destinationOpen as EditParentOpen.Opened)?.Parent.Handle.Dispose();
                return EndLeft();
            }
            if (destinationOpen is EditParentOpen.Opened opened)
                return await RunAtDestinationAsync(opened.Parent, null, token).ConfigureAwait(false);

            var unavailableDestination = (EditParentOpen.Failed)destinationOpen;
            if (previous is not null || unavailableDestination.Outcome is not EntryEditOutcome.Refused missing || !IsMissing(missing))
                return Refuse(unavailableDestination.Outcome);
            if (IdentifySourceVolumes() is { } sourceFailure)
                return sourceFailure;

            var components = new Stack<string>();
            var anchorOpen = FindDestinationAnchor(missing.Path, components, token);
            if (anchorOpen is EditParentOpen.Failed unavailableAnchor)
                return Refuse(unavailableAnchor.Outcome);
            var anchor = ((EditParentOpen.Opened)anchorOpen).Parent;
            using var anchorHandle = anchor.Handle;
            anchorVolume = OperationVolume.Read(anchorHandle);
            if (anchorVolume is null)
                return End(new EntryEditOutcome.UnresolvedPath(anchor.Path));

            if (request.Replaces is not null)
            {
                // The operation whose place this one takes ends then, so this one first makes sure of its destination.
                var made = CreateNewDestination(null, token);
                return made is EditParentOpen.Failed refused ? Refuse(refused.Outcome)
                    : await RunAtDestinationAsync(((EditParentOpen.Opened)made).Parent, null, token).ConfigureAwait(false);
            }

            var turn = queue.Enqueue(OperationLane.Transfers, Devices(anchorVolume), progress.Id,
                UsedFiles.OfTransfer(ReadSources(), action, UsedFiles.PathOf(anchorHandle, anchor.Path), [components.Peek()]), Drives(anchorVolume));
            return await queue.RunAsync(turn, ProvisionAsync, token).ConfigureAwait(false);

            async Task<TransferReport> ProvisionAsync(OperationWork work, CancellationToken stop)
            {
                try
                {
                    if (!await EnterAsync(work, stop).ConfigureAwait(false))
                        return End(stopped: true);

                    EditParent destination;
                    try
                    {
                        using var stall = new TransferStallWatch(work, TimeProvider.System, progress);
                        using var watching = stall.Begin(new(from.Path, missing.Path));
                        var created = CreateNewDestination(stall, stop);
                        if (created is EditParentOpen.Failed failed)
                            return Refuse(failed.Outcome);
                        destination = ((EditParentOpen.Opened)created).Parent;
                    }
                    finally
                    {
                        Leave(work);
                    }
                    return await RunAtDestinationAsync(destination, work, stop).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (stop.IsCancellationRequested)
                {
                    return End(stopped: true);
                }
            }

            EditParentOpen CreateNewDestination(TransferStallWatch? stall, CancellationToken stop)
            {
                if (anchor.Handle.ReadResolvedPath() is not { } resolvedAnchor)
                    return new EditParentOpen.Failed(new EntryEditOutcome.UnresolvedPath(anchor.Path));
                var planned = Path.Join(resolvedAnchor, string.Join('\\', components));
                foreach (var part in sources)
                {
                    if ((CheckNewDestination(part.Request, part.Parent, planned, missing.Path) ??
                        recovery?.CheckLocation(part.Parent, planned)) is { } refusal)
                        return new EditParentOpen.Failed(refusal);
                }
                return CreateDestination(anchor, components, stall, stop);
            }

            // Called when no folder can drop out any more. A new record lists only the folders that are left; a saved record
            // lists every folder.
            void NumberEntries()
            {
                var first = 0;
                var left = 0;
                for (var index = 0; index < requested.Length && left < sources.Count; index++)
                {
                    var isLeft = sources[left].Index == index;
                    if (isLeft)
                        sources[left++].FirstIndex = first;
                    if (isLeft || previous is not null)
                        first += (requested[index] as TransferSource.Selection)?.Entries.Length ?? 0;
                }
            }

            EntryEditOutcome? OpenSource(TransferSource part, int index)
            {
                var sourceOpen = OpenParent(part.Path, sync ? DirectoryAccess : EntryAccess.Traverse);
                if (sourceOpen is EditParentOpen.Failed unavailableSource)
                    return unavailableSource.Outcome;
                var parent = ((EditParentOpen.Opened)sourceOpen).Parent;
                var error = parent.Handle.ReadIdentity(out var identity);
                EntryEditOutcome? failure = error != 0 ? new EntryEditOutcome.Refused(parent.Path, error)
                    : previous is not null && identity != previous.Sources[index].Root.Identity ||
                      part.Identity is { } selectedFolder && identity.FileId != selectedFolder.FileId
                        ? new EntryEditOutcome.SourceChanged(parent.Path) : null;
                if (failure is null)
                    sources.Add(new SourcePart(part, parent, identity, index));
                else
                    parent.Handle.Dispose();
                return failure;
            }

            TransferReport? IdentifySourceVolumes()
            {
                foreach (var part in sources.ToArray())
                {
                    if (part.Volume is not null)
                        continue;
                    part.Volume = OperationVolume.Read(part.Parent.Handle, resolve: !sync, out var resolvedSource);
                    part.ResolvedPath = resolvedSource;
                    var failure = part.Volume is null ? new EntryEditOutcome.UnresolvedPath(part.Parent.Path)
                        : CheckSourceVolume(part, part.Volume.VolumeGuid);
                    if (failure is not null && Drop(part.Request, failure, part) is { } refused)
                        return refused;
                }
                return null;
            }

            static EntryEditOutcome? CheckSourceVolume(SourcePart part, Guid? volume)
            {
                if (part.Request.Identity is not { } expected)
                    return null;
                if (volume is null)
                    return new EntryEditOutcome.UnresolvedPath(part.Parent.Path);
                return volume != expected.Volume ? new EntryEditOutcome.SourceChanged(part.Parent.Path) : null;
            }

            // Returns the report to end with when no source folder is left to run.
            TransferReport? Drop(TransferSource folder, EntryEditOutcome failure, SourcePart? part = null)
            {
                if (requested.Length == 1 && !CanTryAgain(failure))
                    return End(failure);
                Fail(folder, failure);
                if (part is null)
                    return null;
                sources.Remove(part);
                part.Dispose();
                return sources.Count == 0 ? EndLeft() : null;
            }

            // Ends a run that cannot use its destination.
            TransferReport Refuse(EntryEditOutcome failure)
            {
                if (!CanTryAgain(failure))
                    return End(failure);
                foreach (var part in sources)
                    Fail(part.Request, failure);
                return EndLeft();
            }

            // The person can give the rights or bring the drive back. Continue finds its folders by its record. The retry of a Mirror
            // copies and deletes nothing.
            bool CanTryAgain(EntryEditOutcome failure) => previous is null &&
                failure is EntryEditOutcome.Refused refused && !IsWrongPath(refused);

            void Fail(TransferSource source, EntryEditOutcome failure)
            {
                IEnumerable<TransferFailure> failures;
                if (source is not TransferSource.Selection folder)
                    failures = [new(new TransferItem.Edit(RealFolder.Follow(source.Path, out _) ?? source.Path, failure), null)];
                else if (request.Unfinished is not { } unfinished)
                {
                    failures = folder.Taken.Select(entry => new TransferFailure(new TransferItem.Edit(Path.Join(folder.Path, entry.Name), failure),
                        entry.IsDirectory ? null : entry.Size));
                }
                else
                {
                    var taken = new EntryPaths(folder.Entries.Select(entry => Path.Join(folder.Path, entry.Name)));
                    failures = unfinished.Items.Where(item => taken.Covers(item.Source)).Select(item => new TransferFailure(FailAgain(item, failure), null));
                }
                TransferFailure[] found = [.. failures];
                unavailable.AddRange(found.Select(static failed => failed.Item));
                // A saved record names every folder, and a new one only those that are left.
                if (previous is null)
                    ((TransferRun)progress).NoteUnrecorded(found.Select(static failed => failed.Item.Source));
                progress.Update(found, static (current, added) => current with { FoundFailures = current.Failures.AddRange(added) });
            }

            // The next retry must still know what the runs before this one left at the destination.
            static TransferItem FailAgain(TransferItem item, EntryEditOutcome failure) => item switch
            {
                TransferItem.Copied copied => copied with { RemovalFailure = failure },
                TransferItem.Kept => item,
                _ => new TransferItem.Edit(item.Source, failure) { Leftover = item.Leftover }
            };

            TransferReport EndLeft()
            {
                // A retry creates a missing destination, and the one of a saved transfer must be the folder that its record names.
                if (previous is null)
                {
                    ((TransferRun)progress).Accepted ??= sync ? AcceptedTransfer.OfFolder(from.Path, place, from.MatchRule)
                        : new(from, place, destinationName, request.Policy, action, request.SelectedNames) { IsLedByOthers = request.IsLedByOthers };
                }
                return End();
            }

            ImmutableArray<DriveUse> Drives(OperationVolume destination) =>
                OperationVolume.UsedBy(sources.Select(static part => part.Volume!), destination);

            IEnumerable<DeviceId> Devices(OperationVolume destination) =>
                OperationVolume.HeldBy(sources.Select(static part => part.Volume!), destination);

            IEnumerable<(string, IEnumerable<string>?)> ReadSources() =>
                sources.Select(static part => (UsedFiles.PathOf(part.Parent.Handle, part.Parent.Path), NamesOf(part)));

            static IEnumerable<string>? NamesOf(SourcePart part) =>
                (part.Request as TransferSource.Selection)?.Entries.Select(static entry => entry.Name);

            TransferScope Identify(TransferScope scope, Guid? destinationVolume, EntryIdentity destinationId)
            {
                var destinationIdentity = destinationVolume is { } guid ? new FileIdentity(guid, destinationId.FileId) : (FileIdentity?)null;
                if (from is not TransferSource.Selections)
                    return scope with
                    {
                        SourceIdentity = sources[0].FolderIdentity,
                        DestinationIdentity = destinationIdentity,
                        ResolvedSource = sources[0].ResolvedPath
                    };
                return scope with
                {
                    Source = new TransferSource.Selections([.. sources.Select(static part =>
                        (TransferSource.Selection)part.Request with { Identity = part.FolderIdentity })]),
                    DestinationIdentity = destinationIdentity
                };
            }

            async Task<TransferReport> RunAtDestinationAsync(EditParent destination, OperationWork? scheduled, CancellationToken stop)
            {
                using var destinationHandle = destination.Handle;
                var error = destinationHandle.ReadIdentity(out var destinationId);
                if (error != 0)
                    return End(new EntryEditOutcome.Refused(destination.Path, error));
                if (previous is not null && destinationId != previous.Destination.Identity)
                    return End(new EntryEditOutcome.DestinationChanged(destination.Path));
                var source = sources[0];
                if (sync && source.Identity == destinationId)
                    return End(new EntryEditOutcome.DestinationInsideSource(destination.Path));
                if (sync && (CheckFolderDestination(source.Parent, destination) ?? CheckFolderDestination(destination, source.Parent)) is { } overlap)
                    return End(overlap);

                outputs?.Bind(new(source.Parent.Path, source.Identity), new(destination.Path, destinationId),
                    ignoresDate: from.MatchRule.IgnoreDate);
                var kind = sync ? (consent is null ? FileOperationKind.Sync : FileOperationKind.Mirror)
                    : action == TransferAction.Copy ? FileOperationKind.Copy : FileOperationKind.Move;
                var scope = new TransferScope(progress.Id, kind, from, destination.Path)
                {
                    DestinationName = destinationName,
                    Reservations = sync ? null : new DestinationReservations(destinationId)
                };
                if (!sync)
                    ((TransferRun)progress).Accepted = Accepted(destination);
                var sameVolumeMove = action == TransferAction.Move && sources.All(part => part.Identity.Volume == destinationId.Volume);
                // It needs no place in the queue, but one that replaces a paused operation stays paused.
                var movesAtOnce = sameVolumeMove && scheduled is null && !request.TakesTurn &&
                    !(request.Replaces is { } replaced && queue.Observe(replaced) is { Status.IsPaused: true });
                if (movesAtOnce && recovery is null)
                {
                    foreach (var part in sources.ToArray())
                    {
                        var localVolume = part.Parent.Handle.ReadVolumeGuid();
                        if (CheckSourceVolume(part, localVolume) is { } volumeFailure)
                        {
                            if (Drop(part.Request, volumeFailure, part) is { } refused)
                                return refused;
                            continue;
                        }
                        part.VolumeGuid = localVolume;
                    }
                    NumberEntries();
                    ScopeCaptured?.Invoke(progress, Identify(scope, sources[0].VolumeGuid, destinationId));
                    var direct = new PreparedTransfer([.. sources], destination, destinationId, request, progress, answers, outputs,
                        Recovery: null, Continues: restored is not null) { Reservations = scope.Reservations, DestinationName = destinationName };
                    return At(destination, await RunPreparedAsync(direct, null, stop).ConfigureAwait(false));
                }

                if (IdentifySourceVolumes() is { } refusal)
                    return refusal;
                var knownVolume = anchorVolume ?? (recovery is null
                    ? sources.FirstOrDefault(part => part.Identity.Volume == destinationId.Volume)?.Volume : null);
                string? resolvedDestination = null;
                var to = knownVolume ?? OperationVolume.Read(destinationHandle, resolve: !sync, out resolvedDestination);
                if (to is null)
                    return End(new EntryEditOutcome.UnresolvedPath(destination.Path));
                if (!sync && knownVolume?.VolumeGuid is not null)
                    resolvedDestination = destinationHandle.ReadFinalPath(VolumePath.Guid, normalized: true);

                if (previous is not null)
                {
                    foreach (var part in sources.ToArray())
                    {
                        if (part.Volume!.Id != previous.Sources[part.Index].Volume &&
                            Drop(part.Request, new EntryEditOutcome.SourceChanged(part.Parent.Path), part) is { } refused)
                            return refused;
                    }
                    if (to.Id != previous.DestinationVolume)
                        return End(new EntryEditOutcome.DestinationChanged(destination.Path));
                }
                foreach (var part in sources)
                    part.VolumeGuid = part.Volume!.VolumeGuid;
                NumberEntries();
                using var newRecord = restored is null && recovery is not null
                    ? recovery.Prepare(scope, [.. sources.Select(static part => part.Save())], new(destination.Path, destinationId), to.Id,
                        request.Policy, stop)
                    : null;
                if (newRecord is not null && request.Unfinished is not null)
                {
                    foreach (var name in request.SelectedNames.NamesFor(sources.Select(static part =>
                                 (part.Parent.Path, ((TransferSource.Selection)part.Request).Entries)), destination.Path))
                        newRecord.SaveName(name);
                }
                newRecord?.ObserveRecord(progress.SetRecoveryRecord);
                var recording = restored ?? newRecord;
                ScopeCaptured?.Invoke(progress, Identify(scope, to.VolumeGuid, destinationId) with
                {
                    ResolvedDestination = resolvedDestination,
                    RecoveryId = recording?.Id
                });
                if (recording is not null)
                {
                    foreach (var part in sources)
                    {
                        if (recovery!.CheckLocation(part.Parent, destination) is { } storageFailure)
                            return End(storageFailure);
                    }
                }
                var prepared = new PreparedTransfer([.. sources], destination, destinationId, request, progress, answers, outputs,
                    recording, Continues: restored is not null)
                {
                    Reservations = scope.Reservations,
                    DestinationName = destinationName,
                    DestinationKeepsLocalTime = to.KeepsLocalTime,
                    // Without a record, a run that lost its drive could not go on.
                    Reach = waitsForDrives && recording is not null
                        ? TransferReach.Open(sources.Select(static part => (part.Parent, part.Identity)).Append((destination, destinationId)), lost) : null,
                    Lost = lost,
                    DestinationVolume = to
                };
                stop.ThrowIfCancellationRequested();

                TransferReport report;
                if (scheduled is { } active)
                    report = await ExecuteAsync(active, stop).ConfigureAwait(false);
                else if (movesAtOnce)
                    report = await RunPreparedAsync(prepared, null, stop).ConfigureAwait(false);
                else
                {
                    // The person can choose the numbers while the copy still waits.
                    _ = this.Drives.Meet([.. sources.Select(static part => part.Volume!), to]);
                    var written = NamesWritten(from, request.Policy, destinationName, sources.Exists(part => part.Identity == destinationId));
                    var id = queue.Enqueue(OperationLane.Transfers, Devices(to), progress.Id,
                        UsedFiles.OfTransfer(ReadSources(), action, UsedFiles.PathOf(destinationHandle, destination.Path), written), Drives(to), request.Replaces);
                    report = await queue.RunAsync(id, ExecuteAsync, stop).ConfigureAwait(false);
                }
                if (sync && report.Lost is null)
                    ((TransferRun)progress).Accepted = AcceptedTransfer.OfFailures(progress.ReadProgress().Progress.Failures, source.Parent.Path, source.FolderIdentity, destination.Path, from.MatchRule);
                return At(destination, newRecord?.Finish(report) ?? report);

                Task<TransferReport> ExecuteAsync(OperationWork work, CancellationToken workerToken) =>
                    consent is null ? RunPreparedAsync(prepared, work, workerToken)
                        : RunMirrorAsync(prepared, outputs!, consent, work, workerToken);
            }

            TransferReport End(EntryEditOutcome? failure = null, bool stopped = false) => new(unavailable.ToImmutable(), stopped, failure);

            TransferReport WithUnavailable(TransferReport report) => unavailable.Count == 0 ? report
                : report with { Details = unavailable.ToImmutable().AddRange(report.Details) };

            AcceptedTransfer Accepted(EditParent destination) =>
                new(from, destination.Path, destinationName, request.Policy, action, request.SelectedNames) { IsLedByOthers = request.IsLedByOthers };

            TransferReport At(EditParent destination, TransferReport report) => action == TransferAction.Move
                ? WithUnavailable(report).From(Accepted(destination)) : WithUnavailable(report);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return new TransferReport(unavailable.ToImmutable(), true);
        }
        finally
        {
            foreach (var part in sources)
                part.Dispose();
        }
    }

    private static EditParentOpen OpenSynchronizationDestination(string source, TransferDestination destination)
    {
        var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(source));
        if (!WindowsPath.IsLeaf(name))
            return new EditParentOpen.Failed(new EntryEditOutcome.InvalidParent(source));

        var container = OpenParent(destination.Path, EntryAccess.Traverse);
        // A typed folder that is missing becomes the destination itself.
        if (container is EditParentOpen.Failed { Outcome: EntryEditOutcome.Refused refused } && (destination is TransferDestination.Folder || !IsMissing(refused)))
            return new EditParentOpen.Failed(refused with { Path = Path.Join(refused.Path, name) });
        if (container is not EditParentOpen.Opened opened)
            return container;

        using var folder = opened.Parent.Handle;
        var path = Path.Join(opened.Parent.Path, name);
        var child = folder.OpenChild(name, EntryAccess.Traverse, new(IgnoreCase: !folder.IsCaseSensitiveDirectory()));
        if (child is EntryOpen.Failed unavailable)
            return new EditParentOpen.Failed(new EntryEditOutcome.Refused(path, unavailable.WindowsError));

        var entry = ((EntryOpen.Opened)child).Entry;
        var error = entry.ReadTag(out var tag);
        if (error == 0 && tag.IsDirectory && !tag.IsNameSurrogate)
            return new EditParentOpen.Opened(new EditParent(path, entry));

        entry.Dispose();
        return new EditParentOpen.Failed(error == 0 ? new EntryEditOutcome.UnsupportedEntry(path)
            : new EntryEditOutcome.Refused(path, error));
    }

    private async Task<TransferReport> RunPreparedAsync(PreparedTransfer transfer, OperationWork? work, CancellationToken token,
        Task? comparison = null)
    {
        var (sources, destination, destinationId, request, progress, answers, outputs, recoveryRecord, continues) = transfer;
        var filter = request.Source.CopyFilter;
        var compared = (request.Source as TransferSource.Folder)?.Compared;
        using var stall = work is { } active ? new TransferStallWatch(active, TimeProvider.System, progress) : null;
        using var readAhead = request.Action == TransferAction.Copy ? new DirectoryReadAhead() : null;
        // The hints name files of the whole folder, and a retry takes only some of them.
        using var hints = readAhead is not null && !continues && request.Unfinished is null && sources.All(static part => part.VolumeGuid.HasValue) &&
            index is { } client ? new FileHints(client, token) : null;
        var allowsHourApart = sources.Any(part => part.Volume is { } volume && volume.KeepsLocalTime != transfer.DestinationKeepsLocalTime);
        using var crew = work.HasValue && transfer.DestinationVolume is { } to
            ? CreateCrew([.. sources.Select(static part => part.Volume!)], to) : null;
        var walk = new Walk(request.Policy,
            new Dispatch(request.Action, work, stall, progress, transfer.Reservations, crew),
            answers, token, outputs, recoveryRecord, continues, closing)
        {
            Destination = destination.Path,
            Hints = hints,
            Filter = filter,
            RelativeBase = request.Source.KeptFoldersBase,
            Verifies = request.Source.Verifies,
            AllowsHourApart = allowsHourApart,
            Reach = transfer.Reach,
            Lost = transfer.Lost,
            Unfinished = request.Unfinished,
            SelectedNames = request.SelectedNames,
            // Without a rule or a list, the plain size and date decision holds.
            Sync = request.Source.MatchRule != default || compared is not null
                ? new SyncPlan(request.Source.MatchRule with { AllowsHourApart = allowsHourApart }, compared, continues,
                    (recoveryRecord?.Intent as OperationRecovery.Saved.Transfer)?.CutOffOutputs()) : null
        };
        if (walk.Verifies)
            progress.Update(true, static (current, verifies) => current with { Verifies = verifies });
        // The total says what a transfer writes only when it takes everything, starts from nothing and needs no rename.
        var fromSameVolume = sources.Any(part => part.Identity.Volume == destinationId.Volume);
        var writesTotal = request.Source is not TransferSource.Folder && filter is null && !continues &&
            request.Unfinished is not { Copies.Count: > 0 } &&
            request.Source.KeptFoldersBase is null && !(request.Action == TransferAction.Move && fromSameVolume);
        // The index gives a folder's total with everything below it, so a filter that leaves out folders, or a retry
        // inside a selected folder, has no total: the progress then shows amounts without a percent.
        var retriesInside = request.Unfinished is { Entries: var left } && sources.Any(part =>
            ((TransferSource.Selection)part.Request).Entries.Any(entry => left.IsAbove(Path.Join(part.Request.Path, entry.Name))));
        // A run that goes on after a lost drive keeps the total of the whole transfer.
        if (work.HasValue && filter is not { ExcludesFolders: true } && !retriesInside && transfer.Lost is null)
            progress.UpdateInBackground(EstimateAsync, static (current, estimate) => current with { Estimate = estimate }, token);
        try
        {
            var roots = sources.Select(part => new Folders(part.Parent, new MoveTarget(destination, destinationId, part.Identity), token,
                readAhead) { SourceVolume = part.VolumeGuid, Sync = walk.Sync?.Root }).ToArray();
            var finished = await walk.RunAsync(roots, sources, transfer.DestinationName).ConfigureAwait(false);
            if (finished && !walk.EndsEarly)
                finished = await walk.RetryHeldAsync().ConfigureAwait(false);
            if (finished && !walk.EndsEarly)
                finished = await walk.ApplyAnswersAsync(comparison).ConfigureAwait(false);
            return walk.Report(stopped: !finished || token.IsCancellationRequested);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return walk.Report(stopped: true);
        }
        finally
        {
            // The run that goes on after a lost drive asks again.
            if (transfer.Reach is { IsLost: true } && !token.IsCancellationRequested)
                answers.Withdraw(progress);
            else
                answers.Close(progress);
        }

        async Task<TransferEstimate?> EstimateAsync(CancellationToken stop)
        {
            // Read before the total, so the files this transfer writes meanwhile do not count twice.
            var free = writesTotal ? OperationVolume.ReadFreeBytes(destination.Path) : null;
            var estimate = await (request.Source is TransferSource.Folder
                ? ReadFolderEstimateAsync(sources[0].Parent.Path, stop) : ReadEstimateAsync(sources, stop)).ConfigureAwait(false);
            if (estimate is { } total && free is { } available && total.Bytes > available)
                walk.ReportShortage(total.Bytes, available, fromSameVolume);
            return estimate;
        }
    }

    private CopyCrew CreateCrew(OperationVolume[] sources, OperationVolume destination)
    {
        var numbers = CopyNumbers.Between(sources, destination);
        return new(numbers, new CopyPace(numbers, Drives, sources, destination));
    }

    private async Task<TransferEstimate?> ReadFolderEstimateAsync(string folder, CancellationToken token)
    {
        var path = Path.TrimEndingDirectorySeparator(folder);
        if (index is null || Path.GetDirectoryName(path) is not { } parent)
            return null;
        var reply = await index.ReadTreeTotalsAsync(parent, [Path.GetFileName(path)], EstimateTimeout, token).ConfigureAwait(false);
        return reply is IndexOutcome<IndexedTreeTotals>.Available result ? new(result.Value.Items, result.Value.Bytes) : null;
    }

    /// <returns>The sum of every folder's estimate; null when one of them is unknown.</returns>
    private async Task<TransferEstimate?> ReadEstimateAsync(ImmutableArray<SourcePart> sources, CancellationToken token)
    {
        ulong items = 0;
        ulong bytes = 0;
        foreach (var part in sources)
        {
            if (await ReadEstimateAsync(part.Parent.Path, ((TransferSource.Selection)part.Request).Taken, token).ConfigureAwait(false)
                is not { } estimate || items > ulong.MaxValue - estimate.Items || bytes > ulong.MaxValue - estimate.Bytes)
                return null;
            items += estimate.Items;
            bytes += estimate.Bytes;
        }
        return new TransferEstimate(items, bytes);
    }

    private async Task<TransferEstimate?> ReadEstimateAsync(string source, ImmutableArray<FolderEntry> entries,
        CancellationToken token)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        List<string> folders = [];
        ulong bytes = 0;
        try
        {
            foreach (var entry in entries)
            {
                token.ThrowIfCancellationRequested();
                if (!names.Add(entry.Name))
                    continue;
                if (!WindowsPath.IsLeaf(entry.Name))
                    return null;
                // A link is copied without what it leads to, so it adds no bytes.
                if (entry.IsLink)
                    continue;
                if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
                    return null;
                if (entry.IsDirectory)
                {
                    if (index is null || folders.Count == IndexClient.FolderSizeNameLimit)
                        return null;
                    folders.Add(entry.Name);
                }
                else if (entry.Size is long size && size >= 0)
                    bytes = checked(bytes + (ulong)size);
                else
                    return null;
            }

            var items = (ulong)names.Count;
            if (folders.Count != 0 && index is { } client)
            {
                var reply = await client.ReadTreeTotalsAsync(source, folders, EstimateTimeout, token).ConfigureAwait(false);
                if (reply is not IndexOutcome<IndexedTreeTotals>.Available result)
                    return null;
                items = checked(items + result.Value.Items);
                bytes = checked(bytes + result.Value.Bytes);
            }
            return new TransferEstimate(items, bytes);
        }
        catch (OverflowException)
        {
            return null;
        }
    }

    private static ValueTask<bool> EnterAsync(OperationWork? work, CancellationToken token) => work is { } active
        ? active.Queue.EnterWorkAsync(active.Turn, token) : ValueTask.FromResult(true);

    private static void Leave(OperationWork? work)
    {
        if (work is { } active)
            active.Queue.LeaveWork(active.Turn);
    }

    private sealed record TransferRequest(TransferSource Source, TransferDestination Destination, ExistingFiles Policy, TransferAction Action)
    {
        internal UnfinishedTransfer? Unfinished { get; init; }
        internal OperationId? Replaces { get; init; }
        /// <summary>Also a Move that only renames takes a turn in the queue.</summary>
        internal bool TakesTurn { get; init; }
        internal SelectedNames SelectedNames { get; init; } = new(Source);
        /// <inheritdoc cref="AcceptedTransfer.IsLedByOthers"/>
        internal bool IsLedByOthers { get; init; }
    }

    private sealed record PreparedTransfer(ImmutableArray<SourcePart> Sources, EditParent Destination, EntryIdentity DestinationId,
        TransferRequest Request, Operation<TransferProgress, TransferReport> Progress, TransferAnswers Answers, MirrorOutputs? Outputs,
        OperationRecovery.Lease? Recovery, bool Continues)
    {
        internal DestinationReservations? Reservations { get; init; }
        internal string? DestinationName { get; init; }
        /// <summary>Null for a Move that only renames.</summary>
        internal OperationVolume? DestinationVolume { get; init; }
        internal bool DestinationKeepsLocalTime { get; init; }
        internal TransferReach? Reach { get; init; }
        /// <summary>The drives of the run before this one, which one of them ended; null for a first run.</summary>
        internal TransferReach? Lost { get; init; }
    }

    /// <summary>One source folder of a transfer, held open from preparation until the transfer ends.</summary>
    /// <param name="Index">The folder's place among the request's folders and the saved record's folders.</param>
    private sealed class SourcePart(TransferSource request, EditParent parent, EntryIdentity identity, int index) : IDisposable
    {
        internal TransferSource Request { get; } = request;
        internal EditParent Parent { get; } = parent;
        internal EntryIdentity Identity { get; } = identity;
        internal int Index { get; } = index;
        /// <summary>The place of the folder's first entry in the saved record's selection.</summary>
        internal int FirstIndex { get; set; }
        internal OperationVolume? Volume { get; set; }
        internal Guid? VolumeGuid { get; set; }
        internal string? ResolvedPath { get; set; }

        internal FileIdentity? FolderIdentity => VolumeGuid is { } volume ? new FileIdentity(volume, Identity.FileId) : null;

        internal OperationRecovery.SavedSource Save() => new(new(Parent.Path, Identity), Volume!.Id,
            (Request as TransferSource.Selection)?.Entries ?? []);

        public void Dispose() => Parent.Handle.Dispose();
    }

    /// <param name="Crew">Copies the files that the walk hands over; null when the walk copies nothing.</param>
    private readonly record struct Dispatch(TransferAction Action, OperationWork? Work, TransferStallWatch? Stall,
        Operation<TransferProgress, TransferReport> Progress, DestinationReservations? Reservations, CopyCrew? Crew)
    {
        internal bool ReportSelectedRoots => Reservations is not null;
    }

    /// <summary>A destination folder that a filter which skips empty folders has not needed yet.</summary>
    private abstract record MissingTarget
    {
        private MissingTarget() { }

        /// <summary>The folder that receives the entries of a source folder inside <paramref name="Parent"/>. The names
        /// table decides it when its first entry arrives: a new folder, an existing one to merge, or a conflict.</summary>
        /// <param name="Name">The requested destination name.</param>
        /// <param name="Root">The selected folder whose walk holds this one, which the destination must not be.</param>
        /// <param name="IsSelected">The source folder is a selected entry, whose destination's parent is checked too.</param>
        /// <param name="TakesNumber">The selected folder is copied into its own folder, or another selected entry has its name.</param>
        internal sealed record Child(Folders Parent, string SourceName, string Name, PreparedRename Capture, EditParent Source,
            EntryIdentity Root, bool IsSelected, bool TakesNumber) : MissingTarget;

        /// <summary>The folders below the destination that keep a source folder's path below the base folder.</summary>
        internal sealed record KeptPath(Folders Root, string Relative) : MissingTarget;
    }

    private sealed class Folders
    {
        private readonly CancellationToken _token;
        private readonly string _targetPath;
        private readonly ulong _targetVolume;
        private readonly MissingTarget.Child? _waitsIn;
        private MoveTarget? _target;

        internal Folders(EditParent source, MoveTarget target, CancellationToken token, DirectoryReadAhead? readAhead = null)
            : this(source, target.Parent.Path, target.SourceParent, target.Identity.Volume, token, readAhead)
        {
            _target = target;
        }

        /// <summary>A source folder whose destination folder the walk creates when its first entry arrives.</summary>
        /// <param name="targetVolume">The volume of the destination folder that holds the waiting one.</param>
        internal Folders(EditParent source, string targetPath, EntryIdentity sourceParent, ulong targetVolume,
            MissingTarget missing, CancellationToken token, DirectoryReadAhead? readAhead)
            : this(source, targetPath, sourceParent, targetVolume, token, readAhead)
        {
            Missing = missing;
            _waitsIn = missing as MissingTarget.Child;
        }

        private Folders(EditParent source, string targetPath, EntryIdentity sourceParent, ulong targetVolume,
            CancellationToken token, DirectoryReadAhead? readAhead)
        {
            Source = source;
            _targetPath = targetPath;
            _targetVolume = targetVolume;
            SourceParent = sourceParent;
            ReadAhead = readAhead;
            _token = token;
            Read = ReadChild;
        }

        internal EditParent Source { get; }
        // A waiting folder's path follows its parent's, whose name can be decided after the walk entered this folder.
        internal string TargetPath => _target?.Parent.Path ??
            (_waitsIn is { } child ? Path.Join(child.Parent.TargetPath, child.Name) : _targetPath);
        internal ulong TargetVolume => _target?.Identity.Volume ?? _targetVolume;
        internal EntryIdentity SourceParent { get; }
        internal MoveTarget Target => _target ?? throw new InvalidOperationException("The destination folder does not exist yet.");
        internal bool HasTarget => _target.HasValue;
        /// <summary>How to create the destination folder; null once it exists or failed.</summary>
        internal MissingTarget? Missing { get; private set; }
        internal bool HasFailed => !HasTarget && Missing is null;
        /// <summary>Why a kept path could not be created, which each entry placed there reports.</summary>
        internal EntryEditOutcome? Unavailable { get; private set; }
        /// <summary>A waiting folder's own result when it could not be entered; null when the folder above reports.</summary>
        internal TransferItem? Failure { get; private set; }
        internal DirectoryReadAhead? ReadAhead { get; }
        internal Guid? SourceVolume { get; init; }
        internal DirectoryScan? Listing { get; private set; }
        internal FileHints? Hints { get; set; }
        internal DestinationNames? Names { get; set; }
        internal HashSet<string>? SourceNames { get; set; }
        internal SyncFolder? Sync { get; init; }
        internal Func<string, TransferEntry?> Read { get; }
        internal bool IgnoresCase => Names is { IsCaseSensitive: false };
        /// <summary>The destination folder can hold files of another selected folder, so none is replaced.</summary>
        internal bool KeepsExisting { get; init; }
        /// <summary>The destination folder was there before, so its listing answers for the files that it has already.</summary>
        internal bool ListsTarget { get; set; }
        internal Dictionary<string, TransferEntry>? TargetRows { get; set; }
        /// <summary>The source folder as it is now, for selected entries, whose rows are as old as the selection.</summary>
        internal Dictionary<string, FolderEntry>? SourceRows { get; set; }
        /// <summary>The small files of the folder that the walk collects for the crew.</summary>
        internal Package? Package { get; set; }

        internal DirectoryScan OpenListing() => Listing = new DirectoryScan(Source.Handle, readAhead: ReadAhead);

        internal void Created(MoveTarget target)
        {
            _target = target;
            Missing = null;
        }

        internal void Fail(EntryEditOutcome? outcome, TransferItem? failure)
        {
            Unavailable = outcome;
            Failure = failure;
            Missing = null;
        }

        private TransferEntry? ReadChild(string name)
        {
            _token.ThrowIfCancellationRequested();
            var opened = Target.Parent.Handle.OpenChild(name, EntryAccess.Inspect, new(IgnoreCase: IgnoresCase));
            if (opened is EntryOpen.Failed { WindowsError: 2 or 3 })
                return null;
            if (opened is EntryOpen.Failed failure)
                throw new Win32Exception(failure.WindowsError);

            using var child = ((EntryOpen.Opened)opened).Entry;
            var error = child.ReadTransferEntry(name, out var entry, out var tag);
            if (error != 0)
                throw new Win32Exception(error);
            if (Names?.OwnSince is not null)
                entry = entry with { Arrived = child.ReadArrivalTime() };
            if (Names?.CanReplace != true && !UnfinishedFile.HasMark(entry) || !FileTransfer.IsFileOrLink(tag))
                return entry;
            error = child.ReadIdentity(out var identity);
            if (error != 0)
                throw new Win32Exception(error);
            return entry with { Identity = identity, Tag = tag };
        }
    }

    private sealed class Walk(ExistingFiles policy, Dispatch dispatch, TransferAnswers answers, CancellationToken token,
        MirrorOutputs? outputs, OperationRecovery.Lease? recoveryRecord, bool continues, CancellationToken closing)
    {
        private readonly ImmutableArray<TransferItem>.Builder _details = ImmutableArray.CreateBuilder<TransferItem>();
        private readonly Stack<FolderTransfer> _folders = new();
        private readonly Dictionary<TransferQuestionId, DeferredFile> _deferred = new();
        private readonly HashSet<DeferredFolder> _deferredFolders = new();
        // Files that another program held when their turn came, and when the last of them was refused.
        private readonly Queue<HeldFile> _held = new();
        private long _heldAt;
        private readonly EntryDelete _delete = new();
        private readonly Lock _replacementGate = new();
        private Dictionary<TransferReport.ReplacedName, TransferReport.Replacement?>? _replacements;
        // Files that the crew copies and the results after them, in walk order: a folder ends only after every file in it.
        private readonly LinkedList<Pending> _pending = new();
        // The packages that the crew does not have yet: the ones that still take files, and in a Move also full ones.
        private readonly List<Package> _open = [];
        // Files of the package that is being settled which must be copied over an existing file.
        private readonly List<Package> _again = [];
        private bool _settling;
        private bool _hasSettledCopies;
        // Files that the crew is done with and that stay open for the walk.
        private int _openFiles;
        private TransferStallWatch.CopyFile? _copied;
        // The destination folders that keep the source folders' paths, held until every copy into them settles.
        private readonly List<EntryHandle> _keptFolders = [];
        private SelectedRoots? _selection;
        // A copy worker or the estimate can report these while the walk runs.
        private volatile EntryEditOutcome.DestinationFull? _full;
        private volatile Shortage? _shortage;
        private bool _metExisting;
        private readonly HashSet<string> _unreachedPaths = new(StringComparer.Ordinal);
        internal required string Destination { get; init; }
        internal FileHints? Hints { get; init; }
        internal NameMask? Filter { get; init; }
        internal string? RelativeBase { get; init; }
        internal bool Verifies { get; init; }
        /// <summary>A source volume keeps local time where the destination does not, or the other way round.</summary>
        internal bool AllowsHourApart { get; init; }
        /// <summary>Null for a run that cannot wait for a drive that went away.</summary>
        internal TransferReach? Reach { get; init; }
        /// <summary>The drives of the run that this one goes on for, because one of them went away.</summary>
        internal TransferReach? Lost { get; init; }
        internal SyncPlan? Sync { get; init; }
        internal UnfinishedTransfer? Unfinished { get; init; }
        internal required SelectedNames SelectedNames { get; init; }

        // An ended folder holds its handles open until every file before it is settled, so this bounds what piles up behind
        // one slow file.
        private const int MostPending = 2048;
        private const int PackageFiles = 256;
        private const long PackageBytes = 8L << 20;
        // From here on, one listing of the destination folder costs less than a look at each name in it.
        private const int ListsTargetFrom = 16;
        // A Move takes files from a folder only after its listing, so the listing skips none. A larger folder starts sooner.
        private const int MostHeldPackages = 16;

        /// <summary>The walk goes no further: its recovery record cannot be written, the destination has no room, or a drive
        /// went away.</summary>
        internal bool EndsEarly => recoveryRecord?.WriteFailed == true || _full is not null || Reach is { IsLost: true };

        /// <summary>The estimate found more bytes than were free. <see cref="LacksRoom"/> decides whether that ends the walk.</summary>
        internal void ReportShortage(ulong needed, ulong free, bool fromSameVolume) =>
            _shortage = new(new(Destination, needed, free), fromSameVolume);

        /// <summary>Whether the destination has no room for the rest. An estimate that is too large proves that only when
        /// every selected entry takes a new name and its bytes, because an existing file can need no new bytes. A copy
        /// that is not settled can still find its name in use, so the answer waits for it. Runs inside the queue's
        /// work.</summary>
        private bool LacksRoom()
        {
            if (_shortage is { } shortage && _pending.Count == 0 && _open.Count == 0)
            {
                _shortage = null;
                if (!_metExisting && _selection is { } selection)
                {
                    var destination = selection.Roots[0].Target.Parent.Handle;
                    // The total can count a file that a FAT32 drive refuses, and the others can still fit.
                    if (destination.CanHoldFile(shortage.Outcome.Needed.GetValueOrDefault()) &&
                        !destination.CanStoreSmaller(shortage.FromSameVolume) && !MeetsExisting(selection))
                        _full = shortage.Outcome;
                }
            }
            return _full is not null;
        }

        /// <summary>Whether a selected entry that is not placed yet has its name in use at the destination. One listing
        /// answers for all of them.</summary>
        private bool MeetsExisting(SelectedRoots selection)
        {
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var source in selection.Sources)
            {
                var entries = ((TransferSource.Selection)source.Request).Entries;
                for (var index = Math.Max(0, selection.Unplaced - source.FirstIndex); index < entries.Length; index++)
                    names.Add(selection.DestinationName ?? entries[index].Name);
            }
            // A name that cannot be read can be in use.
            if (EntryHandle.OpenParent(selection.Roots[0].Target.Parent.Path, EntryAccess.List) is not EntryOpen.Opened opened)
                return true;
            using var destination = opened.Entry;
            using var scan = new DirectoryScan(destination);
            try
            {
                while (scan.MoveNext())
                {
                    token.ThrowIfCancellationRequested();
                    if (names.Contains(scan.Current.Name))
                        return true;
                }
                return false;
            }
            catch (Exception failure) when (failure is Win32Exception or InvalidDataException)
            {
                return true;
            }
        }

        /// <summary>Ends the walk when <paramref name="item"/> failed because the destination is full: every later file
        /// would fail too.</summary>
        private void NoteFull(TransferItem item)
        {
            var outcome = item switch
            {
                TransferItem.Edit edit => edit.Outcome,
                TransferItem.InterruptedOutput partial => partial.Failure,
                _ => null
            };
            if (IsFull(outcome))
                _full ??= new(Destination);

            // ERROR_HANDLE_DISK_FULL and ERROR_DISK_FULL.
            static bool IsFull(EntryEditOutcome? outcome) => outcome switch
            {
                EntryEditOutcome.CopyFailed { HResult: unchecked((int)0x80070027) or unchecked((int)0x80070070) } => true,
                EntryEditOutcome.Refused { WindowsError: 39 or 112 } => true,
                EntryEditOutcome.ReplacementIncomplete incomplete => IsFull(incomplete.Failure),
                _ => false
            };
        }

        internal TransferReport Report(bool stopped)
        {
            if (Reach is { IsLost: true } lost && !stopped)
                return new([], false, Counts: dispatch.Progress.ReadProgress().Progress.Counts) { Lost = lost };
            if (_full is { } full && !stopped)
                NoteUnplaced(full);
            foreach (var file in _deferred.Values)
                _details.Add(file.Conflict);
            foreach (var file in _held)
            {
                var refusal = KeepLeftover(file.Refusal);
                _details.Add(refusal);
                // A file that was held is listed after its last try, and the full disk left it none.
                if (_full is not null && !stopped)
                    NoteLeft(refusal, size: null);
            }
            foreach (var folder in _deferredFolders)
                _details.Add(folder.Report(completed: false));
            OrderDetails();
            return new(_details.ToImmutable(), stopped, Counts: dispatch.Progress.ReadProgress().Progress.Counts)
            {
                DestinationFailure = _full,
                Unreached = [.. _unreachedPaths],
                Replacements = _replacements,
                ChangedAfterComparison = Sync?.Changed ?? 0,
                LeftSourceAfterComparison = Sync?.LeftSource ?? 0
            };
        }

        /// <param name="roots">The folders of <paramref name="sources"/>, in the same order.</param>
        internal async Task<bool> RunAsync(Folders[] roots, ImmutableArray<SourcePart> sources, string? destinationName)
        {
            try
            {
                if (sources[0].Request is TransferSource.Folder)
                    return await SyncAsync(roots[0]).ConfigureAwait(false);

                _selection = new(roots, sources, destinationName);
                for (var part = 0; part < sources.Length; part++)
                {
                    var folders = roots[part];
                    EntryEditOutcome? unplaced = null;
                    if (RelativeBase is { } relativeBase)
                    {
                        await WaitForCopiesAsync(all: false).ConfigureAwait(false);
                        if (!await EnterAsync(dispatch.Work, token).ConfigureAwait(false))
                            return false;
                        try
                        {
                            using var watching = dispatch.Stall?.Begin(new(folders.Source.Path, folders.Target.Parent.Path));
                            Settle();
                            unplaced = KeepFolderPath(roots[part], relativeBase, out folders);
                        }
                        finally
                        {
                            Leave(dispatch.Work);
                        }
                        if (EndsEarly)
                            return true;
                    }

                    var selected = new HashSet<string>(StringComparer.Ordinal);
                    var entries = ((TransferSource.Selection)sources[part].Request).Entries;
                    folders.ListsTarget = entries.Length >= ListsTargetFrom;
                    for (var index = 0; index < entries.Length; index++)
                    {
                        token.ThrowIfCancellationRequested();
                        var entry = entries[index];
                        if (!selected.Add(entry.Name))
                            continue;
                        if (Filter?.Includes(entry.Name, entry.IsDirectory) == false)
                        {
                            LeaveOut(entry, folder: null);
                            continue;
                        }
                        if (unplaced is not null)
                        {
                            Record(new TransferItem.Edit(Path.Join(folders.Source.Path, entry.Name), unplaced), folder: null);
                            _selection.Unplaced = sources[part].FirstIndex + index + 1;
                            continue;
                        }

                        if (!await PlaceRootAsync(folders, entry, sources[part].FirstIndex + index, destinationName).ConfigureAwait(false) ||
                            !await DrainAsync().ConfigureAwait(false))
                            return false;
                        if (EndsEarly)
                            return true;
                    }
                }
                return true;
            }
            finally
            {
                await SettleCopiesAsync().ConfigureAwait(false);
                while (_folders.TryPop(out var folder))
                {
                    if (folder.Deferred is null)
                        _details.Add(folder.Report(completed: false));
                    if (folder.Parent is null && _full is { } full && dispatch.ReportSelectedRoots && !token.IsCancellationRequested)
                        NoteUnreached(folder.Source.Path, full, size: null);
                    folder.Dispose();
                }
                foreach (var kept in _keptFolders)
                    kept.Dispose();
                _keptFolders.Clear();
            }
        }

        /// <summary>Gives <paramref name="root"/>'s source folder the destination folder that keeps its path below
        /// <paramref name="relativeBase"/>, and creates the folders that are missing unless the filter skips empty
        /// folders; then the first entry placed there creates them. Runs inside the queue's work.</summary>
        /// <param name="folders">The source folder with that destination folder, or <paramref name="root"/> itself.</param>
        /// <returns>Why the source folder's entries stay where they are; null when they can be placed.</returns>
        private EntryEditOutcome? KeepFolderPath(Folders root, string relativeBase, out Folders folders)
        {
            folders = root;
            var source = Path.TrimEndingDirectorySeparator(root.Source.Path);
            var below = Path.TrimEndingDirectorySeparator(relativeBase);
            if (!SourceFolder.IsAtOrBelow(below, source))
                return new EntryEditOutcome.OutsideBase(source);
            var relative = source[below.Length..].TrimStart('\\');
            if (relative.Length == 0)
                return null;

            folders = new Folders(root.Source, Path.Join(root.Target.Parent.Path, relative), root.Target.SourceParent,
                root.Target.Identity.Volume, new MissingTarget.KeptPath(root, relative), token, root.ReadAhead)
            {
                SourceVolume = root.SourceVolume
            };
            return Filter is { SkipsEmptyFolders: true } || CreateTarget(folders) ? null : folders.Unavailable;
        }

        private EntryEditOutcome? CreateKeptPath(MissingTarget.KeptPath kept, out MoveTarget target)
        {
            target = default;
            var root = kept.Root;
            if (recoveryRecord?.BeforeChange(token) is { } recoveryFailure)
                return recoveryFailure;
            var missing = new Stack<string>(kept.Relative.Split('\\', StringSplitOptions.RemoveEmptyEntries).Reverse());
            var opened = CreateDestination(root.Target.Parent, missing, dispatch.Stall, token);
            if (opened is EditParentOpen.Failed failed)
                return failed.Outcome;
            var created = ((EditParentOpen.Opened)opened).Parent;
            _keptFolders.Add(created.Handle);
            var error = created.Handle.ReadIdentity(out var identity);
            if (error != 0)
                return new EntryEditOutcome.Refused(created.Path, error);
            if (identity.Volume != root.Target.Identity.Volume)
                return new EntryEditOutcome.DifferentVolume(created.Path);
            target = new MoveTarget(created, identity, root.Target.SourceParent);
            return null;
        }

        /// <summary>Creates or opens the destination folder of <paramref name="folders"/> and the waiting folders above
        /// it, once. Runs inside the queue's work.</summary>
        /// <returns>False when the folder cannot be entered; <see cref="Folders.Unavailable"/> and
        /// <see cref="Folders.Failure"/> then say why, and every later call returns false too.</returns>
        private bool CreateTarget(Folders folders)
        {
            if (folders.HasTarget)
                return true;
            if (folders.Missing is not { } missing)
                return false;
            try
            {
                if (missing is MissingTarget.KeptPath kept)
                {
                    if (CreateKeptPath(kept, out var path) is { } outcome)
                    {
                        folders.Fail(outcome, failure: null);
                        return false;
                    }
                    folders.Created(path);
                    return true;
                }

                var child = (MissingTarget.Child)missing;
                if (!CreateTarget(child.Parent))
                {
                    // A waiting folder above reports its own failure; a kept path is reported for each selected entry.
                    var above = child.Parent.Unavailable;
                    folders.Fail(above, child.IsSelected && above is not null ? new TransferItem.Edit(child.Source.Path, above) : null);
                    return false;
                }
                if (CreateChild(child, out var target) is { } failure)
                {
                    folders.Fail(outcome: null, failure);
                    return false;
                }
                folders.Created(target);
                return true;
            }
            catch (Win32Exception error)
            {
                var refused = new EntryEditOutcome.Refused(folders.TargetPath, error.NativeErrorCode);
                folders.Fail(refused, missing is MissingTarget.Child failed ? new TransferItem.Edit(failed.Source.Path, refused) : null);
                return false;
            }
        }

        /// <summary>Decides a waiting folder's destination by the names table, as a folder that does not wait is
        /// decided, and creates or opens it.</summary>
        /// <returns>The folder's own result when it cannot be entered: a refusal, a conflict, or Skip.</returns>
        private TransferItem? CreateChild(MissingTarget.Child child, out MoveTarget target)
        {
            target = default;
            var parent = child.Parent;
            var names = NamesFor(parent);
            var sourcePath = child.Source.Path;
            if (parent.SourceNames?.Add(child.SourceName) == false)
                return new TransferItem.Conflict(sourcePath, Path.Join(parent.TargetPath, child.Name), TransferConflict.AmbiguousName);
            var error = child.Capture.Captured.ReadTag(out var tag);
            if (error != 0)
                return new TransferItem.Edit(sourcePath, new EntryEditOutcome.Refused(sourcePath, error));
            var entry = TransferEntry.From(new FolderEntry(child.SourceName, tag.Attributes, Size: null, Modified: null), tag);
            var placement = names.Reserve(entry, child.Name, child.TakesNumber, parent.Read, continues);
            if (child.IsSelected)
                NoteName(parent, sourcePath, child.Name, placement);
            MoveTarget opened = default;
            var result = placement switch
            {
                Placement.Numbered numbered => names.PlaceNumbered(entry, numbered, parent.Read, next =>
                {
                    var failure = OpenFolderTarget(parent, child.Source, child.Capture.Identity, child.Root, child.IsSelected, next,
                        out opened);
                    if (failure is null)
                        names.RecordNumbered(next, opened.Identity);
                    return failure;
                }),
                Placement.Create or Placement.Merge => OpenFolderTarget(parent, child.Source, child.Capture.Identity, child.Root,
                    child.IsSelected, placement, out opened),
                Placement.Skip => new TransferItem.Kept(sourcePath, AlreadyCurrent: false),
                Placement.TypeMismatch mismatch => new TransferItem.Conflict(sourcePath,
                    Path.Join(parent.Target.Parent.Path, mismatch.Name), TransferConflict.DifferentKind),
                _ => throw new InvalidOperationException("Unknown placement decision for a folder.")
            };
            target = opened;
            return result;
        }

        /// <summary>Checks that a folder is not copied into itself, and makes <paramref name="destination"/> the folder that
        /// receives a source folder's entries. The target takes its handle, or another one for a filter's view of the folder.</summary>
        /// <remarks>Paths are compared only for a selected folder. The folder above another one's destination is not inside
        /// <paramref name="root"/> then, so the destination is inside it only when it is that folder. A Sync has compared the
        /// paths of its two folders before.</remarks>
        private EntryEditOutcome? OpenTarget(EntryHandle destination, EntryTag tag, Folders parent, string name,
            EditParent source, EntryIdentity sourceIdentity, EntryIdentity root, bool isSelected, out MoveTarget target)
        {
            target = default;
            var destinationPath = Path.Join(parent.Target.Parent.Path, name);
            var error = destination.ReadIdentity(out var identity);
            if (error != 0)
                return new EntryEditOutcome.Refused(destinationPath, error);
            if (identity.Volume != parent.Target.Identity.Volume)
                return new EntryEditOutcome.DifferentVolume(destinationPath);
            if (identity == sourceIdentity || identity == root)
                return new EntryEditOutcome.DestinationInsideSource(destinationPath);
            if (isSelected && dispatch.ReportSelectedRoots && CheckFolderDestination(source, new(destinationPath, destination)) is { } refused)
                return refused;

            token.ThrowIfCancellationRequested();
            if ((tag.Attributes & FileAttributes.ReparsePoint) == 0)
            {
                target = new MoveTarget(new(destinationPath, destination), identity, sourceIdentity);
                return null;
            }
            var view = destination.OpenDirectoryView(parent.Target.Parent.Handle, name, tag,
                new(EntryAccess.Traverse, parent.IgnoresCase));
            if (view is EntryOpen.Failed inaccessible)
                return new EntryEditOutcome.Refused(destinationPath, inaccessible.WindowsError);
            target = new MoveTarget(new EditParent(destinationPath, ((EntryOpen.Opened)view).Entry), identity, sourceIdentity);
            return null;
        }

        private async Task<bool> SyncAsync(Folders roots)
        {
            using var listing = roots.OpenListing();
            var source = roots.Source.Path;
            roots.Hints = Hints?.Start(source);
            roots.ListsTarget = true;
            while (await WaitForCopiesAsync(all: false).ConfigureAwait(false) &&
                await EnterAsync(dispatch.Work, token).ConfigureAwait(false))
            {
                try
                {
                    using var watching = dispatch.Stall?.Begin(new(source, roots.Target.Parent.Path));
                    Settle();
                    if (PlaceHint(roots, parent: null))
                    {
                        if (EndsEarly)
                            return true;
                        continue;
                    }
                    if (!await listing.MoveNextAsync(token).ConfigureAwait(false))
                    {
                        roots.Sync?.NoteListed();
                        return true;
                    }
                    var entry = listing.Current;
                    if (roots.Hints?.TryVisit(entry.Name) == false || LeavesIdle(roots, entry))
                        continue;
                    if (!TryHandOver(roots, entry, parent: null))
                        Place(roots, entry.Name, parent: null, size: entry.Size);
                    if (EndsEarly)
                        return true;
                }
                catch (Win32Exception failure)
                {
                    Record(new TransferItem.Edit(source, new EntryEditOutcome.Refused(source, failure.NativeErrorCode)), folder: null);
                    return true;
                }
                catch (InvalidDataException)
                {
                    Record(new TransferItem.Edit(source, new EntryEditOutcome.UnresolvedPath(source)), folder: null);
                    return true;
                }
                finally
                {
                    Leave(dispatch.Work);
                }
                if (!await DrainAsync().ConfigureAwait(false))
                    return false;
                if (EndsEarly)
                    return true;
            }
            return false;
        }

        private async Task<bool> DrainAsync()
        {
            var settlesFirst = false;
            while (_folders.TryPeek(out var folder))
            {
                token.ThrowIfCancellationRequested();
                if (_shortage is not null || settlesFirst)
                    await SettleAllAsync().ConfigureAwait(false);
                await WaitForCopiesAsync(all: false).ConfigureAwait(false);
                if (!await EnterAsync(dispatch.Work, token).ConfigureAwait(false))
                    return false;
                if (settlesFirst)
                    folder.ListAgain();
                settlesFirst = false;
                var path = folder.Folders.Source.Path;
                TransferItem? result;
                try
                {
                    using var watching = dispatch.Stall?.Begin(new(path, folder.Folders.TargetPath));
                    Settle();
                    if (LacksRoom())
                        return true;
                    // A folder whose destination could not be entered is not read further, as when it fails on entry.
                    var failed = folder.Folders.HasFailed;
                    if (!failed && PlaceHint(folder.Folders, folder))
                    {
                        if (EndsEarly)
                            return true;
                        continue;
                    }
                    if (!failed && await folder.NextAsync(token).ConfigureAwait(false) is { } child)
                    {
                        if (Filter?.Includes(child.Name, child.IsDirectory) == false)
                            LeaveOut(child, folder);
                        else if (Unfinished?.Entries.Includes(Path.Join(path, child.Name)) == false)
                            folder.HoldLeftOut(child.Name);
                        else if (folder.Folders.Hints?.TryVisit(child.Name) != false && !LeavesIdle(folder.Folders, child) && !TryHandOver(folder.Folders, child, folder))
                            Place(folder.Folders, child.Name, folder, listed: child.Attributes, size: child.Size);
                        if (EndsEarly)
                            return true;
                        continue;
                    }
                    GiveOut(folder.Folders);
                    // The crew removed files while the listing ran, so it is read once more for files that it skipped.
                    if (!failed && folder.RemovesWhileListing)
                    {
                        settlesFirst = true;
                        continue;
                    }
                    folder.Folders.Sync?.NoteListed();
                    result = folder.Deferred is null && _pending.Count == 0 ? Finish(folder) : null;
                }
                catch (Win32Exception failure)
                {
                    result = new TransferItem.Edit(path, new EntryEditOutcome.Refused(path, failure.NativeErrorCode));
                }
                catch (InvalidDataException)
                {
                    result = new TransferItem.Edit(path, new EntryEditOutcome.UnresolvedPath(path));
                }
                finally
                {
                    Leave(dispatch.Work);
                }
                _folders.Pop();
                GiveOut(folder.Folders);
                folder.EndListing();
                if (dispatch.Action == TransferAction.Move)
                    folder.Parent?.SkipOnRestart(path);
                if (_pending.Count != 0)
                    _pending.AddLast(new Pending.FolderEnd(folder, result));
                else
                    EndFolder(folder, result);
            }
            return true;
        }

        private void EndFolder(FolderTransfer folder, TransferItem? result)
        {
            folder.Dispose();
            if (folder.Deferred is { } pending)
            {
                pending.Keep = folder.Keep || result is not null;
                pending.HoldsLeftOut |= folder.HoldsLeftOut;
            }
            if (result is not null)
                Record(result, folder.Parent);
        }

        /// <summary>Waits outside the queue's work, so a paused turn can become quiet while copies finish.</summary>
        /// <param name="all">Waits for every file that the crew has; otherwise only until it takes more.</param>
        /// <returns>True, so a loop condition can wait before it enters work.</returns>
        private async ValueTask<bool> WaitForCopiesAsync(bool all)
        {
            if (!all && dispatch.Crew is { } crew)
                await crew.WaitForRoomAsync().ConfigureAwait(false);
            while (_pending.First?.Value is Pending.Copies { Package.Done: { IsCompleted: false } copying } &&
                (all || _pending.Count >= MostPending || Volatile.Read(ref _openFiles) >= MostOpenFiles))
                await copying.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            return true;
        }

        /// <summary>Records finished copies, and the results queued behind them, in walk order. Runs inside the queue's work.</summary>
        private void Settle()
        {
            _settling = true;
            try
            {
                while (_pending.First?.Value is { } next && next is not Pending.Copies { Package.Done.IsCompleted: false })
                {
                    _pending.RemoveFirst();
                    Apply(next, stopping: false);
                }
            }
            finally
            {
                _settling = false;
            }
        }

        /// <summary>Waits for every dispatched copy and records it, unless the operation stops first.</summary>
        private async Task SettleAllAsync()
        {
            GiveOut(of: null);
            while (_pending.Count != 0 && !token.IsCancellationRequested)
            {
                await WaitForCopiesAsync(all: true).ConfigureAwait(false);
                if (!await EnterAsync(dispatch.Work, token).ConfigureAwait(false))
                    return;
                try
                {
                    Settle();
                }
                finally
                {
                    Leave(dispatch.Work);
                }
            }
        }

        // Settles every dispatched copy before the walk releases its folders. On Stop, copies that
        // finished are still counted, and an unfinished one leaves its folder incomplete.
        private async Task SettleCopiesAsync()
        {
            try
            {
                await SettleAllAsync().ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
            }
            finally
            {
                _settling = true;
                try
                {
                    // First every copy, because the turn cannot end while one still works.
                    foreach (var copies in _pending.OfType<Pending.Copies>())
                        await copies.Package.Done.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                    while (_pending.First?.Value is { } next)
                    {
                        _pending.RemoveFirst();
                        Apply(next, stopping: true);
                    }
                }
                finally
                {
                    _settling = false;
                    _hasSettledCopies = true;
                }
            }
        }

        // A copy can place its file again and a folder end writes the folder, so both are watched for a stall.
        private void Apply(Pending next, bool stopping)
        {
            switch (next)
            {
                case Pending.Copies { Package: var package }:
                {
                    using var watching = dispatch.Stall?.Begin(package.Locations);
                    Finish(package, stopping);
                    break;
                }
                case Pending.Outcome result:
                    RecordSettled(result.Item, result.Folder, result.Bytes, result.Copied);
                    break;
                case Pending.FolderEnd end:
                {
                    var folders = end.Folder.Folders;
                    using var watching = dispatch.Stall?.Begin(new(folders.Source.Path, folders.TargetPath));
                    TransferItem? ended;
                    try
                    {
                        ended = end.Failure ?? (end.Folder.Deferred is null ? Finish(end.Folder) : null);
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested)
                    {
                        ended = end.Folder.Report(completed: false);
                    }
                    EndFolder(end.Folder, ended);
                    break;
                }
            }
        }

        internal async Task<bool> ApplyAnswersAsync(Task? comparison)
        {
            var work = dispatch.Work;
            while (_deferred.Count != 0 && !EndsEarly)
            {
                token.ThrowIfCancellationRequested();
                if (!answers.Ready.TryRead(out var answer))
                {
                    var ready = answers.Ready.WaitToReadAsync(token).AsTask();
                    // Mirror's comparison still needs access to the disk while it can make progress.
                    if (!ready.IsCompleted && comparison is { IsCompleted: false })
                        await Task.WhenAny(ready, comparison).ConfigureAwait(false);
                    if (!ready.IsCompleted && work is { } scheduled && !scheduled.Queue.WaitForAnswer(scheduled.Turn))
                        return false;
                    if (!await ready.ConfigureAwait(false) || !answers.Ready.TryRead(out answer))
                        return false;
                }

                token.ThrowIfCancellationRequested();
                var file = _deferred[answer.QuestionId];
                TransferItem result;
                if (answer.Decision == TransferDecision.Skip)
                {
                    result = new TransferItem.Kept(file.Conflict.Source, AlreadyCurrent: false);
                    Record(result, folder: null, bytes: file.Entry.Size);
                }
                else
                {
                    if (work is { } scheduled)
                        scheduled.Queue.ResumeAnswered(scheduled.Turn);
                    if (!await EnterAsync(work, token).ConfigureAwait(false))
                        return false;
                    try
                    {
                        using var watching = dispatch.Stall?.Begin(new(file.Source.Parent, file.DestinationParent));
                        result = ApplyAnswer(file, answer.Decision);
                        Record(result, folder: null, bytes: file.Entry.Size);
                    }
                    finally
                    {
                        Leave(work);
                    }
                }
                _deferred.Remove(answer.QuestionId);
                if (!result.HasFailed && result is not TransferItem.InterruptedOutput)
                    PublishHandled(file.Conflict.Source);
                if (file.Folder is not null && file.Names.ReservesNames && file.Replacement is { } replacement)
                {
                    var output = answer.Decision == TransferDecision.Replace
                        ? _replacements?.GetValueOrDefault(new(file.DestinationParentId.FileId, replacement.Observed.Name)) : null;
                    var verified = output?.Before == replacement.Observed.Identity ? output?.After : null;
                    file.Names.FinishReplacement(replacement.Observed, verified);
                }
                if (!await FinishAnsweredFoldersAsync(file.Folder, result is TransferItem.Edit { Outcome: EntryEditOutcome.Applied })
                    .ConfigureAwait(false))
                    return false;
            }
            return true;
        }

        /// <summary>Sets a file that another program holds aside for <see cref="RetryHeldAsync"/>, so no other file waits
        /// for it.</summary>
        /// <returns>False when the item is a result to record.</returns>
        private bool SetAside(TransferItem item, Folders folders, PreparedRename capture, EntryTag tag, FolderTransfer? parent,
            Placement placement, FileReplacement? replacement = null)
        {
            // Verify can find the source held after it wrote the copy; under a new number, another try would add a second copy.
            if (!IsHeld(item) || !FileTransfer.IsFileOrLink(tag) || placement is not (Placement.Create or Placement.Replace) ||
                Verifies && placement is Placement.Numbered)
                return false;
            WithdrawCopy();
            _held.Enqueue(new HeldFile(item, placement,
                new DeferredSource(item.Source, folders.Source.Path, folders.Target.SourceParent, capture.Identity),
                folders.Target.Parent.Path, folders.Target.Identity, DeferFolder(item.Source, parent), replacement, folders.Names!));
            _heldAt = Stopwatch.GetTimestamp();
            return true;
        }

        private static bool IsHeld(TransferItem item) => item is TransferItem.Edit edit && edit.Outcome switch
        {
            EntryEditOutcome.Refused refused => refused.Path == item.Source && EntryDelete.IsBusy(refused.WindowsError),
            // ERROR_SHARING_VIOLATION and ERROR_LOCK_VIOLATION.
            EntryEditOutcome.CopyFailed { HResult: unchecked((int)0x80070020) or unchecked((int)0x80070021) } => true,
            _ => false
        };

        /// <summary>Tries the files that another program held again, after all other files. A scanner holds a file only
        /// for a moment, which is usually over by then. A file refused just now gets 200 ms, and the files wait for that
        /// together, so many held files cost no more than one.</summary>
        /// <returns>False when the operation stops first.</returns>
        internal async Task<bool> RetryHeldAsync()
        {
            const int limitMilliseconds = 200;
            const int pauseMilliseconds = 20;
            while (_held.Count != 0)
            {
                var isLastTry = Stopwatch.GetElapsedTime(_heldAt).TotalMilliseconds >= limitMilliseconds;
                for (var left = _held.Count; left > 0; left--)
                {
                    token.ThrowIfCancellationRequested();
                    if (!await EnterAsync(dispatch.Work, token).ConfigureAwait(false))
                        return false;
                    var file = _held.Peek();
                    TransferItem result;
                    try
                    {
                        using var watching = dispatch.Stall?.Begin(new(file.Source.Parent, file.DestinationParent));
                        result = Retry(file, out var bytes);
                        _held.Dequeue();
                        var copied = _copied;
                        _copied = null;
                        if (!isLastTry && IsHeld(result))
                        {
                            _held.Enqueue(file);
                            copied?.Withdraw();
                            continue;
                        }
                        RecordSettled(result, folder: null, bytes, copied, isRoot: file.Folder is null);
                    }
                    finally
                    {
                        Leave(dispatch.Work);
                    }
                    if (!await FinishAnsweredFoldersAsync(file.Folder, result is TransferItem.Edit { Outcome: EntryEditOutcome.Applied })
                        .ConfigureAwait(false))
                        return false;
                    if (EndsEarly)
                        return true;
                }
                if (_held.Count != 0)
                    await Task.Delay(pauseMilliseconds, token).ConfigureAwait(false);
            }
            return true;
        }

        private TransferItem Retry(HeldFile file, out long? bytes)
        {
            long? size = null;
            var result = Reopen(file, (folders, source, tag) =>
            {
                size = source.Entry.Size;
                var placed = file.Placement switch
                {
                    Placement.Numbered numbered => CreateNumberedEntry(folders, source, tag,
                        file.Names.Number(source.Entry with { Name = numbered.RequestedName }, folders.Read), isSelected: file.Folder is null),
                    Placement.Create create => Create(folders, source, tag, new(folders.Target.Parent, create.Name)),
                    _ => file.Replacement is { } replacement ? Replace(folders, source, tag, replacement) : file.Refusal
                };
                RecordOutput(placed, source.Capture.Identity, tag, source.Entry);
                return placed;
            });
            bytes = size;
            // The first try can leave its output, and that must not hide why the file failed.
            return result is TransferItem.Edit { Outcome: EntryEditOutcome.NameInUse or EntryEditOutcome.DestinationChanged }
                ? file.Refusal : result;
        }

        private DeferredFolder? DeferFolder(string source, FolderTransfer? parent)
        {
            if (parent is null)
                return null;
            var moving = dispatch.Action == TransferAction.Move;
            if (moving)
                parent.SkipOnRestart(source);
            if (parent.Deferred is null)
            {
                DeferredFolder? child = null;
                for (var folder = parent; folder is not null; folder = folder.Parent)
                {
                    var pending = folder.Deferred;
                    var alreadyDeferred = pending is not null;
                    if (pending is null)
                    {
                        pending = new DeferredFolder(folder.Source, folder.Folders.TargetPath)
                        {
                            Created = folder.Folders.HasTarget && folder.Folders.Target is { SourceModified: { } modified } target
                                ? (target.Identity, modified) : null
                        };
                        _deferredFolders.Add(pending);
                        folder.Deferred = pending;
                    }
                    if (child is not null)
                    {
                        child.Parent = pending;
                        pending.Waiting++;
                        if (moving)
                            folder.SkipOnRestart(child.Source);
                    }
                    if (alreadyDeferred)
                        break;
                    child = pending;
                }
            }
            var deferred = parent.Deferred!;
            deferred.Waiting++;
            return deferred;
        }

        private async Task<bool> FinishAnsweredFoldersAsync(DeferredFolder? folder, bool completed)
        {
            var heldChild = false;
            while (folder is not null)
            {
                folder.Keep |= !completed;
                folder.HoldsLeftOut |= heldChild;
                if (--folder.Waiting != 0)
                    return true;

                TransferItem result;
                var stays = dispatch.Action == TransferAction.Copy || folder.Keep || folder.HoldsLeftOut;
                if (stays && folder.Created is null)
                    result = folder.Report(completed: !folder.Keep);
                else
                {
                    if (!await EnterAsync(dispatch.Work, token).ConfigureAwait(false))
                        return false;
                    try
                    {
                        using var watching = dispatch.Stall?.Begin(new(folder.Source, folder.Destination));
                        KeepDate(folder);
                        result = stays ? folder.Report(completed: !folder.Keep) : RemoveDeferredFolder(folder);
                    }
                    finally
                    {
                        Leave(dispatch.Work);
                    }
                }
                _deferredFolders.Remove(folder);
                Record(result, folder: null);
                completed = result is TransferItem.Folder { Completed: true };
                heldChild = folder.HoldsLeftOut;
                folder = folder.Parent;
            }
            return true;
        }

        private TransferItem ApplyAnswer(DeferredFile file, TransferDecision decision) => Reopen(file, (folders, source, tag) =>
        {
            if (source.Entry != file.Entry || tag != file.Tag)
                return new TransferItem.Edit(source.Path, new EntryEditOutcome.SourceChanged(source.Path));
            if (decision == TransferDecision.Replace)
            {
                if (file.Replacement is not { } replacement)
                    return file.Conflict;
                var result = Replace(folders, source, tag, replacement with { ApprovedAttributes = replacement.ProtectedAttributes });
                RecordOutput(result, source.Capture.Identity, tag, source.Entry);
                return result;
            }

            var numbered = CreateNumberedEntry(folders, source, tag,
                file.Names.Number(source.Entry with { Name = file.RequestedName }, folders.Read), isSelected: file.Folder is null);
            if (numbered is TransferItem.Edit { Outcome: EntryEditOutcome.Applied })
                outputs?.Refuse(new EntryEditOutcome.DestinationChanged(file.Conflict.Destination));
            return numbered;
        });

        /// <summary>Opens a file that waited, and its destination folder, and places it with <paramref name="place"/>
        /// when both are still the ones the walk met.</summary>
        private TransferItem Reopen(WaitingFile file, Func<Folders, TransferFileSource, EntryTag, TransferItem> place)
        {
            var source = file.Source.Path;
            var opened = ReopenSourceParent(file.Source);
            if (opened is EditParentOpen.Failed unavailableSource)
                return new TransferItem.Edit(source, unavailableSource.Outcome);
            var from = ((EditParentOpen.Opened)opened).Parent;
            using var sourceHandle = from.Handle;

            var prepared = CaptureRename(from, Path.GetFileName(source), token);
            if (prepared is RenamePreparation.Failed unavailableFile)
                return new TransferItem.Edit(source, unavailableFile.Outcome);
            var capture = ((RenamePreparation.Ready)prepared).Rename;
            try
            {
                var error = capture.ReadTransferEntry(out var entry, out var tag);
                if (error != 0)
                    return new TransferItem.Edit(source, new EntryEditOutcome.Refused(source, error));
                if (capture.Identity != file.Source.Identity)
                    return new TransferItem.Edit(source, new EntryEditOutcome.SourceChanged(source));

                var destination = file.DestinationParent;
                opened = OpenParent(destination, EntryAccess.Traverse);
                if (opened is EditParentOpen.Failed unavailableTarget)
                    return new TransferItem.Edit(source, unavailableTarget.Outcome);
                var to = ((EditParentOpen.Opened)opened).Parent;
                using var destinationHandle = to.Handle;
                error = destinationHandle.ReadIdentity(out var targetId);
                if (error != 0)
                    return new TransferItem.Edit(source, new EntryEditOutcome.Refused(destination, error));
                if (targetId != file.DestinationParentId)
                    return new TransferItem.Edit(source, new EntryEditOutcome.UnresolvedPath(destination));

                var folders = new Folders(from, new MoveTarget(to, targetId, file.Source.ParentId), token) { Names = file.Names };
                return place(folders, new TransferFileSource(from, capture, entry), tag);
            }
            catch (Win32Exception failure)
            {
                return new TransferItem.Edit(source, new EntryEditOutcome.Refused(file.DestinationParent, failure.NativeErrorCode));
            }
            finally
            {
                capture.Close();
            }
        }

        private async ValueTask<bool> PlaceRootAsync(Folders folders, FolderEntry entry, int index, string? destinationName)
        {
            if (_shortage is not null)
                await SettleAllAsync().ConfigureAwait(false);
            await WaitForCopiesAsync(all: false).ConfigureAwait(false);
            if (!await EnterAsync(dispatch.Work, token).ConfigureAwait(false))
                return false;
            try
            {
                using var watching = dispatch.Stall?.Begin(new(folders.Source.Path, folders.TargetPath));
                Settle();
                if (LacksRoom())
                    return true;
                _selection!.Unplaced = index + 1;
                // An entry that its listing gave no identity must be the one that the interrupted run captured. An
                // entry that the run did not reach has no capture, and is taken by its name, as that run takes it.
                EntryIdentity? captured = continues && entry.Identity is null &&
                    recoveryRecord?.Intent is OperationRecovery.Saved.Transfer { Captures: { } captures } &&
                    captures.TryGetValue(index, out var identity) ? identity : null;
                var selected = new SelectedRoot(index, entry.Identity, captured, destinationName);
                if (!TryHandOver(folders, entry, parent: null, selected))
                {
                    // The files before a folder do not wait until all of it is walked.
                    if (entry.IsDirectory)
                        GiveOut(folders);
                    Place(folders, entry.Name, parent: null, selected, listed: entry.Attributes, size: entry.Size);
                }
                return true;
            }
            finally
            {
                Leave(dispatch.Work);
            }
        }

        private bool PlaceHint(Folders folders, FolderTransfer? parent)
        {
            if (folders.Hints is not { } hints || hints.Next() is not { Identity: { } identity } hint ||
                identity.Volume != folders.SourceVolume || Filter?.Includes(hint.Name, isFolder: false) == false ||
                CaptureRename(folders.Source, hint.Name, token) is not RenamePreparation.Ready { Rename: var capture })
                return false;

            if (capture.Identity.FileId != identity.FileId || capture.Captured.ReadTag(out var tag) != 0 ||
                (tag.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0 ||
                capture.Captured.ReadResolvedPath() is not { } path || Path.GetFileName(path) != hint.Name)
            {
                capture.Close();
                return false;
            }

            folders.Sync?.NoteSeen(hint.Name);
            Place(folders, capture, parent, listed: tag.Attributes, size: hint.Size);
            hints.Placed(hint.Name);
            return true;
        }

        /// <param name="listed">The entry's attributes as the listing or the selection gives them; null when unknown.</param>
        /// <param name="size">The size as the listing or the selection gives it; null when unknown.</param>
        /// <param name="isNameTaken">A copy under the name was refused already, so none is tried again.</param>
        private void Place(Folders folders, string name, FolderTransfer? parent, SelectedRoot? selected = null,
            FileAttributes? listed = null, long? size = null, bool isNameTaken = false)
        {
            folders.Sync?.NoteSeen(name);
            var preparation = CaptureRename(folders.Source, name, token);
            if (preparation is RenamePreparation.Failed failed)
            {
                // SourceChanged here means that the folder has no entry of that name. A Move that continues has
                // nothing left to do for such a selected entry: an earlier run moved it in full.
                var movedBefore = continues && selected is not null && dispatch.Action == TransferAction.Move &&
                    failed.Outcome is EntryEditOutcome.SourceChanged;
                if (!movedBefore)
                    Record(new TransferItem.Edit(Path.Join(folders.Source.Path, name), failed.Outcome), parent);
                return;
            }
            Place(folders, ((RenamePreparation.Ready)preparation).Rename, parent, selected, listed, size, isNameTaken);
        }

        private void Place(Folders folders, PreparedRename capture, FolderTransfer? parent, SelectedRoot? selected = null,
            FileAttributes? listed = null, long? size = null, bool isNameTaken = false)
        {
            var name = capture.Name;
            var source = Path.Join(folders.Source.Path, name);
            var destinationName = selected is null ? name : SelectedNames.NumberedFolder(source) ?? selected.Value.DestinationName ?? name;
            var retained = false;
            try
            {
                if (Reach?.GivenUp(source) is { } broken)
                {
                    Record(broken, parent);
                    return;
                }
                if (capture.Identity.Volume != folders.SourceParent.Volume)
                {
                    Record(new TransferItem.Edit(source, new EntryEditOutcome.DifferentVolume(source)), parent);
                    return;
                }
                if (selected?.Captured is { } saved && capture.Identity != saved)
                {
                    Record(new TransferItem.Edit(source, new EntryEditOutcome.SourceChanged(source)), parent);
                    return;
                }
                if (selected?.Listed is { } identity)
                {
                    var current = capture.Identity;
                    if (current.FileId != identity.FileId)
                    {
                        Record(new TransferItem.Edit(source, new EntryEditOutcome.SourceChanged(source)), parent);
                        return;
                    }
                    var volume = folders.SourceVolume;
                    if (volume != identity.Volume)
                    {
                        var failure = volume.HasValue ? (EntryEditOutcome)new EntryEditOutcome.SourceChanged(source)
                            : new EntryEditOutcome.UnresolvedPath(source);
                        Record(new TransferItem.Edit(source, failure), parent);
                        return;
                    }
                }
                if (selected is { Listed: null, Captured: null } root && recoveryRecord is not null &&
                    recoveryRecord.BeforeChange(token, new OperationRecovery.Capture(root.Index, capture.Identity)) is { } saveFailure)
                {
                    Record(new TransferItem.Edit(source, saveFailure), parent);
                    return;
                }
                var samePath = folders.HasTarget && folders.Target.Identity == folders.Target.SourceParent &&
                    (destinationName == name || destinationName.Equals(name, StringComparison.OrdinalIgnoreCase) &&
                        !folders.Target.Parent.Handle.IsCaseSensitiveDirectory());
                if (dispatch.Action == TransferAction.Move && samePath)
                {
                    Record(new TransferItem.Edit(source, recoveryRecord?.BeforeChange(token) ??
                        capture.Apply(destinationName, token, folders.Target)), parent);
                    return;
                }
                var takesNumber = samePath || selected is not null && IsTakenByAnother(folders, source, destinationName);
                if (Filter is { SkipsEmptyFolders: true } && !PlaceSkippingEmptyFolders(folders, capture, parent, destinationName,
                        takesNumber, listed, out retained))
                    return;

                TransferEntry entry = default;
                EntryTag tag;
                var copying = dispatch.Action == TransferAction.Copy;
                var error = copying ? capture.Captured.ReadTag(out tag) : capture.ReadTransferEntry(out entry, out tag);
                if (error != 0)
                {
                    Record(new TransferItem.Edit(source, new EntryEditOutcome.Refused(source, error)), parent);
                    return;
                }
                if (copying)
                    entry = TransferEntry.From(new FolderEntry(name, tag.Attributes, Size: null, Modified: null), tag);
                var capturedMetadata = false;
                // The size decides how the crew copies a file.
                if (copying && (tag.IsNameSurrogate || size is null && dispatch.Crew is not null && FileTransfer.IsOrdinaryFile(tag)))
                {
                    error = capture.ReadTransferEntry(out entry, out tag);
                    if (error != 0)
                    {
                        Record(new TransferItem.Edit(source, new EntryEditOutcome.Refused(source, error)), parent);
                        return;
                    }
                    capturedMetadata = true;
                }
                if (outputs is { Failure: null } && !tag.IsDirectory && !capturedMetadata)
                {
                    var observedError = capture.ReadTransferEntry(out var observed, out var observedTag);
                    if (observedError != 0)
                        outputs.Refuse(new EntryEditOutcome.Refused(source, observedError));
                    else if (observedTag != tag)
                        outputs.Refuse(new EntryEditOutcome.SourceChanged(source));
                    else
                    {
                        entry = observed;
                        capturedMetadata = true;
                    }
                }

                var names = NamesFor(folders);
                if ((Lost?.Copies ?? Unfinished?.Copies)?.GetValueOrDefault(source) is { Output: { } output } copied)
                {
                    Record(FinishCopied(folders, new(folders.Source, capture, entry), copied, output), parent, entry.Size);
                    return;
                }
                if (folders.SourceNames?.Add(name) == false)
                {
                    Record(new TransferItem.Conflict(source, Path.Join(folders.Target.Parent.Path, destinationName),
                        TransferConflict.AmbiguousName), parent);
                    return;
                }
                if (continues && FragmentOf(folders, capture) is { } fragment)
                {
                    if (copying && !capturedMetadata && (error = capture.ReadTransferEntry(out entry, out tag)) != 0)
                    {
                        Record(new TransferItem.Edit(source, new EntryEditOutcome.Refused(source, error)), parent);
                        return;
                    }
                    capturedMetadata = true;
                    if (ResumeFragment(folders, new(folders.Source, capture, entry), fragment) is { } resumed)
                    {
                        if (selected is not null)
                            TakeName(Path.Join(folders.TargetPath, fragment.Name), source);
                        RecordOutput(resumed, capture.Identity, tag, entry);
                        Record(resumed, parent, entry.Size);
                        return;
                    }
                }
                // The attempt saves the recovery record first, so it waits until the record exists:
                // a name in use would otherwise leave a record of an operation that changed nothing.
                // A Sync goes straight to the destination's file when its comparison listed one there.
                if (!isNameTaken && !takesNumber && FileTransfer.IsOrdinaryFile(tag) && recoveryRecord is null or { IsWritten: true } &&
                    folders.Sync?.ExpectsNoDestination(name, ignoreCase: !names.IsCaseSensitive) != false)
                {
                    var claim = names.ReservesNames ? names.TryClaim(destinationName, entry.Kind) : null;
                    if (claim.HasValue || !names.ReservesNames)
                    {
                        if (selected is not null)
                            TakeName(Path.Join(folders.TargetPath, destinationName), source);
                        if (CanHandOver(folders) && recoveryRecord?.BeforeChange(token) is null)
                        {
                            HandOver(new HandedFile(folders, parent, name, destinationName, size ?? entry.Size ?? 0)
                            {
                                Claim = claim,
                                Capture = capture,
                                Entry = entry,
                                Tag = tag,
                                HasMetadata = capturedMetadata
                            });
                            retained = true;
                            return;
                        }
                        var file = new TransferFileSource(folders.Source, capture, entry);
                        var target = new TransferFileDestination(folders.Target.Parent, destinationName);
                        var attempt = Create(folders, file, tag, target);
                        if (!MayBeCollision(attempt, folders.Target, destinationName))
                        {
                            if (SetAside(attempt, folders, capture, tag, parent, new Placement.Create(destinationName)))
                                return;
                            RecordOutput(attempt, capture.Identity, tag, entry);
                            Record(attempt, parent, entry.Size);
                            return;
                        }
                        if (claim is { } reserved)
                            names.ReleaseClaim(reserved);
                    }
                }
                retained = PlaceExisting(folders, capture, parent, destinationName, takesNumber, entry, tag, capturedMetadata);
            }
            catch (Win32Exception failure)
            {
                RecordRefusal(folders, source, destinationName, failure, parent);
            }
            finally
            {
                if (!retained)
                    capture.Close();
            }
        }

        /// <summary>Finishes a file whose copy an earlier run confirmed: only its source is left to remove. A source that was
        /// saved since, as by the program that had it open, is copied again over that copy.</summary>
        private TransferItem FinishCopied(Folders folders, TransferFileSource source, TransferItem.Copied copied, ConfirmedCopy output)
        {
            var target = new TransferFileDestination(folders.Target.Parent, Path.GetFileName(copied.Destination));
            if (recoveryRecord?.BeforeChange(token) is { } recoveryFailure)
                return new TransferItem.Edit(source.Path, recoveryFailure);
            if (source.Entry == output.Source)
                return FileTransfer.Commit(source, target, output.Identity, _delete);

            var opened = target.Parent.Handle.OpenChild(target.Name, EntryAccess.Inspect);
            if (opened is EntryOpen.Failed failure)
                return new TransferItem.Edit(source.Path, new EntryEditOutcome.Refused(target.Path, failure.WindowsError));
            TransferEntry existing;
            using (var entry = ((EntryOpen.Opened)opened).Entry)
            {
                var error = entry.ReadTransferEntry(target.Name, out existing, out var tag);
                if (error != 0 || (error = entry.ReadIdentity(out var identity)) != 0)
                    return new TransferItem.Edit(source.Path, new EntryEditOutcome.Refused(target.Path, error));
                // The copy was changed too, so neither file can stand for the other.
                if (identity != output.Identity || !DestinationNames.MetadataMatches(output.Source, existing))
                    return new TransferItem.Conflict(source.Path, target.Path, TransferConflict.ContentMismatch);
                if (source.Entry.Kind != existing.Kind)
                    return new TransferItem.Conflict(source.Path, target.Path, TransferConflict.DifferentKind);
                existing = existing with { Identity = identity, Tag = tag };
            }
            var replacement = new FileReplacement(existing, folders.IgnoresCase);
            replacement = replacement with { ApprovedAttributes = replacement.ProtectedAttributes };
            return source.Entry.Link is not null ? CopyLink(source, target, replacement) : Copy(folders, source, target, replacement);
        }

        /// <summary>With a filter that skips empty folders, a folder waits for its first entry before its destination
        /// is decided, and any other entry first creates its waiting destination folder.</summary>
        /// <param name="listed">The listed attributes. Without the reparse-point flag they tell a file from a folder, so
        /// neither costs a tag read here; the entry's own read follows in <see cref="Place"/> or <see cref="EnterFolder"/>.</param>
        /// <returns>True when the entry goes on as without the form; false when it was handled here.</returns>
        private bool PlaceSkippingEmptyFolders(Folders folders, PreparedRename capture, FolderTransfer? parent,
            string destinationName, bool takesNumber, FileAttributes? listed, out bool retained)
        {
            retained = false;
            var plain = listed is { } attributes && (attributes & FileAttributes.ReparsePoint) == 0 ? attributes : (FileAttributes?)null;
            if (plain is { } file && (file & FileAttributes.Directory) == 0 && folders.HasTarget)
                return true;

            var source = Path.Join(folders.Source.Path, capture.Name);
            EntryTag tag = default;
            if (plain is null)
            {
                var error = capture.Captured.ReadTag(out tag);
                if (error != 0)
                {
                    Record(new TransferItem.Edit(source, new EntryEditOutcome.Refused(source, error)), parent);
                    return false;
                }
            }
            if (plain is { } folder ? (folder & FileAttributes.Directory) != 0 : tag.IsDirectory && !tag.IsNameSurrogate)
            {
                if (EnterFolder(folders, capture, capture.Name, placement: null, destinationName, takesNumber) is { } failure)
                    Record(failure, parent);
                else
                    retained = true;
                return false;
            }
            if (folders.HasTarget)
                return true;
            // The first file of a waiting folder: its own tag says whether any destination folder takes it.
            if (plain is not null)
            {
                var error = capture.Captured.ReadTag(out tag);
                if (error != 0)
                {
                    Record(new TransferItem.Edit(source, new EntryEditOutcome.Refused(source, error)), parent);
                    return false;
                }
            }
            // An entry that no destination folder takes, such as a cloud file that is copied, leaves its folder uncreated.
            if (!FileTransfer.IsFileOrLink(tag) &&
                !(dispatch.Action == TransferAction.Move && capture.Identity.Volume == folders.TargetVolume))
            {
                Record(new TransferItem.Edit(source, new EntryEditOutcome.UnsupportedEntry(source)), parent);
                return false;
            }
            if (CreateTarget(folders))
                return true;
            // A waiting folder reports its own failure when it ends; a kept path has no folder, so each entry reports it.
            if (parent is null && folders.Unavailable is { } unavailable)
                Record(new TransferItem.Edit(source, unavailable), folder: null);
            return false;
        }

        private void RecordRefusal(Folders folders, string source, string destinationName, Win32Exception failure,
            FolderTransfer? parent)
        {
            var path = Path.Join(folders.TargetPath, destinationName);
            Record(new TransferItem.Edit(source, new EntryEditOutcome.Refused(path, failure.NativeErrorCode)), parent);
        }

        /// <summary>Whether any run of the request gave the name to another selected entry, whose copy this one must not
        /// replace. The Skip policy replaces nothing.</summary>
        private bool IsTakenByAnother(Folders folders, string source, string name) => policy != ExistingFiles.Skip &&
            SelectedNames.IsTakenByAnother(Path.Join(folders.TargetPath, name), source,
                ignoreCase: !(folders.HasTarget && NamesFor(folders).IsCaseSensitive));

        /// <summary>Whether an entry keeps a file that has its name, because nobody knows whose it is. A file that the person chose to
        /// replace is known.</summary>
        private bool KeepsExisting(Folders folders, FolderTransfer? parent, string source, string name) => policy != ExistingFiles.Skip &&
            (folders.KeepsExisting || parent is null && SelectedNames.IsUncertain(Path.Join(folders.TargetPath, name))) &&
            Unfinished?.Kept.ContainsKey(source) != true;

        /// <summary>Notes the name that <paramref name="placement"/> gives a selected entry.</summary>
        private void NoteName(Folders folders, string source, string requestedName, Placement placement)
        {
            var path = Path.Join(folders.TargetPath, placement switch
            {
                Placement.Create create => create.Name,
                Placement.Replace replace => replace.Existing.Name,
                _ => requestedName
            });
            // The direct attempt can have taken the name before it found an entry of another kind there.
            if (placement is Placement.TypeMismatch)
                SelectedNames.Release(path, source);
            else
                TakeName(path, source);
        }

        private void TakeName(string path, string source)
        {
            if (policy != ExistingFiles.Skip && SelectedNames.Take(path, source))
                recoveryRecord?.SaveName(new(source, path, IsNumberedFolder: false));
        }

        /// <summary>The names table of the destination folder of <paramref name="folders"/>, made on first use.</summary>
        private DestinationNames NamesFor(Folders folders)
        {
            if (folders.Names is { } existing)
                return existing;
            var tables = dispatch.Reservations?.Folders;
            var names = tables?.GetValueOrDefault(folders.Target.Identity);
            if (names is null)
            {
                var sensitive = folders.Target.Parent.Handle.IsCaseSensitiveDirectory();
                names = new DestinationNames(policy, sensitive, reservesNames: tables is not null)
                {
                    Sync = folders.Sync,
                    Match = new() { AllowsHourApart = AllowsHourApart },
                    ReplacesLeftovers = Lost is not null || Unfinished is { Leftovers.Count: > 0 },
                    OwnSince = Lost is null ? null : Reach?.Since
                };
                if (tables is not null)
                    names = tables.GetOrAdd(folders.Target.Identity, names);
                else if (!sensitive && folders.Source.Handle.IsCaseSensitiveDirectory())
                    folders.SourceNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            }
            return folders.Names = names;
        }

        /// <summary>Places an entry by the existing-files policy when the direct attempt did not run or found the name in use.</summary>
        /// <param name="read">Reads an entry of the destination folder; null reads it from the drive.</param>
        /// <returns>True when a started folder or the crew keeps the capture open.</returns>
        private bool PlaceExisting(Folders folders, PreparedRename capture, FolderTransfer? parent, string destinationName,
            bool takesNumber, TransferEntry entry, EntryTag tag, bool capturedMetadata, Func<string, TransferEntry?>? read = null)
        {
            var name = capture.Name;
            var source = Path.Join(folders.Source.Path, name);
            var names = folders.Names!;
            int error;
            if (dispatch.Action == TransferAction.Copy && !tag.IsDirectory && !capturedMetadata &&
                (error = capture.ReadTransferEntry(out entry, out tag)) != 0)
            {
                Record(new TransferItem.Edit(source, new EntryEditOutcome.Refused(source, error)), parent);
                return false;
            }
            var leftover = Unfinished is not null && Unfinished.Leftovers.TryGetValue(source, out var left) ? left : (EntryIdentity?)null;
            // The file that was being copied when the drive went away.
            if (Lost is not null && FragmentOf(folders, capture) is { } cut)
                leftover = cut.Identity;
            // The listing already says that a folder is there, and the walk opens it next.
            if (tag.IsDirectory && !tag.IsNameSurrogate)
                read ??= asked => FindListed(folders, names, asked) is { Kind: TransferKind.Folder } listed ? listed : folders.Read(asked);
            var placement = names.Reserve(entry, destinationName, takesNumber, read ?? folders.Read, continues, leftover,
                Lost is null || Reach is null ? EarlierCopy.Settled : Reach.EarlierCopyOf(source),
                keepsExisting: KeepsExisting(folders, parent, source, destinationName));
            if (parent is null && dispatch.ReportSelectedRoots)
                NoteName(folders, source, destinationName, placement);
            _metExisting |= placement is not Placement.Create;
            // The person chose to replace the file that the list showed.
            if (placement is Placement.Replace { IsLeftover: false, Existing: var found } &&
                Unfinished?.Kept.GetValueOrDefault(source)?.Version is { } shown && shown != new FileVersion(found.Size, found.Modified))
            {
                Record(new TransferItem.Edit(source, new EntryEditOutcome.DestinationChanged(Path.Join(folders.Target.Parent.Path, found.Name))),
                    parent);
                return false;
            }
            if (placement is Placement.Compare compare)
            {
                var target = new TransferFileDestination(folders.Target.Parent, compare.Existing.Name);
                if (!FileTransfer.HasSameContent(new(folders.Source, capture, entry), target, folders.IgnoresCase,
                        ActivityFor(BeginCopy(name))))
                {
                    WithdrawCopy();
                    placement = new Placement.Replace(compare.Existing);
                }
                else
                {
                    var kept = new TransferItem.Kept(source, AlreadyCurrent: true);
                    RecordOutput(kept, capture.Identity, tag, entry);
                    Record(kept, parent, entry.Size);
                    return false;
                }
            }
            // A filtered Move walks the folder instead of renaming it, so the entries it leaves out stay.
            var createsFolder = placement is Placement.Create && entry.Kind == TransferKind.Folder &&
                (dispatch.Action == TransferAction.Copy || capture.Identity.Volume != folders.Target.Identity.Volume ||
                 Filter is not null || Unfinished?.Entries.IsAbove(source) == true);
            if (placement is Placement.Merge || createsFolder)
            {
                var failure = placement is Placement.Numbered numbered
                    ? CreateNumberedFolder(folders, new(folders.Source, capture, entry), numbered)
                    : StartFolder(folders, capture, name, placement);
                if (failure is null)
                    return true;
                Record(failure, parent);
                return false;
            }

            var destination = folders.Target.Parent.Path;
            UInt128? reportFolder = dispatch.ReportSelectedRoots && parent is null
                ? folders.Target.Identity.FileId : null;
            var replacement = placement switch
            {
                Placement.Replace existing => new FileReplacement(existing.Existing, folders.IgnoresCase, reportFolder)
                {
                    IsLeftover = existing.IsLeftover
                },
                Placement.Current { Existing: { } existing } when continues =>
                    new FileReplacement(existing, folders.IgnoresCase, reportFolder),
                _ => (FileReplacement?)null
            };
            var protectedAttributes = replacement?.ProtectedAttributes ?? 0;
            var needsAnswer = policy == ExistingFiles.Ask || protectedAttributes != 0;
            // A leftover is not the person's file, and it got its attributes from the source, so nothing is left to ask.
            if (replacement is { IsLeftover: true } own)
            {
                replacement = own with { ApprovedAttributes = protectedAttributes };
                needsAnswer = false;
            }
            if (placement is Placement.Replace && !needsAnswer && replacement is { } replaced && replaced.CanReplace(capture.Identity) &&
                FileTransfer.IsOrdinaryFile(tag) && CanHandOver(folders) && recoveryRecord?.BeforeChange(token) is null)
            {
                HandOver(new HandedFile(folders, parent, name, replaced.Observed.Name, entry.Size ?? 0)
                {
                    Capture = capture,
                    Entry = entry,
                    Tag = tag,
                    HasMetadata = true,
                    Placement = placement,
                    Replacement = replaced
                });
                return true;
            }
            TransferItem item = placement switch
            {
                Placement.Numbered numbered => CreateNumberedEntry(folders, new(folders.Source, capture, entry), tag, numbered,
                    isSelected: parent is null),
                Placement.Create create => Create(folders, new(folders.Source, capture, entry), tag, new(folders.Target.Parent, create.Name)),
                // Only a recovered output names its existing file. A Sync plan's Current already applied its rule,
                // which reads the file on Continue when only Ignore date calls it current. A link's rule compared all of it.
                Placement.Current { Existing: not null } current when continues && entry.Link is null =>
                    FileTransfer.CheckCurrent(new(folders.Source, capture, entry),
                        new(folders.Target.Parent, current.Name ?? destinationName), folders.IgnoresCase, names.Match,
                        ActivityFor(BeginCopy(name))),
                Placement.Current or Placement.Skip => KeptBy(placement, folders, source, entry),
                Placement.Replace when replacement is { } update && !needsAnswer =>
                    Replace(folders, new(folders.Source, capture, entry), tag, update),
                Placement.Replace replace => new TransferItem.Conflict(source, Path.Join(destination, replace.Existing.Name),
                    TransferConflict.Replacement),
                Placement.TypeMismatch mismatch => new TransferItem.Conflict(source, Path.Join(destination, mismatch.Name),
                    TransferConflict.DifferentKind),
                _ => throw new InvalidOperationException("Unknown placement decision.")
            };
            if (SetAside(item, folders, capture, tag, parent, placement, replacement))
                return false;
            if (item is TransferItem.Conflict)
                WithdrawCopy();
            RecordOutput(item, capture.Identity, tag, entry);
            if (needsAnswer && item is TransferItem.Conflict conflict && FileTransfer.IsOrdinaryFile(tag))
            {
                var folder = DeferFolder(source, parent);
                FileReplacement? allowed = null;
                if (replacement is { } checkedTarget && checkedTarget.CanApprove(capture.Identity))
                {
                    allowed = names.ReservesNames ? checkedTarget with { ReportFolder = folders.Target.Identity.FileId } : checkedTarget;
                    if (folder is not null && names.ReservesNames)
                        names.TrackReplacement(checkedTarget.Observed);
                }
                var id = answers.Ask(dispatch.Progress, conflict, allowed.HasValue, protectedAttributes, new(entry.Size, entry.Modified),
                    replacement is { Observed: var existing } ? new FileVersion(existing.Size, existing.Modified) : null);
                var original = new DeferredSource(source, folders.Source.Path, folders.Target.SourceParent, capture.Identity);
                _deferred.Add(id, new(conflict, original, folders.Target.Parent.Path, folders.Target.Identity, destinationName,
                    entry, tag, folder, allowed, names));
            }
            else
                Record(item, parent, entry.Size);
            return false;
        }

        /// <summary>Whether the crew can copy files of the folder. A Move on one volume only renames.</summary>
        private bool CanHandOver(Folders folders) => dispatch.Crew is not null && !_hasSettledCopies &&
            (dispatch.Action == TransferAction.Copy || folders.TargetVolume != folders.SourceParent.Volume);

        /// <summary>Gives a plain file to the crew without opening it, so the walk does not wait for the drive once for each
        /// file.</summary>
        /// <returns>False when the walk must look at the entry itself.</returns>
        private bool TryHandOver(Folders folders, FolderEntry entry, FolderTransfer? parent, SelectedRoot? selected = null)
        {
            if (!CanHandOver(folders) || entry.Size is not { } size || entry.IsLink || !folders.HasTarget || Unfinished is not null ||
                (entry.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0 ||
                folders.Target.Identity == folders.Target.SourceParent ||
                selected is { Captured: not null } || selected is { Listed: null } && recoveryRecord is not null ||
                selected is { Listed: { } identity } && identity.Volume != folders.SourceVolume)
                return false;

            var source = Path.Join(folders.Source.Path, entry.Name);
            if (Reach?.GivenUp(source) is not null)
                return false;
            var targetName = selected is { } root ? SelectedNames.NumberedFolder(source) ?? root.DestinationName ?? entry.Name : entry.Name;
            if (Lost?.Copies.ContainsKey(source) == true || selected is not null && IsTakenByAnother(folders, source, targetName))
                return false;
            var names = NamesFor(folders);
            if (folders.SourceNames?.Contains(entry.Name) == true)
                return false;
            // Another run of the transfer can have written there, and only the drive tells that.
            var existing = continues || Lost is not null ? null : FindListed(folders, names, targetName);
            if (existing is { } listed)
            {
                if (listed.Tag is not { } tag || !FileTransfer.IsOrdinaryFile(tag))
                    return false;
                if (TryKeep(folders, entry, listed, parent, selected, targetName))
                    return true;
            }
            else if (folders.Sync?.ExpectsNoDestination(entry.Name, ignoreCase: !names.IsCaseSensitive) == false)
                return false;
            if (recoveryRecord is { IsWritten: false } || recoveryRecord?.BeforeChange(token) is not null)
                return false;
            NameClaim? claim = null;
            if (names.ReservesNames && (claim = names.TryClaim(targetName, TransferKind.File)) is null)
                return false;

            folders.Sync?.NoteSeen(entry.Name);
            folders.SourceNames?.Add(entry.Name);
            if (selected is not null)
                TakeName(Path.Join(folders.TargetPath, targetName), source);
            HandOver(new HandedFile(folders, parent, entry.Name, targetName, size)
            {
                Claim = claim,
                Selected = selected,
                IsNameTaken = existing is not null
            });
            return true;
        }

        /// <summary>Leaves out a folder in which the comparison found nothing to copy.</summary>
        /// <remarks>A Mirror reads every folder. It deletes what the source has no more, so it must also copy what came there since,
        /// such as the new name of a file.</remarks>
        private bool LeavesIdle(Folders folders, FolderEntry entry)
        {
            if (outputs is not null || !entry.IsDirectory || folders.Sync is not { } sync || !folders.HasTarget ||
                !sync.IsIdle(entry.Name, ignoreCase: !NamesFor(folders).IsCaseSensitive) ||
                FindListed(folders, NamesFor(folders), entry.Name)?.Kind != (entry.IsLink ? TransferKind.FolderLink : TransferKind.Folder))
                return false;
            sync.NoteSeen(entry.Name);
            return true;
        }

        /// <summary>Finds an entry in the listing of the destination folder, which is read once.</summary>
        /// <returns>Null when the folder has no such entry, or is not listed.</returns>
        private TransferEntry? FindListed(Folders folders, DestinationNames names, string name)
        {
            if (!folders.ListsTarget)
                return null;
            if (folders.TargetRows is not { } rows)
            {
                var opened = folders.Target.CanList ? null : EntryHandle.OpenParent(folders.Target.Parent.Path, EntryAccess.List);
                if (opened is EntryOpen.Failed)
                {
                    folders.ListsTarget = false;
                    return null;
                }
                rows = new(names.IsCaseSensitive ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase);
                using var folder = (opened as EntryOpen.Opened)?.Entry;
                using var scan = new DirectoryScan(folder ?? folders.Target.Parent.Handle);
                try
                {
                    while (scan.MoveNext())
                    {
                        token.ThrowIfCancellationRequested();
                        dispatch.Stall?.Progressed();
                        rows[scan.Current.Name] = TransferEntry.From(scan.Current, scan.Tag) with { Tag = scan.Tag };
                    }
                }
                catch (Exception failure) when (failure is Win32Exception or InvalidDataException)
                {
                    folders.ListsTarget = false;
                    return null;
                }
                folders.TargetRows = rows;
            }
            return rows.TryGetValue(name, out var row) ? row : null;
        }

        /// <summary>Records a file whose existing file stays by the rule, without opening either.</summary>
        private bool TryKeep(Folders folders, FolderEntry entry, TransferEntry listed, FolderTransfer? parent, SelectedRoot? selected,
            string targetName)
        {
            var names = folders.Names!;
            var file = TransferEntry.From(entry, new EntryTag(entry.Attributes, 0));
            if (names.ReservesNames && names.IsReserved(targetName) || !names.StaysAsListed(file, listed))
                return false;
            if (selected is { } root)
            {
                if (ReadCurrent(folders, root, entry.Name) is not { } current)
                    return false;
                entry = current;
                file = TransferEntry.From(entry, new EntryTag(entry.Attributes, 0));
                if (!names.StaysAsListed(file, listed))
                    return false;
            }
            var source = Path.Join(folders.Source.Path, entry.Name);
            var placement = names.Reserve(file, targetName, read: _ => listed);
            folders.Sync?.NoteSeen(entry.Name);
            folders.SourceNames?.Add(entry.Name);
            if (selected is not null && dispatch.ReportSelectedRoots)
                NoteName(folders, source, targetName, placement);
            _metExisting = true;
            outputs?.NoteUnchanged();
            Record(KeptBy(placement, folders, source, file), parent, entry.Size);
            return true;
        }

        /// <summary>Finds a selected file in a listing of its folder, which is read once. An operation before this one can have
        /// changed the file after the person selected it.</summary>
        /// <returns>Null when the walk must look at the entry itself.</returns>
        private FolderEntry? ReadCurrent(Folders folders, SelectedRoot root, string name)
        {
            if (folders.SourceRows is not { } rows)
            {
                folders.SourceRows = rows = new(StringComparer.Ordinal);
                if (EntryHandle.OpenParent(folders.Source.Path, EntryAccess.List) is EntryOpen.Opened opened)
                {
                    using var folder = opened.Entry;
                    using var scan = new DirectoryScan(folder, folders.SourceVolume);
                    try
                    {
                        while (scan.MoveNext())
                        {
                            token.ThrowIfCancellationRequested();
                            dispatch.Stall?.Progressed();
                            rows[scan.Current.Name] = scan.Current;
                        }
                    }
                    catch (Exception failure) when (failure is Win32Exception or InvalidDataException)
                    {
                        rows.Clear();
                    }
                }
            }
            return rows.TryGetValue(name, out var row) && (row.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == 0 &&
                (root.Listed is null || row.Identity is null || row.Identity == root.Listed) ? row : null;
        }

        private static TransferItem.Kept KeptBy(Placement placement, Folders folders, string source, TransferEntry entry) => placement switch
        {
            Placement.Current current => new(source, AlreadyCurrent: true) { IsOwn = current.IsOwn },
            Placement.Skip skip => new(source, AlreadyCurrent: false)
            {
                Existing = skip.Kept is { } kept ? new(Path.Join(folders.Target.Parent.Path, kept.Name), new(entry.Size, entry.Modified),
                    new(kept.Size, kept.Modified), skip.IsSameDate) : null
            },
            _ => throw new InvalidOperationException("The placement keeps no file.")
        };

        private void HandOver(HandedFile file)
        {
            var (folders, crew) = (file.Folders, dispatch.Crew!);
            var isLarge = crew.Numbers.IsLarge(file.Size);
            var takesSource = dispatch.Action == TransferAction.Move && file.Parent is not null;
            if (takesSource)
                file.Parent!.SkipOnRestart(file.Name);
            if (_settling)
            {
                // The package that is being settled stands before everything else, and so do the files that it leaves.
                var again = isLarge ? null : _again.Find(static package => package.Lane == CopyLane.Small);
                if (again is null)
                    _again.Add(again = NewPackage());
                Add(again);
                if (takesSource)
                    file.Parent!.RemovesWhileListing = true;
                return;
            }

            var package = isLarge ? null : folders.Package;
            if (package is null)
            {
                _open.Add(package = NewPackage());
                if (!isLarge)
                    folders.Package = package;
            }
            Add(package);
            if (!isLarge && package.Files.Count < PackageFiles && package.Bytes < PackageBytes)
                return;
            if (!isLarge)
                folders.Package = null;
            if (!takesSource)
                GiveOut(package);
            else if (_open.Count(held => held.Folders == folders) > MostHeldPackages)
            {
                file.Parent!.RemovesWhileListing = true;
                GiveOut(folders);
            }
            folders.Listing?.ReadAhead();

            Package NewPackage() => new(folders, CopyFiles) { Lane = isLarge ? CopyLane.Large : CopyLane.Small };

            void Add(Package to)
            {
                to.Files.Add(file);
                to.Bytes += file.Size;
            }
        }

        /// <summary>Gives the crew the packages that the walk still holds.</summary>
        /// <param name="of">The folder whose packages go; null for all.</param>
        private void GiveOut(Folders? of)
        {
            for (var index = 0; index < _open.Count;)
            {
                if (of is null || _open[index].Folders == of)
                    GiveOut(_open[index]);
                else
                    index++;
            }
        }

        private void GiveOut(Package package)
        {
            _open.Remove(package);
            if (package.Folders.Package == package)
                package.Folders.Package = null;
            _pending.AddLast(new Pending.Copies(package));
            dispatch.Crew!.Add(package);
        }

        /// <summary>Copies the files of a package. Runs on a thread of the crew.</summary>
        private void CopyFiles(Package package, CopyTurn turn)
        {
            var (work, locations) = (dispatch.Work, package.Locations);
            for (var index = 0; index < package.Files.Count; index++)
            {
                try
                {
                    // Each file enters the queue's work, so Pause releases the drives only once the copies are quiet.
                    var entering = EnterAsync(work, token);
                    if (!(entering.IsCompletedSuccessfully ? entering.Result : entering.AsTask().GetAwaiter().GetResult()))
                        return;
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    return;
                }
                try
                {
                    if (_full is not null || Reach is { IsLost: true })
                        return;
                    using var watching = dispatch.Stall?.Begin(locations);
                    var file = package.Files[index]!;
                    CopyFile(file, turn);
                    if (file.Result is TransferItem.Edit { Outcome: EntryEditOutcome.Applied })
                        turn.Copied(file.Size);
                    else
                        turn.Passed();
                    if (TrySettle(file))
                        package.Files[index] = null;
                    else if (file.Result is TransferItem.Edit { Outcome: EntryEditOutcome.Applied })
                        file.Capture!.Close();
                    else if (file.Capture is { } capture)
                    {
                        if (Volatile.Read(ref _openFiles) >= MostOpenFiles && file.Replacement is null &&
                            file.Result is TransferItem.Edit { Leftover: null } refused && !IsHeld(refused))
                        {
                            capture.Close();
                            file.Capture = null;
                            // Nothing was written, so the walk can open the file again to decide about the one that has its name.
                            if (MayBeCollision(refused, file.Folders.Target, file.TargetName))
                                (file.Result, file.IsForWalk, file.IsRefusedName) = (null, true, true);
                            else
                                (file.WasTried, file.IsClosedEarly) = (false, true);
                            continue;
                        }
                        file.IsLeftOpen = true;
                        Interlocked.Increment(ref _openFiles);
                    }
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    return;
                }
                finally
                {
                    Leave(work);
                }
            }
        }

        private void CopyFile(HandedFile file, CopyTurn turn)
        {
            var folders = file.Folders;
            try
            {
                if (file.Capture is null && !Open(file))
                {
                    if (file.Result is { } refused)
                        Reach?.Loses(refused);
                    return;
                }
                if (file.IsNameTaken)
                {
                    file.Result = new TransferItem.Edit(file.SourcePath, new EntryEditOutcome.NameInUse(file.Target.Path));
                    file.WasTried = true;
                    ReadExisting(file);
                    return;
                }
                file.Progress = dispatch.Stall?.BeginCopy(file.Name);
                try
                {
                    file.Result = FilesFor(file.Progress, file.Size, turn).Apply(file.Source, file.Target, file.Replacement);
                }
                finally
                {
                    file.Progress?.End();
                }
                file.WasTried = true;
                // The copies behind this one must not each try a full disk or a lost drive while this result waits its turn.
                NoteFull(file.Result);
                Reach?.Loses(file.Result);
                if (file.Replacement is null && MayBeCollision(file.Result, folders.Target, file.TargetName))
                    ReadExisting(file);
            }
            catch (Win32Exception failure)
            {
                file.Result = new TransferItem.Edit(file.SourcePath,
                    new EntryEditOutcome.Refused(Path.Join(folders.TargetPath, file.TargetName), failure.NativeErrorCode));
            }
        }

        /// <summary>Opens a source that the walk only listed.</summary>
        /// <returns>False when nothing is to be copied here: <see cref="HandedFile.Result"/> says why, or the walk places it.</returns>
        private bool Open(HandedFile file)
        {
            var folders = file.Folders;
            var preparation = CaptureRename(folders.Source, file.Name, token);
            if (preparation is RenamePreparation.Failed failed)
                return Refuse(failed.Outcome);
            var capture = ((RenamePreparation.Ready)preparation).Rename;
            file.Capture = capture;
            if (capture.Identity.Volume != folders.SourceParent.Volume)
                return Refuse(new EntryEditOutcome.DifferentVolume(file.SourcePath));
            if (file.Selected is { Listed: { } listed } && capture.Identity.FileId != listed.FileId)
                return Refuse(new EntryEditOutcome.SourceChanged(file.SourcePath));

            file.HasMetadata = outputs is not null || dispatch.Action == TransferAction.Move;
            var entry = default(TransferEntry);
            var error = file.HasMetadata ? capture.ReadTransferEntry(out entry, out var tag) : capture.Captured.ReadTag(out tag);
            if (error != 0)
                return Refuse(new EntryEditOutcome.Refused(file.SourcePath, error));
            if (tag.IsDirectory)
                return Refuse(new EntryEditOutcome.SourceChanged(file.SourcePath));
            file.Entry = file.HasMetadata ? entry : TransferEntry.From(new FolderEntry(file.Name, tag.Attributes, Size: null, Modified: null), tag);
            file.Tag = tag;
            file.IsForWalk = !FileTransfer.IsOrdinaryFile(tag) || continues && FragmentOf(folders, capture) is not null;
            return !file.IsForWalk;

            bool Refuse(EntryEditOutcome outcome)
            {
                file.Result = new TransferItem.Edit(file.SourcePath, outcome);
                return false;
            }
        }

        /// <summary>Reads both files where the name is in use, so the walk decides without waiting for the drive.</summary>
        private void ReadExisting(HandedFile file)
        {
            if (!file.HasMetadata)
            {
                if (file.Capture!.ReadTransferEntry(out var entry, out var tag) != 0)
                    return;
                (file.Entry, file.Tag, file.HasMetadata) = (entry, tag, true);
            }
            try
            {
                file.Existing = file.Folders.Read(file.TargetName);
            }
            catch (Win32Exception)
            {
                // The walk reads the entry again and reports what refuses it.
            }
        }

        /// <summary>Counts a copied file at once when the walk has nothing left to do for it.</summary>
        private bool TrySettle(HandedFile file)
        {
            if (file.Result is not TransferItem.Edit { Outcome: EntryEditOutcome.Applied } || outputs is not null || Unfinished is not null ||
                file.Parent is null && dispatch.ReportSelectedRoots)
                return false;
            Count(new(Completed: 1), file.Entry.Size, file.Progress);
            if (dispatch.Action == TransferAction.Move)
                file.Parent?.RecordRemoval();
            else
                Reach?.NoteCopied(file.Folders.Source.Path, file.Name);
            file.Capture!.Close();
            return true;
        }

        /// <summary>Records what the crew did with a package, and places the files whose name was in use.</summary>
        /// <param name="stopping">Records only files that were finished; the others leave their folder incomplete.</param>
        private void Finish(Package package, bool stopping)
        {
            // Without this, the files behind a defect would keep their handles.
            var failure = package.Done.Exception?.InnerException;
            foreach (var file in package.Files)
            {
                try
                {
                    if (file is not null)
                        Finish(file, stopping || failure is not null);
                }
                catch (Exception error) when (failure is null)
                {
                    failure = error;
                }
            }
            for (var index = _again.Count - 1; index >= 0; index--)
            {
                _pending.AddFirst(new Pending.Copies(_again[index]));
                dispatch.Crew!.Add(_again[index]);
            }
            _again.Clear();
            if (failure is not null && !stopping)
                ExceptionDispatchInfo.Throw(failure);
        }

        private void Finish(HandedFile file, bool stopping)
        {
            var (folders, capture, progress) = (file.Folders, file.Capture, file.Progress);
            var names = folders.Names!;
            var placed = false;
            var retained = false;
            if (file.IsLeftOpen)
            {
                file.IsLeftOpen = false;
                Interlocked.Decrement(ref _openFiles);
            }
            try
            {
                if (file.IsForWalk && !stopping && !EndsEarly)
                {
                    Release();
                    folders.SourceNames?.Remove(file.Name);
                    retained = true;
                    if (capture is null)
                        Place(folders, file.Name, file.Parent, file.Selected, listed: null, file.Size, file.IsRefusedName);
                    else
                        Place(folders, capture, file.Parent, file.Selected, file.Tag.Attributes, file.Size);
                    return;
                }
                if (file.Result is not { } done)
                {
                    // The file did not get its turn. A file in a folder is part of the selected folder, which is listed for it.
                    if (!stopping && dispatch.ReportSelectedRoots && _full is { } full)
                    {
                        var top = file.Parent;
                        while (top?.Parent is { } above)
                            top = above;
                        NoteUnreached(top?.Source.Path ?? file.SourcePath, full, top is null ? file.Size : null);
                    }
                    return;
                }
                if (!file.WasTried)
                {
                    Release();
                    // A Move that goes on has nothing left to do for a selected file that an earlier run moved.
                    if (!(continues && file.Selected is not null && dispatch.Action == TransferAction.Move &&
                        done is TransferItem.Edit { Outcome: EntryEditOutcome.SourceChanged }) || capture is not null || file.IsClosedEarly)
                        RecordSettled(done, file.Parent, file.Size, progress);
                    progress = null;
                    return;
                }
                var item = CompleteCopy(folders, file.Source, file.Target, file.Replacement, done);
                if (file.Replacement is null && MayBeCollision(item, folders.Target, file.TargetName))
                {
                    if (stopping)
                        return;
                    Release();
                    Func<string, TransferEntry?>? read = file.Existing is { } existing
                        ? name => name == file.TargetName ? existing : folders.Read(name) : null;
                    try
                    {
                        retained = PlaceExisting(folders, capture!, file.Parent, file.TargetName, takesNumber: false, file.Entry, file.Tag,
                            file.HasMetadata, read);
                    }
                    catch (Win32Exception failure)
                    {
                        RecordRefusal(folders, file.SourcePath, file.TargetName, failure, file.Parent);
                    }
                    return;
                }
                placed = true;
                if (!stopping && SetAside(item, folders, capture!, file.Tag, file.Parent, file.Placement, file.Replacement))
                {
                    progress?.Withdraw();
                    progress = null;
                    return;
                }
                RecordOutput(item, capture!.Identity, file.Tag, file.Entry);
                RecordSettled(item, file.Parent, file.Entry.Size, progress);
                progress = null;
            }
            finally
            {
                // A copy that is not recorded still settles the bytes it made ready.
                if (progress is not null)
                    Count(default, 0, progress);
                if (!placed)
                {
                    if (file.Claim is { } claim)
                        names.ReleaseClaim(claim);
                    file.Parent?.Retain(file.SourcePath, skipOnRestart: false);
                }
                if (!retained)
                    capture?.Close();
            }

            void Release()
            {
                placed = true;
                if (file.Claim is { } claim)
                    names.ReleaseClaim(claim);
            }
        }

        private void RecordOutput(TransferItem item, EntryIdentity identity, EntryTag tag, TransferEntry entry)
        {
            if (outputs is not null && item is (TransferItem.Edit { Outcome: EntryEditOutcome.Applied } or
                TransferItem.Kept { AlreadyCurrent: true }))
                outputs.Record(item.Source, identity, tag, entry.Size, entry.Modified);
        }

        private TransferItem CreateNumberedEntry(Folders folders, TransferFileSource source, EntryTag tag, Placement.Numbered placement,
            bool isSelected)
        {
            var names = folders.Names!;
            return names.PlaceNumbered(source.Entry, placement, folders.Read, next =>
            {
                // Another selected entry can want the numbered name.
                if (isSelected)
                    TakeName(Path.Join(folders.TargetPath, next.Name), source.Path);
                return Create(folders, source, tag, new(folders.Target.Parent, next.Name) { Numbered = new(names, next) });
            });
        }

        private TransferItem? CreateNumberedFolder(Folders folders, TransferFileSource source, Placement.Numbered placement) =>
            folders.Names!.PlaceNumbered(source.Entry, placement, folders.Read,
                next => StartFolder(folders, source.Capture, source.Entry.Name, next));

        private TransferItem Create(Folders folders, TransferFileSource source, EntryTag tag, TransferFileDestination target)
        {
            if (dispatch.Action == TransferAction.Move && folders.Target.Identity.Volume == source.Capture.Identity.Volume)
            {
                var outcome = recoveryRecord?.BeforeChange(token) ?? source.Capture.Apply(target.Name, token, folders.Target);
                if (outcome is EntryEditOutcome.Applied)
                    target.Numbered?.Record(source.Capture.Identity);
                return new TransferItem.Edit(source.Path, outcome);
            }
            if (FileTransfer.IsOrdinaryFile(tag))
            {
                return Copy(folders, source, target);
            }
            return source.Entry.Link is not null ? CopyLink(source, target)
                : new TransferItem.Edit(source.Path, new EntryEditOutcome.UnsupportedEntry(source.Path));
        }

        private TransferItem CopyLink(TransferFileSource source, TransferFileDestination target, FileReplacement? replacement = null) =>
            recoveryRecord?.BeforeChange(token) is { } failure ? new TransferItem.Edit(source.Path, failure)
                : FilesFor(file: null).ApplyLink(source, target, replacement);

        private TransferItem Replace(Folders folders, TransferFileSource source, EntryTag tag, FileReplacement replacement)
        {
            var target = new TransferFileDestination(folders.Target.Parent, replacement.Observed.Name);
            if (!FileTransfer.IsFileOrLink(tag) || !replacement.CanReplace(source.Capture.Identity))
                return new TransferItem.Conflict(source.Path, target.Path, TransferConflict.Replacement);

            if (dispatch.Action == TransferAction.Move && folders.Target.Identity.Volume == source.Capture.Identity.Volume)
            {
                var move = folders.Target with
                {
                    RemoveExisting = pinned => source.Verify(pinned) ?? replacement.Remove(target, source.Capture.Identity, _delete, token)
                };
                var outcome = recoveryRecord?.BeforeChange(token) ?? source.Capture.Apply(target.Name, token, move);
                if (outcome is EntryEditOutcome.Applied && replacement is { ReportFolder: { } folderId, Observed.Identity: { } before })
                    RecordReplacement(new(folderId, target.Name), new(before, source.Capture.Identity));
                return new TransferItem.Edit(source.Path, outcome);
            }
            return source.Entry.Link is not null ? CopyLink(source, target, replacement) : Copy(folders, source, target, replacement);
        }

        private TransferItem Copy(Folders folders, TransferFileSource source, TransferFileDestination target,
            FileReplacement? replacement = null)
        {
            if (recoveryRecord?.BeforeChange(token) is { } failure)
                return new TransferItem.Edit(source.Path, failure);
            var file = BeginCopy(source.Entry.Name);
            folders.Listing?.ReadAhead();
            return CompleteCopy(folders, source, target, replacement, FilesFor(file, source.Entry.Size).Apply(source, target, replacement));
        }

        /// <summary>Begins a copy on the walk's thread; the next recorded outcome settles it.</summary>
        private TransferStallWatch.CopyFile? BeginCopy(string name)
        {
            // An attempt that found its name in use is followed by another attempt before any outcome.
            WithdrawCopy();
            return _copied = dispatch.Stall?.BeginCopy(name);
        }

        /// <summary>Forgets the file that the walk began last, because no outcome settles it.</summary>
        private void WithdrawCopy()
        {
            _copied?.Withdraw();
            _copied = null;
        }

        private TransferItem CompleteCopy(Folders folders, TransferFileSource source, TransferFileDestination target,
            FileReplacement? replacement, TransferItem copied)
        {
            if (copied is not TransferItem.InterruptedOutput partial)
                return copied;

            var outcome = recoveryRecord?.SaveFragment(new(folders.Target.SourceParent, source.Entry.Name, source.Capture.Identity),
                new(folders.Target.Identity, target.Name, partial.Identity)) ?? partial.Failure ?? new EntryEditOutcome.Interrupted(target.Path);
            return new TransferItem.Edit(source.Path, replacement is not null && partial.Failure is null
                ? new EntryEditOutcome.ReplacementIncomplete(target.Path, outcome) : outcome) { Leftover = partial.Identity };
        }

        private CopyActivity ActivityFor(TransferStallWatch.CopyFile? file) => new(token, file?.Transferred, dispatch.Stall?.Progressed,
            closing, Verifies && file is not null ? file.ReportVerified : null, Rest);

        /// <summary>Lets the operation pause in the middle of a large file.</summary>
        private void Rest()
        {
            if (dispatch.Work is not { } work || work.Queue.RestAsync(work.Turn, token) is not { IsCompleted: false } resting)
                return;
            resting.AsTask().GetAwaiter().GetResult();
            dispatch.Stall?.Resume();
        }

        /// <param name="size">The size of the file to copy, which decides how Windows copies it.</param>
        /// <param name="turn">The turn of the crew's thread; null on the walk's thread.</param>
        private FileTransfer FilesFor(TransferStallWatch.CopyFile? file, long? size = null, CopyTurn? turn = null) =>
            new(dispatch.Action, _delete, ActivityFor(file), continues)
        {
            Plan = PlanFor(size.GetValueOrDefault(), turn),
            RecordReplacement = dispatch.ReportSelectedRoots ? RecordReplacement : null,
            Verifies = Verifies
        };

        /// <returns>The output that an earlier run left unfinished for the entry; null when its record names none.</returns>
        private OperationRecovery.FragmentEntry? FragmentOf(Folders folders, PreparedRename capture) =>
            recoveryRecord?.Intent is OperationRecovery.Saved.Transfer { Fragments: { } fragments } &&
            fragments.TryGetValue(new(folders.Target.SourceParent, capture.Name, capture.Identity), out var fragment) ? fragment : null;

        private TransferItem? ResumeFragment(Folders folders, TransferFileSource source, OperationRecovery.FragmentEntry fragment)
        {
            var target = new TransferFileDestination(folders.Target.Parent, fragment.Name);
            if (fragment.Parent != folders.Target.Identity)
                return new TransferItem.Edit(source.Path, new EntryEditOutcome.DestinationChanged(target.Path));
            var names = folders.Names!;
            if (names.TryClaim(fragment.Name, source.Entry.Kind) is not { } claim)
                return new TransferItem.Conflict(source.Path, target.Path, TransferConflict.AmbiguousName);

            var file = BeginCopy(source.Entry.Name);
            folders.Listing?.ReadAhead();
            // A Sync's plan reads a cut-off file it cannot resume and replaces it, as it does without a fragment. After a lost
            // drive the file is copied again.
            var result = FilesFor(file, source.Entry.Size).ResumeFragment(source, target, fragment.Identity, folders.IgnoresCase,
                decidesElsewhere: folders.Sync is not null || Lost is not null);
            if (result is null)
            {
                names.ReleaseClaim(claim);
                // The next attempt may run on a worker, so this attempt settles now instead of with the next outcome.
                WithdrawCopy();
                return null;
            }
            return CompleteCopy(folders, source, target, replacement: null, result);
        }

        private CopyPlan PlanFor(long size, CopyTurn? turn)
        {
            var plan = dispatch.Crew?.Numbers.PlanFor(size) ?? default;
            return turn is null ? plan : plan with
            {
                Flush = flush =>
                {
                    var error = turn.Flush(size, flush);
                    dispatch.Stall?.Progressed();
                    return error;
                }
            };
        }

        // The crew's threads report here too.
        private void RecordReplacement(TransferReport.ReplacedName name, TransferReport.Replacement replacement)
        {
            lock (_replacementGate)
            {
                var replacements = _replacements ??= [];
                if (!replacements.TryAdd(name, replacement))
                    replacements[name] = null;
            }
        }

        private bool MayBeCollision(TransferItem attempt, MoveTarget target, string name) => attempt is TransferItem.Edit edit &&
            (edit.Outcome is EntryEditOutcome.NameInUse or EntryEditOutcome.CopyFailed { HResult: unchecked((int)0x80070005) } ||
             dispatch.Action == TransferAction.Move && target.SourceParent.Volume == target.Identity.Volume &&
             edit.Outcome is EntryEditOutcome.Refused { WindowsError: 5 } refused && refused.Path == Path.Join(target.Parent.Path, name));

        private TransferItem? StartFolder(Folders folders, PreparedRename capture, string sourceName, Placement placement) =>
            EnterFolder(folders, capture, sourceName, placement, PlacedName(placement), takesNumber: false);

        private static string PlacedName(Placement placement) =>
            placement is Placement.Create create ? create.Name : ((Placement.Merge)placement).Name;

        /// <summary>Enters a source folder and creates or opens its destination folder by <paramref name="placement"/>.</summary>
        /// <param name="placement">Null: the destination folder waits, and the names table decides it when its first
        /// entry arrives.</param>
        private TransferItem? EnterFolder(Folders folders, PreparedRename capture, string sourceName, Placement? placement,
            string name, bool takesNumber)
        {
            token.ThrowIfCancellationRequested();
            var sourcePath = Path.Join(folders.Source.Path, sourceName);
            var source = capture.Captured;
            var error = source.ReadTag(out var sourceTag);
            if (error != 0)
                return new TransferItem.Edit(sourcePath, new EntryEditOutcome.Refused(sourcePath, error));
            if (!sourceTag.IsDirectory || sourceTag.IsNameSurrogate)
                return new TransferItem.Edit(sourcePath, new EntryEditOutcome.SourceChanged(sourcePath));

            var sourceFolder = new EditParent(sourcePath, source);
            var root = _folders.TryPeek(out var containing) ? containing.Root : capture.Identity;
            MoveTarget? target = null;
            if (placement is not null)
            {
                var failure = OpenFolderTarget(folders, sourceFolder, capture.Identity, root, isSelected: containing is null,
                    placement, out var opened);
                // The destination was listed some time ago, and the folder can be gone since.
                if (placement is Placement.Merge &&
                    failure is TransferItem.Edit { Outcome: EntryEditOutcome.Refused { WindowsError: 2 or 3 } })
                {
                    placement = new Placement.Create(name);
                    failure = OpenFolderTarget(folders, sourceFolder, capture.Identity, root, isSelected: containing is null,
                        placement, out opened);
                }
                if (failure is not null)
                    return failure;
                target = opened;
            }

            var keepsExisting = KeepsExisting(folders, containing, sourcePath, name);
            var listing = source.OpenDirectoryView(folders.Source.Handle, sourceName, sourceTag, new(DirectoryAccess));
            if (listing is EntryOpen.Failed unavailable)
            {
                target?.Parent.Handle.Dispose();
                return new TransferItem.Edit(sourcePath, new EntryEditOutcome.Refused(sourcePath, unavailable.WindowsError));
            }
            var nestedSource = new EditParent(sourcePath, ((EntryOpen.Opened)listing).Entry);
            var nested = target is { } created
                ? new Folders(nestedSource, created, token, folders.ReadAhead)
                {
                    SourceVolume = folders.SourceVolume,
                    Hints = Hints?.Start(sourcePath),
                    ListsTarget = placement is Placement.Merge,
                    KeepsExisting = keepsExisting,
                    Sync = folders.Sync?.Enter(sourceName, created: placement is Placement.Create, folders.IgnoresCase)
                }
                : new Folders(nestedSource, Path.Join(folders.TargetPath, name), capture.Identity, folders.TargetVolume,
                    new MissingTarget.Child(folders, sourceName, name, capture, sourceFolder, root, IsSelected: containing is null,
                        takesNumber), token, folders.ReadAhead)
                {
                    SourceVolume = folders.SourceVolume,
                    KeepsExisting = keepsExisting,
                    Hints = Hints?.Start(sourcePath)
                };
            var sourceEntry = new DeferredSource(sourcePath, folders.Source.Path, folders.SourceParent, capture.Identity);
            outputs?.Record(sourcePath, capture.Identity, sourceTag, size: null, modified: null);
            if (placement is Placement.Numbered numbered)
                folders.Names?.RecordNumbered(numbered, target!.Value.Identity);
            _folders.Push(new FolderTransfer(nested, capture, root, sourceEntry, containing));
            return null;
        }

        /// <summary>Creates or opens the destination folder that <paramref name="placement"/> names in the destination of
        /// <paramref name="folders"/>.</summary>
        private TransferItem? OpenFolderTarget(Folders folders, EditParent sourceFolder, EntryIdentity sourceIdentity,
            EntryIdentity root, bool isSelected, Placement placement, out MoveTarget target)
        {
            target = default;
            var name = PlacedName(placement);
            var sourcePath = sourceFolder.Path;
            var destinationPath = Path.Join(folders.Target.Parent.Path, name);
            // A nested folder's destination parent passed the check when the walk entered it.
            if (placement is Placement.Create && isSelected && dispatch.ReportSelectedRoots &&
                CheckFolderDestination(sourceFolder, folders.Target.Parent) is { } inside)
                return new TransferItem.Edit(sourcePath, inside);

            var parent = folders.Target.Parent.Handle;
            if (placement is Placement.Create && recoveryRecord?.BeforeChange(token) is { } recoveryFailure)
                return new TransferItem.Edit(sourcePath, recoveryFailure);
            FileAttributes attributes = 0;
            DateTimeOffset? modified = null;
            // A Move changes the source folder's date as it empties the folder, so the date is read first.
            if (placement is Placement.Create && sourceFolder.Handle.ReadAttributes(out var kept, out var date) == 0)
                (attributes, modified) = (kept, date);
            var canList = placement is Placement.Merge;
            var opened = canList ? parent.OpenChild(name, DirectoryAccess, new(IgnoreCase: folders.IgnoresCase))
                : parent.CreateChildDirectory(name, folders.IgnoresCase, writeThrough: dispatch.Action == TransferAction.Move, attributes);
            // A folder that may not be listed can still take files.
            if (canList && opened is EntryOpen.Failed { WindowsError: 5 })
                (canList, opened) = (false, parent.OpenChild(name, EntryAccess.Traverse, new(IgnoreCase: folders.IgnoresCase)));
            if (opened is EntryOpen.Failed unavailableTarget)
                return new TransferItem.Edit(sourcePath, placement is Placement.Numbered && IsNameInUse(unavailableTarget.WindowsError)
                    ? new EntryEditOutcome.NameInUse(destinationPath)
                    : new EntryEditOutcome.Refused(destinationPath, unavailableTarget.WindowsError));
            var destination = ((EntryOpen.Opened)opened).Entry;
            try
            {
                var error = destination.ReadTag(out var tag);
                if (error != 0)
                    return new TransferItem.Edit(sourcePath, new EntryEditOutcome.Refused(destinationPath, error));
                if (!tag.IsDirectory || tag.IsNameSurrogate)
                    return new TransferItem.Conflict(sourcePath, destinationPath, TransferConflict.DifferentKind);
                if (OpenTarget(destination, tag, folders, name, sourceFolder, sourceIdentity, root, isSelected, out target) is { } failure)
                    return new TransferItem.Edit(sourcePath, failure);
            }
            finally
            {
                if (target.Parent.Handle != destination)
                    destination.Dispose();
            }
            target = target with { SourceModified = modified, CanList = canList && target.Parent.Handle == destination };
            if (isSelected && placement is Placement.Numbered)
            {
                SelectedNames.NoteNumberedFolder(sourcePath, name);
                recoveryRecord?.SaveName(new(sourcePath, destinationPath, IsNumberedFolder: true));
            }
            return null;
        }

        /// <returns>Null for a folder whose destination was never created: the filter left it out, as it left out
        /// everything inside it. A folder whose destination could not be entered gives its own result, or null when the
        /// folder above reports it.</returns>
        private TransferItem? Finish(FolderTransfer folder)
        {
            if (folder.Folders.HasFailed)
                return folder.Folders.Failure;
            if (!folder.Folders.HasTarget && !folder.Keep)
            {
                // Move keeps the source folder, so its parent stays too.
                if (dispatch.Action == TransferAction.Move)
                    folder.Parent?.HoldLeftOut(folder.Source.Path);
                Count(new(LeftOut: 1), bytes: null, copied: null);
                PublishAsked(folder.Source.Path);
                return null;
            }
            // Each entry written into the folder changed its date. The folder is whole without it, so a refusal is no failure.
            if (folder.Folders.HasTarget && folder.Folders.Target is { SourceModified: { } modified } target)
                target.Parent.Handle.ReopenAndWriteLastWriteTime(modified);
            if (dispatch.Action == TransferAction.Copy || folder.Keep || folder.HoldsLeftOut)
                return folder.Report(completed: !folder.Keep);

            folder.CloseSourceView();
            return RemoveFolder(folder.Capture.Captured, folder.Source.Path, folder.Folders.Target.Parent.Path);
        }

        /// <summary>Gives a created folder its source folder's date, as <see cref="Finish"/> does, once its last entry is written.</summary>
        private static void KeepDate(DeferredFolder folder)
        {
            if (folder.Created is not { } created || OpenParent(folder.Destination) is not EditParentOpen.Opened { Parent.Handle: var handle })
                return;
            using (handle)
            {
                if (handle.ReadIdentity(out var identity) == 0 && identity == created.Identity)
                    handle.ReopenAndWriteLastWriteTime(created.SourceModified);
            }
        }

        private TransferItem RemoveDeferredFolder(DeferredFolder folder)
        {
            var source = folder.Entry;
            var opened = ReopenSourceParent(source);
            if (opened is EditParentOpen.Failed unavailable)
                return new TransferItem.Edit(source.Path, unavailable.Outcome);
            using var parent = ((EditParentOpen.Opened)opened).Parent.Handle;

            var child = parent.OpenChild(Path.GetFileName(source.Path), EntryAccess.Inspect);
            if (child is EntryOpen.Failed failure)
                return new TransferItem.Edit(source.Path, new EntryEditOutcome.Refused(source.Path, failure.WindowsError));
            using var entry = ((EntryOpen.Opened)child).Entry;
            var error = entry.ReadIdentity(out var identity);
            if (error != 0)
                return new TransferItem.Edit(source.Path, new EntryEditOutcome.Refused(source.Path, error));
            if (identity != source.Identity)
                return new TransferItem.Edit(source.Path, new EntryEditOutcome.SourceChanged(source.Path));
            return RemoveFolder(entry, source.Path, folder.Destination);
        }

        private static EditParentOpen ReopenSourceParent(DeferredSource source)
        {
            var opened = OpenParent(source.Parent);
            if (opened is not EditParentOpen.Opened ready)
                return opened;
            var error = ready.Parent.Handle.ReadIdentity(out var identity);
            if (error == 0 && identity == source.ParentId)
                return ready;
            ready.Parent.Handle.Dispose();
            return new EditParentOpen.Failed(error == 0 ? new EntryEditOutcome.SourceChanged(source.Path)
                : new EntryEditOutcome.Refused(source.Parent, error));
        }

        private TransferItem RemoveFolder(EntryHandle entry, string source, string destination)
        {
            var error = entry.ReadTag(out var tag);
            if (error != 0)
                return new TransferItem.Edit(source, new EntryEditOutcome.Refused(source, error));
            if (!tag.IsDirectory || tag.IsNameSurrogate)
                return new TransferItem.Edit(source, new EntryEditOutcome.SourceChanged(source));

            if (recoveryRecord?.BeforeChange(token) is { } recoveryFailure)
                return new TransferItem.Edit(source, recoveryFailure);
            return _delete.RemoveOpened(entry, tag.Attributes, token, EntryDelete.OpenedRemoval.PreserveAttributes) switch
            {
                DeleteOutcome.Accepted => new TransferItem.Folder(source, destination, Completed: true, SourceRemoved: true),
                DeleteOutcome.Failed failure => new TransferItem.Edit(source, new EntryEditOutcome.Refused(source, failure.WindowsError)),
                _ => new TransferItem.Edit(source, new EntryEditOutcome.SourceChanged(source))
            };
        }

        private void Record(TransferItem item, FolderTransfer? folder, long? bytes = null)
        {
            var copied = _copied;
            _copied = null;
            if (_pending.Count != 0 && !_settling)
            {
                _pending.AddLast(new Pending.Outcome(item, folder, bytes, copied));
                // The folder can be listed again before the outcome settles.
                if (dispatch.Action == TransferAction.Move)
                    folder?.SkipOnRestart(item.Source);
            }
            else
                RecordSettled(item, folder, bytes, copied);
        }

        /// <param name="isRoot">Whether the item is a selected entry; null when <paramref name="folder"/> tells.</param>
        private void RecordSettled(TransferItem item, FolderTransfer? folder, long? bytes, TransferStallWatch.CopyFile? copied,
            bool? isRoot = null)
        {
            // A file that the drive took with it is not a failed one. It stays in its folder for the next run.
            if (Reach?.Loses(item) == true)
            {
                if (item is TransferItem.Copied { Output: not null } unremoved)
                    Reach.Copies[item.Source] = unremoved;
                if (copied is not null)
                    Count(default, 0, copied);
                folder?.Retain(item.Source, skipOnRestart: false);
                return;
            }
            item = KeepLeftover(item);
            var reportRoot = dispatch.ReportSelectedRoots && (isRoot ?? folder is null);
            if (reportRoot)
                _details.Add(item);

            // A folder that ended with the run can hold files that nothing was recorded for.
            if (!item.HasFailed && item is not (TransferItem.InterruptedOutput or TransferItem.Kept { Existing: not null }) &&
                (item is not TransferItem.Folder { Completed: false } || !EndsEarly && !token.IsCancellationRequested))
                PublishAsked(item.Source);
            var moving = dispatch.Action == TransferAction.Move;
            switch (item)
            {
                case TransferItem.Folder { Completed: true, SourceRemoved: false } when moving:
                    Count(new(Completed: 1), bytes, copied);
                    folder?.HoldLeftOut(item.Source);
                    return;
                case TransferItem.Edit { Outcome: EntryEditOutcome.Applied }:
                case TransferItem.Folder { Completed: true }:
                    Count(new(Completed: 1), bytes, copied);
                    if (moving)
                        folder?.RecordRemoval();
                    else
                        Reach?.NoteCopied(folder: null, item.Source);
                    return;
                case TransferItem.Kept { AlreadyCurrent: true, IsOwn: var isOwn }:
                    Count(isOwn && !moving ? new(Completed: 1) : new(AlreadyCurrent: 1), bytes, copied);
                    if (moving)
                        folder?.Retain(item.Source, skipOnRestart: true);
                    return;
                case TransferItem.Kept:
                case TransferItem.Edit { Outcome: EntryEditOutcome.Unchanged }:
                    Count(new(Skipped: 1), bytes, copied);
                    NoteLeft(item, bytes);
                    break;
                default:
                    NoteFull(item);
                    if (!reportRoot)
                        _details.Add(item);
                    // Another try of the folder does what the full disk kept from it.
                    if (reportRoot && _full is { } full && item is TransferItem.Folder { Completed: false })
                        NoteUnreached(item.Source, full, size: null);
                    else
                        NoteLeft(item, bytes);
                    if (copied is not null)
                        Count(default, 0, copied);
                    break;
            }

            folder?.Retain(item.Source, skipOnRestart: moving);
        }

        /// <summary>Lists an item that the person can still do something about.</summary>
        private void NoteLeft(TransferItem item, long? size)
        {
            if (TransferFailure.From(item, size) is { } failure)
                dispatch.Progress.Update(failure, static (progress, found) => progress with { FoundFailures = progress.Failures.Add(found) });
        }

        private void NoteUnreached(string source, EntryEditOutcome full, long? size)
        {
            if (!_unreachedPaths.Add(source))
                return;
            NoteLeft(new TransferItem.Edit(source, full), size);
        }

        /// <summary>Puts the results in the order of the selection, because the crew's files settle after what the walk does itself.</summary>
        private void OrderDetails()
        {
            if (!dispatch.ReportSelectedRoots || _selection is not { } selection || _details.Count < 2)
                return;
            var places = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var source in selection.Sources)
            {
                var entries = ((TransferSource.Selection)source.Request).Entries;
                for (var index = 0; index < entries.Length; index++)
                    places.TryAdd(Path.Join(source.Parent.Path, entries[index].Name), source.FirstIndex + index);
            }
            TransferItem[] ordered = [.. _details.OrderBy(item => PlaceOf(item.Source))];
            _details.Clear();
            _details.AddRange(ordered);

            // An entry below a selected folder stands with the folder.
            int PlaceOf(string? path)
            {
                for (; path is not null; path = Path.GetDirectoryName(path))
                {
                    if (places.TryGetValue(path, out var place))
                        return place;
                }
                return int.MaxValue;
            }
        }

        /// <summary>Lists the selected entries that the full disk kept the walk from.</summary>
        private void NoteUnplaced(EntryEditOutcome full)
        {
            if (_selection is not { } selection)
                return;
            foreach (var source in selection.Sources)
            {
                var entries = ((TransferSource.Selection)source.Request).Entries;
                for (var index = Math.Max(0, selection.Unplaced - source.FirstIndex); index < entries.Length; index++)
                {
                    var entry = entries[index];
                    if (Filter?.Includes(entry.Name, entry.IsDirectory) != false)
                        NoteUnreached(Path.Join(source.Parent.Path, entry.Name), full, entry.Size);
                }
            }
        }

        /// <summary>A retry can fail before it replaces the <see cref="TransferItem.Leftover"/> of the run before it, and the
        /// next retry must still know that file.</summary>
        private TransferItem KeepLeftover(TransferItem item) => item is { HasFailed: true, Leftover: null } && Unfinished is { } unfinished &&
            unfinished.Leftovers.TryGetValue(item.Source, out var leftover) ? item with { Leftover = leftover } : item;

        /// <summary>Tells that the run is finished with an entry, when the entry is one that a retry asked for.</summary>
        private void PublishAsked(string source)
        {
            if (Unfinished?.Entries.Named(source) is { } asked)
                PublishHandled(asked);
        }

        private void PublishHandled(string source) => dispatch.Progress.Update(source,
            static (progress, handled) => progress with { HandledEntries = progress.Handled.Add(handled) });

        /// <summary>Counts an entry the copy filter left out. Move keeps its source folder for it.</summary>
        /// <remarks>A file's size settles, so the amount reaches the estimate; a folder's size is not read.</remarks>
        private void LeaveOut(FolderEntry entry, FolderTransfer? folder)
        {
            if (dispatch.Action == TransferAction.Move)
                folder?.HoldLeftOut(entry.Name);
            Count(new(LeftOut: 1), entry.IsDirectory ? null : entry.Size, copied: null);
        }

        /// <summary>Counts an outcome and moves its copy's ready bytes from in flight to settled, in one update.</summary>
        private void Count(TransferCounts counts, long? bytes, TransferStallWatch.CopyFile? copied)
        {
            var ready = copied?.Progress.BytesReady ?? 0;
            var known = bytes is { } size && size >= 0 ? (ulong)size : copied?.Progress.TotalBytes ?? 0;
            var settling = Math.Max(known, ready);
            // The read-back finishes with the rest of the settled bytes, so its amount ends equal to BytesSettled.
            var verified = Verifies ? settling - Math.Min(settling, copied?.Progress.BytesVerified ?? 0) : 0;
            dispatch.Progress.Update(new Settled(counts, settling, ready, copied?.Progress.BytesTaken ?? 0, verified, copied), static (progress, change) =>
            {
                var settled = progress with
                {
                    Counts = progress.Counts.Add(change.Counts),
                    BytesSettled = progress.BytesSettled + Math.Min(ulong.MaxValue - progress.BytesSettled, change.Bytes),
                    BytesInFlight = progress.BytesInFlight - Math.Min(progress.BytesInFlight, change.Ready),
                    BytesTaken = progress.BytesTaken - Math.Min(progress.BytesTaken, change.Taken),
                    BytesVerified = progress.BytesVerified + Math.Min(ulong.MaxValue - progress.BytesVerified, change.Verified)
                };
                return change.Copied is not null && ReferenceEquals(progress.CurrentCopy, change.Copied)
                    ? settled with { CurrentCopy = null, CurrentFile = null } : settled;
            });
        }

        private readonly record struct Settled(TransferCounts Counts, ulong Bytes, ulong Ready, ulong Taken, ulong Verified,
            TransferStallWatch.CopyFile? Copied);

        private abstract record Pending
        {
            private Pending() { }

            internal sealed record Outcome(TransferItem Item, FolderTransfer? Folder, long? Bytes,
                TransferStallWatch.CopyFile? Copied) : Pending;
            /// <param name="Failure">The folder's own failure; null computes its result once its copies are recorded.</param>
            internal sealed record FolderEnd(FolderTransfer Folder, TransferItem? Failure) : Pending;
            internal sealed record Copies(Package Package) : Pending;
        }
        private sealed record Shortage(EntryEditOutcome.DestinationFull Outcome, bool FromSameVolume);
        private sealed class SelectedRoots(Folders[] roots, ImmutableArray<SourcePart> sources, string? destinationName)
        {
            internal Folders[] Roots { get; } = roots;
            internal ImmutableArray<SourcePart> Sources { get; } = sources;
            internal string? DestinationName { get; } = destinationName;
            /// <summary>The place of the first entry in the selection that the walk has not placed.</summary>
            internal int Unplaced { get; set; }
        }

        /// <summary>A file that the walk passed and places later, when its folders are no longer open.</summary>
        private abstract record WaitingFile(DeferredSource Source, string DestinationParent, EntryIdentity DestinationParentId,
            DeferredFolder? Folder, FileReplacement? Replacement, DestinationNames Names);

        private sealed record DeferredFile(TransferItem.Conflict Conflict, DeferredSource Source, string DestinationParent,
            EntryIdentity DestinationParentId, string RequestedName, TransferEntry Entry, EntryTag Tag, DeferredFolder? Folder,
            FileReplacement? Replacement, DestinationNames Names)
            : WaitingFile(Source, DestinationParent, DestinationParentId, Folder, Replacement, Names);

        /// <param name="Refusal">The result to report when the file stays held.</param>
        private sealed record HeldFile(TransferItem Refusal, Placement Placement, DeferredSource Source, string DestinationParent,
            EntryIdentity DestinationParentId, DeferredFolder? Folder, FileReplacement? Replacement, DestinationNames Names)
            : WaitingFile(Source, DestinationParent, DestinationParentId, Folder, Replacement, Names);
    }

    private readonly record struct DeferredSource(string Path, string Parent, EntryIdentity ParentId, EntryIdentity Identity);

    private sealed class DeferredFolder(DeferredSource entry, string destination)
    {
        internal DeferredSource Entry { get; } = entry;
        internal string Source => Entry.Path;
        internal string Destination { get; } = destination;
        internal DeferredFolder? Parent { get; set; }
        internal int Waiting { get; set; }
        internal bool Keep { get; set; }
        internal bool HoldsLeftOut { get; set; }
        /// <summary>The destination folder and its source folder's date when the transfer created it; otherwise null.</summary>
        internal (EntryIdentity Identity, DateTimeOffset SourceModified)? Created { get; init; }

        internal TransferItem.Folder Report(bool completed) => new(Source, Destination, completed, SourceRemoved: false);
    }

    /// <summary>A file that the walk gives to the crew. The thread that copies it fills in the rest, and the walk settles it.</summary>
    /// <param name="size">The size as the listing gives it.</param>
    private sealed class HandedFile(Folders folders, FolderTransfer? parent, string name, string targetName, long size)
    {
        internal Folders Folders { get; } = folders;
        internal FolderTransfer? Parent { get; } = parent;
        internal string Name { get; } = name;
        internal string TargetName { get; } = targetName;
        internal long Size { get; } = size;
        /// <summary>The destination folder's listing has the name, so the crew only reads both files for the walk.</summary>
        internal bool IsNameTaken { get; init; }
        internal NameClaim? Claim { get; init; }
        internal SelectedRoot? Selected { get; init; }
        /// <summary>The file at the destination that gives way; null for a new name.</summary>
        internal FileReplacement? Replacement { get; init; }
        internal Placement Placement { get => field ??= new Placement.Create(TargetName); init; }

        /// <summary>The source, opened by the walk or by the thread that copies the file.</summary>
        internal PreparedRename? Capture { get; set; }
        internal TransferEntry Entry { get; set; }
        internal EntryTag Tag { get; set; }
        /// <summary>Whether <see cref="Entry"/> has the size and date that the open file gives.</summary>
        internal bool HasMetadata { get; set; }
        /// <summary>The file that has the name at the destination, read by the crew; null when it was not read.</summary>
        internal TransferEntry? Existing { get; set; }
        internal TransferStallWatch.CopyFile? Progress { get; set; }
        /// <summary>Null when the file did not get its turn, or when the walk must place it.</summary>
        internal TransferItem? Result { get; set; }
        /// <summary>Whether the copy was tried, so <see cref="Result"/> is what the copy gave.</summary>
        internal bool WasTried { get; set; }
        /// <summary>The source was there and refused; only the number of open files closed it.</summary>
        internal bool IsClosedEarly { get; set; }
        /// <summary>The entry is not a plain file any more, or an earlier run left a part of it.</summary>
        internal bool IsForWalk { get; set; }
        /// <summary>The copy found its name taken, and its source was closed because too many were open.</summary>
        internal bool IsRefusedName { get; set; }
        internal bool IsLeftOpen { get; set; }

        internal string SourcePath => Path.Join(Folders.Source.Path, Name);
        internal TransferFileSource Source => new(Folders.Source, Capture!, Entry);
        internal TransferFileDestination Target => new(Folders.Target.Parent, TargetName);
    }

    /// <summary>Files of one folder that one thread of the crew copies one after the other.</summary>
    private sealed class Package(Folders folders, Action<Package, CopyTurn> copy) : CopyWork
    {
        internal Folders Folders { get; } = folders;
        /// <summary>A file is null once the crew has settled it.</summary>
        internal List<HandedFile?> Files { get; } = [];
        internal TransferLocations Locations => new(Folders.Source.Path, Folders.Target.Parent.Path);

        protected override void Run(CopyTurn turn) => copy(this, turn);
    }

    private readonly record struct SelectedRoot(int Index, FileIdentity? Listed, EntryIdentity? Captured, string? DestinationName);

    private sealed class FolderTransfer(Folders folders, PreparedRename capture, EntryIdentity root, DeferredSource source,
        FolderTransfer? parent) : IDisposable
    {
        private EntryHandle? _sourceView = folders.Source.Handle;
        private readonly DirectoryScan _scan = folders.OpenListing();
        private HashSet<string>? _retained;
        private volatile bool _removedChild;
        private bool _hasNewEntry;

        internal Folders Folders { get; } = folders;
        internal PreparedRename Capture { get; } = capture;
        internal EntryIdentity Root { get; } = root;
        internal DeferredSource Source { get; } = source;
        internal FolderTransfer? Parent { get; } = parent;
        internal DeferredFolder? Deferred { get; set; }
        internal bool Keep { get; private set; }

        /// <summary>True when a Move keeps this source folder for entries the copy filter left out.</summary>
        internal bool HoldsLeftOut { get; private set; }

        internal async ValueTask<FolderEntry?> NextAsync(CancellationToken token)
        {
            while (true)
            {
                if (await _scan.MoveNextAsync(token).ConfigureAwait(false))
                {
                    var entry = _scan.Current;
                    if (_retained?.Contains(entry.Name) == true)
                        continue;
                    _hasNewEntry = true;
                    return entry;
                }

                if (!_removedChild || RemovesWhileListing)
                    return null;
                // While copies go on removing files, each further listing could be cut the same way.
                if (!_hasNewEntry)
                {
                    RemovesWhileListing = true;
                    return null;
                }
                ListAgain();
            }
        }

        /// <summary>Starts the listing again, because a directory cursor can skip siblings after a child is removed.</summary>
        internal void ListAgain()
        {
            RemovesWhileListing = false;
            _removedChild = false;
            _hasNewEntry = false;
            _scan.Restart();
        }

        /// <summary>The crew removes sources before the folder is listed to its end.</summary>
        internal bool RemovesWhileListing { get; set; }

        /// <remarks>Any thread.</remarks>
        internal void RecordRemoval() => _removedChild = true;

        internal void Retain(string source, bool skipOnRestart)
        {
            Keep = true;
            if (skipOnRestart)
                SkipOnRestart(source);
        }

        internal void SkipOnRestart(string source) => (_retained ??= new(StringComparer.Ordinal)).Add(Path.GetFileName(source));

        internal void HoldLeftOut(string source)
        {
            HoldsLeftOut = true;
            SkipOnRestart(source);
        }

        internal TransferItem.Folder Report(bool completed, bool sourceRemoved = false) =>
            new(Folders.Source.Path, Folders.TargetPath, completed, sourceRemoved);

        /// <summary>Gives back the listing's memory, because an ended folder can wait long for its last file.</summary>
        internal void EndListing() => _scan.Dispose();

        internal void CloseSourceView()
        {
            _sourceView?.Dispose();
            _sourceView = null;
        }

        public void Dispose()
        {
            if (Folders.HasTarget)
                Folders.Target.Parent.Handle.Dispose();
            _scan.Dispose();
            CloseSourceView();
            Capture.Close();
        }
    }
}
