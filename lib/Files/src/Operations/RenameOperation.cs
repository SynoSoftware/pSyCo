using System.Collections.Immutable;
using System.Globalization;
using System.Runtime.Versioning;
using static Syno.Files.EntryEdits;

namespace Syno.Files;

public readonly record struct RenameProgress(int Done, int Total);

/// <summary>What a batch did with one captured row.</summary>
public abstract record RenameOutcome
{
    private RenameOutcome() { }

    /// <summary>The entry's new path, relative to the row's folder in the names before the batch.</summary>
    public sealed record Renamed(string RelativePath) : RenameOutcome;
    public sealed record Unchanged : RenameOutcome;
    public sealed record NotStarted : RenameOutcome;
    /// <summary>The capture holds this entry in an earlier row.</summary>
    public sealed record Duplicate : RenameOutcome;

    /// <remarks>
    /// <see cref="RelativePath"/> is set when the entry did not keep its old name: a cycle gave it a number,
    /// or it is still at its temporary name.
    /// </remarks>
    public sealed record Failed(EntryEditOutcome Outcome) : RenameOutcome
    {
        public string? RelativePath { get; init; }
    }
}

/// <summary>The outcomes in row order, and the renames that Undo reverses.</summary>
public sealed record RenameReport(ImmutableArray<RenameOutcome> Outcomes, bool Stopped)
{
    internal ImmutableArray<RenameMove> Moves { get; init; } = [];
    public bool CanUndo => !Moves.IsEmpty;

    /// <summary>Each rename the batch made on the disk, temporary names included, in the order it made them, so a list
    /// of entries can follow each entry to the name it has now. Each path is the entry's real path at that moment.</summary>
    public IEnumerable<RenamedPath> Renames => Moves.Select(static move => new RenamedPath(move.From, move.To, move.IsDirectory));
    /// <summary>An entry still has a temporary name, so the recovery record stays.</summary>
    public bool HoldsTemporary { get; init; }
    public EntryEditOutcome? RecoveryFailure { get; init; }
}

/// <summary>One rename on the disk: the entry's path before and after it.</summary>
public readonly record struct RenamedPath(string From, string To, bool IsDirectory);

internal enum RenameMoveKind : byte { Direct, ToTemporary, FromTemporary }

internal readonly record struct RenameMove(int Row, string From, string To, EntryIdentity Identity, bool IsDirectory,
    RenameMoveKind Kind);

/// <summary>Renames the captured rows in the order that <see cref="RenameOrder"/> gives, and resolves interrupted batches.</summary>
[SupportedOSPlatform("windows")]
internal sealed class RenameOperation(OperationRecovery? recovery, CancellationToken closing)
{
    private const int AccessDenied = 5;
    private const int FileNotFound = 2;
    private const int PathNotFound = 3;
    private const int NameTries = 1_000;
    private const int MaxComponentLength = 255;
    private static readonly RenameOutcome Unchanged = new RenameOutcome.Unchanged();
    private static readonly RenameOutcome NotStarted = new RenameOutcome.NotStarted();
    private static readonly RenameOutcome Duplicate = new RenameOutcome.Duplicate();

    internal Operation<RenameProgress, RenameReport> Start(ImmutableArray<RenameRow> rows, ImmutableArray<RenameName> names,
        CancellationToken token)
    {
        if (rows.IsDefault || names.IsDefault || rows.Length != names.Length)
            throw new ArgumentException("Each captured row needs its preview name.", nameof(names));
        return new((operation, stop) => Task.Run(() =>
        {
            var (entries, outcomes) = Read(rows, names);
            ImmutableArray<RenameStep> steps;
            try
            {
                steps = RenameOrder.Build([.. entries.Select(static entry =>
                    new RenameTransition(entry.At, entry.Destination, entry.IsDirectory))], stop);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                return new RenameReport([.. outcomes], Stopped: true);
            }
            return new Run(recovery, entries, outcomes, numbers: true, operation).Execute(steps, stop);
        }), token, closing);
    }

    /// <summary>Reverses the renames of a finished batch, newest first. A name in use fails instead of numbering.</summary>
    internal Operation<RenameProgress, RenameReport> Undo(RenameReport report, CancellationToken token) =>
        new((operation, stop) => Task.Run(() =>
        {
            var rows = new Dictionary<int, int>();
            var entries = new List<Entry>();
            foreach (var move in report.Moves)
            {
                if (!rows.TryGetValue(move.Row, out var index))
                {
                    rows.Add(move.Row, index = entries.Count);
                    entries.Add(new(move.Row, Path.GetDirectoryName(move.From)!, move.From, move.From,
                        Path.GetFileName(move.From), move.IsDirectory) { Identity = move.Identity });
                }
                // Undo starts where the batch left the entry, and a failed cycle returns it there.
                entries[index] = entries[index] with { At = move.To, Origin = move.To };
            }

            var outcomes = Enumerable.Repeat(Unchanged, report.Outcomes.Length).ToArray();
            foreach (var entry in entries)
            {
                if (!string.Equals(entry.At, entry.Destination, StringComparison.Ordinal))
                    outcomes[entry.Row] = NotStarted;
            }
            var steps = ImmutableArray.CreateBuilder<RenameStep>(report.Moves.Length);
            for (var at = report.Moves.Length - 1; at >= 0; at--)
            {
                var move = report.Moves[at];
                var index = rows[move.Row];
                if (outcomes[move.Row] is RenameOutcome.NotStarted)
                    steps.Add(new(index, move.Kind == RenameMoveKind.FromTemporary ? RenameStepKind.Temporary : RenameStepKind.Final));
            }
            return new Run(recovery, [.. entries], outcomes, numbers: false, operation).Execute(steps.ToImmutable(), stop);
        }), token, closing);

    /// <summary>Moves each entry that an interrupted batch left at a temporary name to its new name.</summary>
    /// <remarks>The record holds only entries of cycles, and each one finishes once it starts, so Stop waits for them.</remarks>
    internal Operation<RenameProgress, RenameReport> Continue(InterruptedOperation interrupted, CancellationToken token)
    {
        if (interrupted.Kind != FileOperationKind.Rename)
            throw new ArgumentException("The interrupted operation is not a Multi-Rename.", nameof(interrupted));
        var store = recovery ?? throw new InvalidOperationException("This engine session has no recovery directory.");
        return new((operation, _) => Task.Run(() =>
        {
            if (store.Claim(interrupted.Id, FileOperationKind.Rename, CancellationToken.None, out var claimed) is { } failure)
                return new RenameReport([], Stopped: false) { RecoveryFailure = failure, HoldsTemporary = true };
            using var lease = claimed!;
            lease.ObserveRecord(operation.SetRecoveryRecord);
            return Resolve(lease, toNewNames: true, operation);
        }), token, closing);
    }

    /// <summary>Returns each entry that an interrupted batch left at a temporary name to its old name.</summary>
    /// <returns>True if no entry holds a temporary name, so the record is removed.</returns>
    internal static bool Restore(OperationRecovery.Lease lease) => !Resolve(lease, toNewNames: false, operation: null).HoldsTemporary;

    private static RenameReport Resolve(OperationRecovery.Lease lease, bool toNewNames,
        Operation<RenameProgress, RenameReport>? operation)
    {
        var staged = ((OperationRecovery.Saved.Rename)lease.Intent).Staged;
        var entries = new Entry[staged.Length];
        var outcomes = new RenameOutcome[staged.Length];
        var steps = ImmutableArray.CreateBuilder<RenameStep>(staged.Length);
        for (var index = 0; index < staged.Length; index++)
        {
            var saved = staged[index];
            var folder = Path.GetDirectoryName(saved.Origin)!;
            var destination = toNewNames ? saved.Destination : saved.Origin;
            entries[index] = new(index, folder, saved.Origin, destination, Path.GetFileName(destination), saved.IsDirectory)
            {
                At = Path.Join(folder, saved.Temporary),
                Identity = saved.Identity,
                IsTemporary = true,
                Numbers = saved.Numbers || !toNewNames,
                RecordKey = saved.Row
            };
            outcomes[index] = NotStarted;
            steps.Add(new(index, RenameStepKind.Final));
        }
        var run = new Run(null, entries, outcomes, numbers: true, operation, lease);
        return lease.Finish(run.Execute(steps.ToImmutable(), CancellationToken.None) with { Moves = [] });
    }

    private static (Entry[] Entries, RenameOutcome[] Outcomes) Read(ImmutableArray<RenameRow> rows, ImmutableArray<RenameName> names)
    {
        var entries = new List<Entry>();
        var outcomes = new RenameOutcome[rows.Length];
        for (var index = 0; index < rows.Length; index++)
        {
            var row = rows[index];
            var (relative, requested) = names[index] switch
            {
                RenameName.Changed changed => (changed.RelativePath, changed.RelativePath),
                RenameName.Numbered numbered => (numbered.RelativePath, numbered.RequestedPath),
                _ => (null, null)
            };
            if (relative is null)
            {
                outcomes[index] = Unchanged;
                continue;
            }
            if (NormalizeParent(row.Parent) is not { } folder)
            {
                outcomes[index] = new RenameOutcome.Failed(new EntryEditOutcome.InvalidParent(row.Parent));
                continue;
            }
            if (!WindowsPath.IsLeaf(row.Entry.Name) || Destination(folder, relative) is not { } destination)
            {
                outcomes[index] = new RenameOutcome.Failed(new EntryEditOutcome.InvalidName(relative));
                continue;
            }
            entries.Add(new(index, folder, Path.Join(folder, row.Entry.Name), destination, Path.GetFileName(requested!),
                row.Entry.IsDirectory) { Listed = row.Entry.Identity });
            outcomes[index] = NotStarted;
        }
        return ([.. entries], outcomes);
    }

    private static string? Destination(string folder, string relative)
    {
        try
        {
            var path = Path.GetFullPath(Path.Join(folder, relative));
            return WindowsPath.IsLeaf(Path.GetFileName(path)) ? path : null;
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    /// <summary>One entry of a run.</summary>
    /// <param name="Row">The row whose outcome the entry sets.</param>
    /// <param name="Folder">The row's folder before the batch. Result paths are relative to it.</param>
    /// <param name="Origin">Where a failed cycle returns the entry.</param>
    private record struct Entry(int Row, string Folder, string Origin, string Destination, string NumberBase, bool IsDirectory)
    {
        public string At { get; set; } = Origin;
        public FileIdentity? Listed { get; init; }
        public EntryIdentity? Identity { get; set; }
        public bool IsTemporary { get; set; }
        public bool Failed { get; set; }
        /// <summary>Overrides the run's numbering for an entry that a recovery record saved.</summary>
        public bool? Numbers { get; init; }
        /// <summary>Names the entry in the recovery record. A batch uses its row.</summary>
        public int RecordKey { get; init; } = Row;
    }

    /// <param name="record">The record of an interrupted batch. Without one, the run writes its own before its first temporary name.</param>
    private sealed class Run(OperationRecovery? store, Entry[] entries, RenameOutcome[] outcomes, bool numbers,
        Operation<RenameProgress, RenameReport>? operation, OperationRecovery.Lease? record = null)
    {
        private readonly ImmutableArray<RenameMove>.Builder _moves = ImmutableArray.CreateBuilder<RenameMove>();
        private readonly Folders _folders = new();
        // Entries at a temporary name, and those of them that keep it because a step failed.
        private int _temporary = entries.Count(static entry => entry.IsTemporary);
        private readonly List<(string At, string Destination)> _kept = [];
        private EntryEditOutcome? _recoveryFailure;
        private bool _ownsRecord;

        private OperationRecovery.Lease? _record = record;

        /// <param name="stop">
        /// Takes effect between two steps once no entry holds a temporary name, except entries that keep it after a failure.
        /// </param>
        internal RenameReport Execute(ImmutableArray<RenameStep> steps, CancellationToken stop)
        {
            operation?.Update(entries.Length, static (progress, count) => progress with { Total = count });
            var stopped = false;
            try
            {
                foreach (var step in steps)
                {
                    if (_temporary == _kept.Count && stop.IsCancellationRequested)
                    {
                        stopped = true;
                        break;
                    }
                    ref var entry = ref entries[step.Row];
                    // The record names a kept entry by the paths before the batch, so the folders on them stay.
                    if (entry.IsDirectory && !entry.Failed && step.Kind is not (RenameStepKind.DuplicateSource or RenameStepKind.InsideSource) &&
                        FindKept(entry.At) is { } kept)
                    {
                        Fail(ref entry, new EntryEditOutcome.Interrupted(kept));
                        continue;
                    }
                    switch (step.Kind)
                    {
                        case RenameStepKind.DuplicateSource:
                            Finish(ref entry, Duplicate);
                            break;
                        case RenameStepKind.InsideSource:
                            Finish(ref entry, new RenameOutcome.Failed(new EntryEditOutcome.DestinationInsideSource(entry.Destination)));
                            break;
                        case RenameStepKind.Temporary:
                            Stage(ref entry);
                            break;
                        default:
                            if (!entry.Failed)
                                Place(ref entry);
                            break;
                    }
                }
            }
            catch when (_ownsRecord)
            {
                // The record stays on disk for recovery.
                _record!.Dispose();
                throw;
            }
            finally
            {
                _folders.Dispose();
            }
            var report = new RenameReport([.. outcomes], stopped)
            {
                Moves = _moves.ToImmutable(),
                HoldsTemporary = _temporary != 0,
                RecoveryFailure = _recoveryFailure
            };
            if (!_ownsRecord)
                return report;
            using (_record)
                return _record!.Finish(report);
        }

        private void Stage(ref Entry entry)
        {
            if (Capture(ref entry) is not { } captured)
                return;
            var (capture, folder) = captured;
            try
            {
                if (Prepare(folder) is { } unsaved)
                {
                    Fail(ref entry, unsaved);
                    return;
                }
                for (var number = 1; number <= NameTries; number++)
                {
                    var name = string.Create(CultureInfo.InvariantCulture, $"~syco-{number}");
                    if (Exists(folder.Parent.Handle, name))
                        continue;
                    if (_record?.SaveStaged(new(entry.RecordKey, entry.Identity!.Value, entry.At, name, entry.Destination,
                            entry.IsDirectory, entry.Numbers ?? numbers)) is { } failure)
                    {
                        Fail(ref entry, failure);
                        return;
                    }
                    var outcome = capture.Apply(name, CancellationToken.None);
                    if (outcome is EntryEditOutcome.NameInUse)
                        continue;
                    if (outcome is not EntryEditOutcome.Applied { Path: var path })
                    {
                        Fail(ref entry, outcome);
                        return;
                    }
                    Moved(ref entry, path, RenameMoveKind.ToTemporary);
                    entry.IsTemporary = true;
                    _temporary++;
                    return;
                }
                Fail(ref entry, new EntryEditOutcome.NameInUse(Path.Join(folder.Path, "~syco-1")));
            }
            finally
            {
                capture.Close();
            }
        }

        /// <summary>Writes the record before the run's first temporary name.</summary>
        private EntryEditOutcome? Prepare(OpenFolder folder)
        {
            if (_record is not null || store is null)
                return null;
            var error = folder.ReadIdentity(out var identity);
            if (error != 0)
                return new EntryEditOutcome.Refused(folder.Path, error);
            if (OperationVolume.Read(folder.Parent.Handle) is not { } volume)
                return new EntryEditOutcome.UnresolvedPath(folder.Path);
            var lease = store.PrepareRename(new(new(folder.Path, identity), volume.Id));
            if (lease.BeforeChange(CancellationToken.None) is { } failure)
            {
                lease.Dispose();
                return failure;
            }
            if (operation is not null)
                lease.ObserveRecord(operation.SetRecoveryRecord);
            _record = lease;
            _ownsRecord = true;
            return null;
        }

        private void Place(ref Entry entry)
        {
            if (entry.IsTemporary && Holds(entry.At, entry.Identity!.Value) is not true and var atTemporary)
            {
                Locate(ref entry, atTemporary);
                return;
            }
            if (Capture(ref entry) is not { } captured)
                return;
            var (capture, folder) = captured;
            try
            {
                var outcome = MoveTo(capture, folder, entry.Destination, entry.NumberBase, entry.IsDirectory,
                    entry.Numbers ?? numbers);
                if (outcome is EntryEditOutcome.Applied { Path: var path })
                {
                    Moved(ref entry, path, entry.IsTemporary ? RenameMoveKind.FromTemporary : RenameMoveKind.Direct);
                    Settle(ref entry, new RenameOutcome.Renamed(Path.GetRelativePath(entry.Folder, path)));
                    return;
                }
                if (!entry.IsTemporary)
                {
                    Finish(ref entry, new RenameOutcome.Failed(outcome));
                    return;
                }

                // No entry keeps a temporary name: it takes its old name back, numbered when the cycle gave that name away.
                var back = MoveTo(capture, folder, entry.Origin, Path.GetFileName(entry.Origin), entry.IsDirectory, number: true);
                if (back is not EntryEditOutcome.Applied { Path: var kept })
                {
                    Fail(ref entry, outcome);
                    return;
                }
                Moved(ref entry, kept, RenameMoveKind.FromTemporary);
                Settle(ref entry, new RenameOutcome.Failed(outcome)
                {
                    RelativePath = string.Equals(kept, entry.Origin, StringComparison.Ordinal)
                        ? null : Path.GetRelativePath(entry.Folder, kept)
                });
            }
            finally
            {
                capture.Close();
            }
        }

        /// <summary>Settles a recorded entry that is not at its temporary name, or keeps it while that is unknown.</summary>
        /// <param name="atTemporary">False if the temporary name is free; null if it could not be read.</param>
        private void Locate(ref Entry entry, bool? atTemporary)
        {
            var identity = entry.Identity!.Value;
            var atDestination = Holds(entry.Destination, identity);
            if (atDestination == true)
            {
                Settle(ref entry, new RenameOutcome.Renamed(Path.GetRelativePath(entry.Folder, entry.Destination)));
                return;
            }
            var atOrigin = Holds(entry.Origin, identity);
            if (atOrigin == true)
                Settle(ref entry, Unchanged);
            else if (atTemporary is null || atDestination is null || atOrigin is null)
                Fail(ref entry, new EntryEditOutcome.UnresolvedPath(entry.At));
            else
                Settle(ref entry, new RenameOutcome.Failed(new EntryEditOutcome.SourceChanged(entry.At)));
        }

        private (PreparedRename Rename, OpenFolder Folder)? Capture(ref Entry entry)
        {
            if (_folders.OpenSource(Path.GetDirectoryName(entry.At)!, out var unavailable) is not { } folder)
            {
                Fail(ref entry, unavailable!);
                return null;
            }
            var prepared = CaptureRename(folder.Parent, Path.GetFileName(entry.At), CancellationToken.None);
            if (prepared is RenamePreparation.Failed failed)
            {
                Fail(ref entry, failed.Outcome);
                return null;
            }
            var capture = ((RenamePreparation.Ready)prepared).Rename;
            if (Verify(ref entry, capture, folder) is { } changed)
            {
                capture.Close();
                Fail(ref entry, changed);
                return null;
            }
            return (capture, folder);
        }

        private static EntryEditOutcome? Verify(ref Entry entry, PreparedRename capture, OpenFolder folder)
        {
            if (entry.Identity is { } known)
                return capture.Identity == known ? null : new EntryEditOutcome.SourceChanged(entry.At);
            if (entry.Listed is { } listed)
            {
                if (capture.Identity.FileId != listed.FileId)
                    return new EntryEditOutcome.SourceChanged(entry.At);
                if (folder.Volume is not { } volume)
                    return new EntryEditOutcome.UnresolvedPath(entry.At);
                if (volume != listed.Volume)
                    return new EntryEditOutcome.SourceChanged(entry.At);
            }
            entry.Identity = capture.Identity;
            return null;
        }

        /// <summary>Renames without replacement, numbering from <paramref name="numberBase"/> while the name is taken.</summary>
        private EntryEditOutcome MoveTo(PreparedRename capture, OpenFolder source, string destination, string numberBase,
            bool isDirectory, bool number)
        {
            var folderPath = Path.GetDirectoryName(destination)!;
            var target = source;
            MoveTarget? move = null;
            if (!string.Equals(folderPath, source.Path, StringComparison.Ordinal))
            {
                if (_folders.OpenDestination(folderPath, out var unavailable) is not { } opened)
                    return unavailable!;
                var error = source.ReadIdentity(out var sourceIdentity);
                if (error != 0)
                    return new EntryEditOutcome.Refused(source.Path, error);
                error = opened.ReadIdentity(out var targetIdentity);
                if (error != 0)
                    return new EntryEditOutcome.Refused(opened.Path, error);
                target = opened;
                move = new MoveTarget(opened.Parent, targetIdentity, sourceIdentity);
            }

            var outcome = Apply(Path.GetFileName(destination));
            if (!number)
                return outcome;
            var split = WindowsPath.ExtensionStart(numberBase, isDirectory);
            for (var next = 2; outcome is EntryEditOutcome.NameInUse && next <= NameTries; next++)
            {
                var name = WindowsPath.NumberedName(numberBase.AsSpan(0, split), numberBase.AsSpan(split), next);
                if (name.Length > MaxComponentLength)
                    break;
                outcome = Apply(name);
            }
            return outcome;

            EntryEditOutcome Apply(string name)
            {
                var result = capture.Apply(name, CancellationToken.None, move);
                // A hidden or read-only entry in the way can refuse as access denied.
                return result is EntryEditOutcome.Refused { WindowsError: AccessDenied } && Exists(target.Parent.Handle, name)
                    ? new EntryEditOutcome.NameInUse(Path.Join(target.Path, name)) : result;
            }
        }

        /// <returns>Whether the entry is at the path, or null if that could not be read.</returns>
        private bool? Holds(string path, EntryIdentity identity)
        {
            if (_folders.OpenSource(Path.GetDirectoryName(path)!, out var unavailable) is not { } folder)
                return unavailable is EntryEditOutcome.Refused { WindowsError: FileNotFound or PathNotFound } ? false : null;
            var opened = folder.Parent.Handle.OpenChild(Path.GetFileName(path), EntryAccess.Inspect);
            if (opened is EntryOpen.Failed { WindowsError: var error })
                return error is FileNotFound or PathNotFound ? false : null;
            using var entry = ((EntryOpen.Opened)opened).Entry;
            return entry.ReadIdentity(out var found) == 0 ? found == identity : null;
        }

        private static bool Exists(EntryHandle folder, string name)
        {
            if (folder.OpenChild(name, EntryAccess.Inspect) is not EntryOpen.Opened { Entry: var entry })
                return false;
            entry.Dispose();
            return true;
        }

        private void Moved(ref Entry entry, string path, RenameMoveKind kind)
        {
            _moves.Add(new(entry.Row, entry.At, path, entry.Identity!.Value, entry.IsDirectory, kind));
            entry.At = path;
            // A folder handle opened by path may now name another folder.
            if (entry.IsDirectory)
                _folders.Clear();
        }

        private string? FindKept(string folder)
        {
            foreach (var (at, destination) in _kept)
            {
                if (IsInside(folder, at) || IsInside(folder, destination))
                    return at;
            }
            return null;

            static bool IsInside(string folder, string path) => path.Length > folder.Length && path[folder.Length] == '\\' &&
                path.StartsWith(folder, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>Finishes an entry that could not be opened or moved. An entry at a temporary name keeps it.</summary>
        private void Fail(ref Entry entry, EntryEditOutcome outcome)
        {
            if (entry.IsTemporary)
                _kept.Add((entry.At, entry.Destination));
            entry.Failed = true;
            Finish(ref entry, new RenameOutcome.Failed(outcome)
            {
                RelativePath = entry.IsTemporary ? Path.GetRelativePath(entry.Folder, entry.At) : null
            });
        }

        /// <summary>Finishes an entry that no longer holds its temporary name.</summary>
        private void Settle(ref Entry entry, RenameOutcome outcome)
        {
            if (entry.IsTemporary)
            {
                entry.IsTemporary = false;
                _temporary--;
                if (_record?.SaveSettled(entry.RecordKey) is { } failure)
                    _recoveryFailure ??= failure;
            }
            Finish(ref entry, outcome);
        }

        private void Finish(ref Entry entry, RenameOutcome outcome)
        {
            outcomes[entry.Row] = outcome;
            operation?.Update(1, static (progress, count) => progress with { Done = progress.Done + count });
        }
    }

    /// <summary>Keeps the last source folder and the last destination folder open, as consecutive rows usually share them.</summary>
    /// <remarks>Each role has its own handle, so opening a destination never closes the source of the same step.</remarks>
    private sealed class Folders : IDisposable
    {
        private OpenFolder? _source;
        private OpenFolder? _destination;

        internal OpenFolder? OpenSource(string path, out EntryEditOutcome? failure) =>
            Open(ref _source, path, create: false, out failure);

        /// <summary>Opens the folder, creating the missing folders of its path.</summary>
        internal OpenFolder? OpenDestination(string path, out EntryEditOutcome? failure) =>
            Open(ref _destination, path, create: true, out failure);

        private static OpenFolder? Open(ref OpenFolder? slot, string path, bool create, out EntryEditOutcome? failure)
        {
            failure = null;
            if (slot is not null && string.Equals(slot.Key, path, StringComparison.Ordinal))
                return slot;
            var opened = create ? OpenOrCreate(path) : OpenParent(path);
            if (opened is EditParentOpen.Failed unavailable)
            {
                failure = unavailable.Outcome;
                return null;
            }
            slot?.Dispose();
            return slot = new OpenFolder(path, ((EditParentOpen.Opened)opened).Parent);
        }

        private static EditParentOpen OpenOrCreate(string path)
        {
            var opened = OpenParent(path);
            if (opened is not EditParentOpen.Failed { Outcome: EntryEditOutcome.Refused { WindowsError: FileNotFound or PathNotFound } } ||
                Path.GetDirectoryName(path) is not { } above)
                return opened;
            var parent = OpenOrCreate(above);
            if (parent is EditParentOpen.Failed)
                return parent;
            using var handle = ((EditParentOpen.Opened)parent).Parent.Handle;
            var created = handle.CreateChildDirectory(Path.GetFileName(path), ignoreCase: true, writeThrough: false);
            if (created is EntryOpen.Opened { Entry: var folder })
                return new EditParentOpen.Opened(new EditParent(path, folder));
            var error = ((EntryOpen.Failed)created).WindowsError;
            return IsNameInUse(error) ? OpenParent(path) : new EditParentOpen.Failed(new EntryEditOutcome.Refused(path, error));
        }

        internal void Clear()
        {
            _source?.Dispose();
            _destination?.Dispose();
            _source = _destination = null;
        }

        public void Dispose() => Clear();
    }

    private sealed class OpenFolder(string key, EditParent parent) : IDisposable
    {
        private EntryIdentity? _identity;
        private Guid? _volume;
        private bool _hasVolume;

        internal string Key => key;
        internal EditParent Parent => parent;
        internal string Path => parent.Path;

        internal Guid? Volume
        {
            get
            {
                if (!_hasVolume)
                {
                    _volume = parent.Handle.ReadVolumeGuid();
                    _hasVolume = true;
                }
                return _volume;
            }
        }

        internal int ReadIdentity(out EntryIdentity identity)
        {
            if (_identity is { } known)
            {
                identity = known;
                return 0;
            }
            var error = parent.Handle.ReadIdentity(out identity);
            if (error == 0)
                _identity = identity;
            return error;
        }

        public void Dispose() => parent.Handle.Dispose();
    }
}
