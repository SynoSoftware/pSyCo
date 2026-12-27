using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Text.Json.Serialization;

namespace Syno.Files;

public enum ExistingFiles
{
    UpdateChanged,
    UpdateNewer,
    KeepBoth,
    Skip,
    Ask
}

internal enum TransferKind
{
    File,
    Folder,
    FileLink,
    FolderLink
}

internal readonly record struct TransferEntry(string Name, TransferKind Kind, long? Size, DateTimeOffset? Modified)
{
    [JsonInclude]
    internal EntryIdentity? Identity { get; init; }
    [JsonInclude]
    internal EntryTag? Tag { get; init; }
    /// <summary>When the file came to the folder; read only where a transfer goes on after a lost drive.</summary>
    [JsonInclude]
    internal DateTimeOffset? Arrived { get; init; }

    /// <summary>Where a link leads; null for another entry, and for a link that a folder listing gives.</summary>
    [JsonInclude]
    internal LinkTarget? Link { get; init; }

    internal static TransferEntry From(FolderEntry row, EntryTag tag) => new(row.Name, (tag.IsDirectory, tag.IsNameSurrogate) switch
    {
        (false, false) => TransferKind.File,
        (false, true) => TransferKind.FileLink,
        (true, true) => TransferKind.FolderLink,
        _ => TransferKind.Folder
    }, row.Size, row.Modified);
}

internal readonly record struct NameClaim(string Name, long Version);

internal enum WriteMatch { None, Unconfirmed, Identified }

internal abstract record Placement
{
    private Placement() { }

    internal record Create(string Name) : Placement;
    internal sealed record Numbered(string Name, int Number, long Version, string RequestedName) : Create(Name);
    internal sealed record Replace(TransferEntry Existing) : Placement
    {
        /// <summary>The existing file is what an earlier copy left, so nobody has to be asked about it.</summary>
        internal bool IsLeftover { get; init; }
    }
    /// <summary>A Sync reads both files: the existing one is current only when their bytes match.</summary>
    internal sealed record Compare(TransferEntry Existing) : Placement;
    internal sealed record Merge(string Name) : Placement;
    internal sealed record Current(TransferEntry? Existing = null) : Placement
    {
        internal string? Name => Existing?.Name;

        /// <summary>The file is the copy that this transfer made before its drive went away.</summary>
        internal bool IsOwn { get; init; }
    }
    /// <param name="Kept">The file that "replace older files" kept; null where the person chose to skip every existing file.</param>
    /// <param name="IsSameDate">The kept file is as old as the source and has another size; otherwise it is newer.</param>
    internal sealed record Skip(TransferEntry? Kept = null, bool IsSameDate = false) : Placement;
    internal sealed record TypeMismatch(string Name) : Placement;
}

/// <summary>Owns reservations for one physical destination folder for the lifetime of one operation.</summary>
internal sealed class DestinationNames(ExistingFiles policy, bool isCaseSensitive = false, bool reservesNames = true)
{
    private static readonly Placement Current = new Placement.Current();
    private static readonly Placement OwnCopy = new Placement.Current { IsOwn = true };
    private static readonly Placement Skip = new Placement.Skip();
    private readonly Lock _gate = new();
    private readonly Dictionary<string, Reservation> _names = new(
        isCaseSensitive ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase);
    private Dictionary<long, EntryIdentity>? _identified;
    private long _nextClaim;
    private long _writeVersion;

    internal bool IsCaseSensitive { get; } = isCaseSensitive;
    internal bool ReservesNames { get; } = reservesNames;

    /// <summary>Decides for a Sync which existing files are current; null keeps the plain size and date rule.</summary>
    internal SyncFolder? Sync { get; init; }

    /// <summary>Which existing file is a copy of the source already.</summary>
    internal FileMatch Match { get; init; }

    /// <summary>Whether the run replaces files that an earlier try left, which it knows only by their identity.</summary>
    internal bool ReplacesLeftovers { get; init; }

    /// <summary>For a run that goes on after a lost drive: when the transfer began, so a copy that came later is its own. Null for
    /// another run.</summary>
    internal DateTimeOffset? OwnSince { get; init; }
    internal bool CanReplace => ReplacesLeftovers || policy is ExistingFiles.UpdateChanged or ExistingFiles.UpdateNewer or ExistingFiles.Ask;

    internal long WriteVersion => Volatile.Read(ref _writeVersion);

    internal WriteMatch MatchWrite(string name, long version, FileIdentity? identity = null)
    {
        lock (_gate)
        {
            if (!_names.TryGetValue(name, out var claim) || claim.Version > version)
                return WriteMatch.None;
            if (identity is { } listed && _identified is not null && _identified.TryGetValue(claim.Version, out var output))
                return output.FileId == listed.FileId ? WriteMatch.Identified : WriteMatch.None;
            return claim.IsNumbered ? WriteMatch.Unconfirmed : WriteMatch.None;
        }
    }

    internal void TrackReplacement(TransferEntry entry)
    {
        lock (_gate)
        {
            if (entry.Identity is { } identity && _names.TryGetValue(entry.Name, out var claim) && !claim.IsNumbered)
            {
                (_identified ??= [])[claim.Version] = identity;
                Volatile.Write(ref _writeVersion, _nextClaim);
            }
        }
    }

    internal void FinishReplacement(TransferEntry entry, EntryIdentity? output)
    {
        lock (_gate)
        {
            if (entry.Identity is { } identity && _names.TryGetValue(entry.Name, out var claim) && !claim.IsNumbered &&
                _identified is { } identified && identified.TryGetValue(claim.Version, out var current) && current == identity)
            {
                if (output is { } verified)
                    identified[claim.Version] = verified;
                else
                    identified.Remove(claim.Version);
            }
        }
    }

    internal NameClaim? TryClaim(string name, TransferKind kind)
    {
        lock (_gate)
        {
            var claim = new NameClaim(name, ++_nextClaim);
            return _names.TryAdd(name, new Reservation(claim.Version, kind)) ? claim : null;
        }
    }

    internal bool IsReserved(string name)
    {
        lock (_gate)
            return _names.ContainsKey(name);
    }

    internal void ReleaseClaim(NameClaim claim)
    {
        lock (_gate)
        {
            if (_names.TryGetValue(claim.Name, out var reservation) && reservation.Version == claim.Version)
            {
                _names.Remove(claim.Name);
                _identified?.Remove(claim.Version);
            }
        }
    }

    /// <remarks>The caller supplies a validated leaf name.
    /// At placement it must claim a new name exclusively or recheck an existing entry without following links.</remarks>
    /// <param name="takesNumber">The entry is copied beside itself, or another selected entry has the name.</param>
    /// <param name="leftover">The <see cref="TransferItem.Leftover"/> of an earlier try, which this one replaces.</param>
    /// <param name="earlier">What this transfer did with the source before its drive went away. A copy of its own counts as done
    /// without a read, unless it can lack data; then it is made again.</param>
    /// <param name="keepsExisting">Whatever the policy says, the entry gets a number where it would replace a file.</param>
    internal Placement Reserve(TransferEntry source, string name, bool takesNumber = false,
        Func<string, TransferEntry?>? read = null, bool continues = false, EntryIdentity? leftover = null,
        EarlierCopy earlier = EarlierCopy.Settled, bool keepsExisting = false)
    {
        var rule = keepsExisting ? ExistingFiles.KeepBoth : policy;
        var observed = ReadUnreserved(name, read);
        lock (_gate)
        {
            if (_names.GetAlternateLookup<ReadOnlySpan<char>>().TryGetValue(name.AsSpan(), out var reservedName,
                    out var reservation))
            {
                if (reservation.Kind != source.Kind)
                    return new Placement.TypeMismatch(reservedName);
                if (!takesNumber && rule == ExistingFiles.Skip)
                    return Skip;
            }
            else if (observed is { } existing)
            {
                if (existing.Kind != source.Kind)
                    return new Placement.TypeMismatch(existing.Name);
                if (!takesNumber)
                {
                    if (existing.Kind == TransferKind.Folder)
                        return new Placement.Merge(existing.Name);
                    var isUnfinished = UnfinishedFile.IsUnfinished(source, existing);
                    // A Sync counts the files that its comparison listed otherwise, so it decides about an unfinished one itself.
                    if (leftover is not null && existing.Identity == leftover || isUnfinished && Sync is null)
                    {
                        if (ReservesNames)
                            _names.Add(name, new Reservation(++_nextClaim, source.Kind));
                        return new Placement.Replace(existing) { IsLeftover = true };
                    }
                    // Keep both gives a copy another name than the source's, so there only the date tells whose file this is.
                    if (OwnSince is not null && Sync is null && Match.MetadataMatches(source, existing) &&
                        (IsOwn(existing) || earlier == EarlierCopy.Unproven && rule != ExistingFiles.KeepBoth))
                    {
                        if (ReservesNames)
                            _names.Add(name, new Reservation(++_nextClaim, source.Kind));
                        return earlier == EarlierCopy.Settled ? OwnCopy : new Placement.Replace(existing) { IsLeftover = true };
                    }
                    if (rule == ExistingFiles.Skip)
                        return Skip;
                    // A Sync with a plan decides by its own saved rule, also when it continues.
                    if (continues && Sync is null && Match.MetadataMatches(source, existing))
                    {
                        if (ReservesNames)
                            _names.Add(name, new Reservation(++_nextClaim, source.Kind));
                        return new Placement.Current(existing);
                    }
                    if (rule != ExistingFiles.KeepBoth)
                        return Update(source, existing, earlier);
                }
            }
            else if (!takesNumber)
            {
                if (source.Kind != TransferKind.Folder)
                    Sync?.NoteNoDestination(source.Name, ignoreCase: !IsCaseSensitive);
                return Create(name, source.Kind);
            }
        }
        return FindNumber(source with { Name = name }, read, continues && (takesNumber || rule == ExistingFiles.KeepBoth), leftover: leftover,
            earlier: earlier);
    }

    /// <summary>Whether the existing file stays, by what the listings of the two folders say, so neither file is opened.</summary>
    internal bool StaysAsListed(TransferEntry source, TransferEntry existing)
    {
        if (Sync is { } sync)
            return sync.StaysAsListed(source, existing, ignoreCase: !IsCaseSensitive);
        if (UnfinishedFile.IsUnfinished(source, existing))
            return false;
        return policy switch
        {
            ExistingFiles.Skip => true,
            ExistingFiles.UpdateChanged => Match.MetadataMatches(source, existing),
            ExistingFiles.UpdateNewer => Match.MetadataMatches(source, existing) || KeepsNewer(source, existing, out _),
            _ => false
        };
    }

    private bool KeepsNewer(TransferEntry source, TransferEntry existing, out bool isSameDate)
    {
        isSameDate = Match.IsSameTime(source.Modified, existing.Modified);
        return isSameDate || source.Modified is null || existing.Modified is null || source.Modified <= existing.Modified;
    }

    private bool IsOwn(TransferEntry existing) => existing.Arrived >= OwnSince;

    private TransferEntry? ReadUnreserved(string name, Func<string, TransferEntry?>? read)
    {
        if (read is null)
            return null;
        lock (_gate)
        {
            if (_names.ContainsKey(name))
                return null;
        }
        return read(name);
    }

    private Placement Update(TransferEntry source, TransferEntry existing, EarlierCopy earlier)
    {
        if (ReservesNames)
            _names[existing.Name] = new Reservation(++_nextClaim, existing.Kind);
        // Two links that lead to the same place leave nothing to ask.
        if (source.Link is not null && MetadataMatches(source, existing))
            return Current;
        if (policy == ExistingFiles.Ask)
            return new Placement.Replace(existing);
        if (Sync is { } sync)
            return sync.Decide(source, existing, ignoreCase: !IsCaseSensitive) switch
            {
                not SyncVerdict.Replace when earlier != EarlierCopy.Settled => new Placement.Replace(existing) { IsLeftover = true },
                SyncVerdict.Current => IsOwn(existing) ? OwnCopy : Current,
                SyncVerdict.Replace => new Placement.Replace(existing) { IsLeftover = UnfinishedFile.IsUnfinished(source, existing) },
                _ => new Placement.Compare(existing)
            };
        // A metadata match can complete a Copy. A Move still keeps its source.
        if (Match.MetadataMatches(source, existing))
            return Current;
        if (policy == ExistingFiles.UpdateNewer && KeepsNewer(source, existing, out var isSameDate))
            return new Placement.Skip(existing, isSameDate);
        return new Placement.Replace(existing);
    }

    /// <summary>Sync's rule for an entry that is already current: both are files with the same known size and last write
    /// time, or links that lead to the same place.</summary>
    internal static bool MetadataMatches(TransferEntry source, TransferEntry existing) =>
        default(FileMatch).MetadataMatches(source, existing);

    private Placement.Create Create(string name, TransferKind kind)
    {
        if (ReservesNames)
            _names.Add(name, new Reservation(++_nextClaim, kind));
        return new Placement.Create(name);
    }

    internal Placement.Numbered Number(TransferEntry source, Func<string, TransferEntry?>? read) =>
        (Placement.Numbered)FindNumber(source, read, verifyExisting: false);

    /// <remarks>One retry handles a competing create while letting other entries proceed if the next name is taken too.</remarks>
    internal T PlaceNumbered<T>(TransferEntry source, Placement.Numbered first, Func<string, TransferEntry?> read,
        Func<Placement.Numbered, T> place) where T : TransferItem?
    {
        var result = Place(first);
        if (result is not TransferItem.Edit { Outcome: EntryEditOutcome.NameInUse })
            return result;

        var next = (Placement.Numbered)FindNumber(source with { Name = first.RequestedName }, read,
            verifyExisting: false, firstNumber: first.Number + 1);
        return Place(next);

        T Place(Placement.Numbered placement)
        {
            var placed = place(placement);
            if (placed is null or TransferItem.Edit { Outcome: EntryEditOutcome.Applied } or TransferItem.Copied)
                return placed;
            lock (_gate)
            {
                if (_names.TryGetValue(placement.Name, out var claim) && claim.Version == placement.Version &&
                    _identified?.ContainsKey(placement.Version) != true)
                    _names.Remove(placement.Name);
            }
            return placed;
        }
    }

    internal readonly record struct NumberedFile(DestinationNames Names, Placement.Numbered Placement)
    {
        internal void Record(EntryIdentity identity) => Names.RecordNumbered(Placement, identity);
    }

    internal void RecordNumbered(Placement.Numbered placement, EntryIdentity identity)
    {
        lock (_gate)
        {
            if (_names.TryGetValue(placement.Name, out var claim) && claim.IsNumbered && claim.Version == placement.Version)
                (_identified ??= [])[placement.Version] = identity;
        }
    }

    private Placement FindNumber(TransferEntry source, Func<string, TransferEntry?>? read, bool verifyExisting, int firstNumber = 2,
        EntryIdentity? leftover = null, EarlierCopy earlier = EarlierCopy.Settled)
    {
        var (name, kind, _, _) = source;
        var split = WindowsPath.ExtensionStart(name, kind is TransferKind.Folder or TransferKind.FolderLink);
        var stem = name.AsSpan(0, split);
        var extension = name.AsSpan(split);
        for (var number = firstNumber; ; number++)
        {
            var candidate = WindowsPath.NumberedName(stem, extension, number);
            if (ReadUnreserved(candidate, read) is { } observed)
            {
                if (leftover is not null && observed.Identity == leftover)
                {
                    lock (_gate)
                    {
                        if (_names.TryAdd(candidate, new Reservation(++_nextClaim, kind)))
                            return new Placement.Replace(observed) { IsLeftover = true };
                    }
                }
                if (verifyExisting && Match.MetadataMatches(source, observed))
                {
                    lock (_gate)
                    {
                        if (_names.TryAdd(candidate, new Reservation(++_nextClaim, kind)))
                            return !IsOwn(observed) ? new Placement.Current(observed)
                                : earlier == EarlierCopy.Settled ? OwnCopy : new Placement.Replace(observed) { IsLeftover = true };
                    }
                }
                continue;
            }
            lock (_gate)
            {
                if (_names.TryAdd(candidate, new Reservation(++_nextClaim, kind, IsNumbered: true)))
                {
                    Volatile.Write(ref _writeVersion, _nextClaim);
                    return new Placement.Numbered(candidate, number, _nextClaim, name);
                }
            }
        }
    }

    private readonly record struct Reservation(long Version, TransferKind Kind, bool IsNumbered = false);
}

/// <summary>Which selected entry of a Copy or Move has which path at the destination. All runs of one request share it: each
/// run has its own names tables, and the file that a later run finds can be the only copy of another selected entry.</summary>
/// <remarks>Of the entries with one name, the first one selected gets it, unless it failed before it was placed. A later run
/// expects that order, so the recovery record holds only the names that differ from it.</remarks>
/// <param name="source">The selection that the request started with.</param>
internal sealed class SelectedNames(TransferSource source)
{
    private readonly Lazy<Dictionary<string, FirstEntry>> _first = new(() => ReadFirst(source));
    // Only paths that another selected entry can want.
    private readonly ConcurrentDictionary<string, Holder> _taken = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, string> _numberedFolders = new(StringComparer.Ordinal);
    /// <summary>An earlier run placed entries, and its record does not say all of them. A path that nothing names then belongs to the
    /// first entry that wants it.</summary>
    internal bool IsContinued { get; private set; }

    // Set in a process that has only a part of the selection and tells the window the names that it gave.
    private ConcurrentDictionary<string, Holder>? _given;

    internal void NoteGiven() => _given = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The names given since <see cref="NoteGiven"/>, also the numbered ones, because an entry that only the window knows can
    /// want one.</summary>
    internal IEnumerable<OperationRecovery.SavedName> Given =>
        _given?.Values.Select(static holder => new OperationRecovery.SavedName(holder.Source, holder.Path, IsNumberedFolder: false)) ?? [];

    /// <returns>True when a later run would expect another entry at the path, so the recovery record needs the name.</returns>
    internal bool Take(string path, string source)
    {
        var isWanted = _first.Value.TryGetValue(Path.GetFileName(path), out var first);
        var isFirst = isWanted && first.Source == source;
        if (isFirst && !first.IsShared || !isWanted && _given is null)
            return false;
        var holder = new Holder(path, source);
        if (_given is { } given)
            given[path] = holder;
        if (!isWanted)
            return false;
        var isTaken = _taken.TryGetValue(path, out var known);
        if (isTaken && known == holder)
            return false;
        _taken[path] = holder;
        return isTaken || !isFirst;
    }

    internal void Release(string path, string source)
    {
        var holder = new KeyValuePair<string, Holder>(path, new(path, source));
        _taken.TryRemove(holder);
        _given?.TryRemove(holder);
    }

    /// <summary>Gives an entry the name that it wants before its run starts, so no other run gives the name away meanwhile.</summary>
    /// <returns>False when another entry has the name, or no other one wants it.</returns>
    internal bool Claim(string path, string source) => _first.Value.TryGetValue(Path.GetFileName(path), out var first) && first.IsShared &&
        FindHolder(path) is null && _taken.TryAdd(path, new(path, source));

    internal bool IsTakenByAnother(string path, string source, bool ignoreCase) =>
        FindHolder(path) is { } holder && holder.Source != source && (ignoreCase || holder.Path == path);

    /// <summary>Whether a file that is at the path can be the only copy of another selected entry, although this run did not put it
    /// there: a retry can have moved it, and only the session that ran it knew that.</summary>
    internal bool IsUncertain(string path) => IsContinued && IsWantedByMore(path);

    // An entry whose name was in use can have got a number, and with it the name that this one wants.
    private bool IsWantedByMore(string path) => _taken.ContainsKey(path) || Path.GetFileName(path) is var name &&
        _first.Value.TryGetValue(name, out var first) &&
        (first.IsShared || WindowsPath.WithoutNumber(name) is { } plain && _first.Value.ContainsKey(plain));

    private Holder? FindHolder(string path)
    {
        if (_taken.TryGetValue(path, out var holder))
            return holder;
        return IsContinued && _first.Value.TryGetValue(Path.GetFileName(path), out var first)
            ? new Holder(Path.Join(Path.GetDirectoryName(path), first.Name), first.Source) : null;
    }

    /// <summary>Notes the folder that was made for a source folder whose name was taken, so a later run adds to it.</summary>
    internal void NoteNumberedFolder(string source, string name) => _numberedFolders[source] = name;

    /// <returns>The name of that folder; null when none was made.</returns>
    internal string? NumberedFolder(string source) => _numberedFolders.GetValueOrDefault(source);

    /// <summary>The names that the recovery record of a retry needs, because it lists only the entries that run again.</summary>
    /// <remarks>An entry that is named for its own path tells a later session that others want that path too. That is the first one,
    /// because it gets the path unless the record says otherwise later.</remarks>
    internal IEnumerable<OperationRecovery.SavedName> NamesFor(IEnumerable<(string Folder, ImmutableArray<FolderEntry> Entries)> parts,
        string destination)
    {
        var free = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (folder, entry) in parts.SelectMany(static part => part.Entries.Select(entry => (part.Folder, entry))))
        {
            var source = Path.Join(folder, entry.Name);
            var path = Path.Join(destination, entry.Name);
            if (FindHolder(path) is { } holder && holder.Source != source)
                yield return new(holder.Source, holder.Path, IsNumberedFolder: false);
            else if (IsWantedByMore(path) && free.Add(path))
                yield return new(source, path, IsNumberedFolder: false);
            if (NumberedFolder(source) is { } made)
                yield return new(source, Path.Join(destination, made), IsNumberedFolder: true);
        }
    }

    /// <summary>Takes over the names that another process or an earlier run gave.</summary>
    /// <param name="isContinued"><inheritdoc cref="IsContinued" path="/summary/node()"/></param>
    internal void Restore(IEnumerable<OperationRecovery.SavedName> names, bool isContinued = false)
    {
        IsContinued |= isContinued;
        foreach (var name in names)
        {
            if (name.IsNumberedFolder)
                NoteNumberedFolder(name.Source, Path.GetFileName(name.Path));
            else
                _taken[name.Path] = new(name.Path, name.Source);
        }
    }

    // Entries that keep their folders' paths go to different folders, so their names cannot meet.
    private static Dictionary<string, FirstEntry> ReadFirst(TransferSource source)
    {
        var names = new Dictionary<string, FirstEntry>(StringComparer.OrdinalIgnoreCase);
        if (source.KeptFoldersBase is not null)
            return names;
        foreach (var part in source.Parts.OfType<TransferSource.Selection>())
        {
            var folder = EntryEdits.NormalizeParent(part.Path) ?? part.Path;
            foreach (var entry in part.Entries)
                names[entry.Name] = names.TryGetValue(entry.Name, out var first) ? first with { IsShared = true }
                    : new FirstEntry(folder, entry.Name, IsShared: false);
        }
        return names;
    }

    private readonly record struct Holder(string Path, string Source);

    private readonly record struct FirstEntry(string Folder, string Name, bool IsShared)
    {
        internal string Source => Path.Join(Folder, Name);
    }
}

/// <summary>Owns the destination name tables of a selected transfer.</summary>
internal sealed class DestinationReservations(EntryIdentity root)
{
    internal ConcurrentDictionary<EntryIdentity, DestinationNames> Folders { get; } = new(concurrencyLevel: 1, capacity: 31);

    internal DestinationNames? Find(FolderReference folder, FolderReference destination)
    {
        if (folder.Identity is { } known && destination.Identity is { } target)
        {
            if (known.Volume != target.Volume)
                return null;
            return Folders.GetValueOrDefault(new(root.Volume, unchecked((ulong)known.FileId), (ulong)(known.FileId >> 64)));
        }

        return folder.Path.Equals(destination.Path, StringComparison.OrdinalIgnoreCase)
            ? Folders.GetValueOrDefault(root) : null;
    }
}
