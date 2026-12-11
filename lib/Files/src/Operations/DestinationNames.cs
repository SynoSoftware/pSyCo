using System.Collections.Concurrent;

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
    FolderLink
}

internal readonly record struct TransferEntry(string Name, TransferKind Kind, long? Size, DateTimeOffset? Modified)
{
    internal EntryIdentity? Identity { get; init; }
    internal EntryTag? Tag { get; init; }

    internal static TransferEntry From(FolderEntry row, EntryTag tag) =>
        new(row.Name, !tag.IsDirectory ? TransferKind.File : tag.IsNameSurrogate ? TransferKind.FolderLink :
            TransferKind.Folder, row.Size, row.Modified);
}

internal readonly record struct NameClaim(string Name, long Version);

internal enum WriteMatch { None, Unconfirmed, Identified }

internal abstract record Placement
{
    private Placement() { }

    internal record Create(string Name) : Placement;
    internal sealed record Numbered(string Name, int Number, long Version, string RequestedName) : Create(Name);
    internal sealed record Replace(TransferEntry Existing) : Placement;
    /// <summary>A Sync reads both files: the existing one is current only when their bytes match.</summary>
    internal sealed record Compare(TransferEntry Existing) : Placement;
    internal sealed record Merge(string Name) : Placement;
    internal sealed record Current(TransferEntry? Existing = null) : Placement
    {
        internal string? Name => Existing?.Name;
    }
    internal sealed record Skip : Placement;
    internal sealed record TypeMismatch(string Name) : Placement;
}

/// <summary>Owns reservations for one physical destination folder for the lifetime of one operation.</summary>
internal sealed class DestinationNames(ExistingFiles policy, bool isCaseSensitive = false, bool reservesNames = true)
{
    private static readonly Placement Current = new Placement.Current();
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
    internal bool CanReplace => policy is ExistingFiles.UpdateChanged or ExistingFiles.UpdateNewer or ExistingFiles.Ask;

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

    /// <remarks>The caller supplies a validated leaf name and establishes self-copy by identity.
    /// At placement it must claim a new name exclusively or recheck an existing entry without following links.</remarks>
    internal Placement Reserve(TransferEntry source, string name, bool isSelfCopy = false,
        Func<string, TransferEntry?>? read = null, bool continues = false)
    {
        var observed = ReadUnreserved(name, read);
        lock (_gate)
        {
            if (_names.GetAlternateLookup<ReadOnlySpan<char>>().TryGetValue(name.AsSpan(), out var reservedName,
                    out var reservation))
            {
                if (reservation.Kind != source.Kind)
                    return new Placement.TypeMismatch(reservedName);
                if (!isSelfCopy && policy == ExistingFiles.Skip)
                    return Skip;
            }
            else if (observed is { } existing)
            {
                if (existing.Kind != source.Kind)
                    return new Placement.TypeMismatch(existing.Name);
                if (!isSelfCopy)
                {
                    if (existing.Kind == TransferKind.Folder)
                        return new Placement.Merge(existing.Name);
                    if (policy == ExistingFiles.Skip)
                        return Skip;
                    // A Sync with a plan decides by its own saved rule, also when it continues.
                    if (continues && Sync is null && MetadataMatches(source, existing))
                    {
                        if (ReservesNames)
                            _names.Add(name, new Reservation(++_nextClaim, source.Kind));
                        return new Placement.Current(existing);
                    }
                    if (policy != ExistingFiles.KeepBoth)
                        return Update(source, existing);
                }
            }
            else if (!isSelfCopy)
            {
                if (source.Kind == TransferKind.File)
                    Sync?.NoteNoDestination(source.Name, ignoreCase: !IsCaseSensitive);
                return Create(name, source.Kind);
            }
        }
        return FindNumber(source with { Name = name }, read, continues && policy == ExistingFiles.KeepBoth);
    }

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

    private Placement Update(TransferEntry source, TransferEntry existing)
    {
        if (ReservesNames)
            _names[existing.Name] = new Reservation(++_nextClaim, existing.Kind);
        if (policy == ExistingFiles.Ask)
            return new Placement.Replace(existing);
        if (Sync is { } sync)
            return sync.Decide(source, existing, ignoreCase: !IsCaseSensitive) switch
            {
                SyncVerdict.Current => Current,
                SyncVerdict.Replace => new Placement.Replace(existing),
                _ => new Placement.Compare(existing)
            };
        // A metadata match can complete a Copy. A Move still keeps its source.
        if (MetadataMatches(source, existing))
            return Current;
        if (source.Kind == TransferKind.File && policy == ExistingFiles.UpdateNewer &&
            (source.Modified is null || existing.Modified is null || source.Modified <= existing.Modified))
            return Skip;
        return new Placement.Replace(existing);
    }

    /// <summary>Sync's rule for a file that is already current: both are files with the same known size and last write time.</summary>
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

    private Placement FindNumber(TransferEntry source, Func<string, TransferEntry?>? read, bool verifyExisting, int firstNumber = 2)
    {
        var (name, kind, _, _) = source;
        var split = WindowsPath.ExtensionStart(name, kind != TransferKind.File);
        var stem = name.AsSpan(0, split);
        var extension = name.AsSpan(split);
        for (var number = firstNumber; ; number++)
        {
            var candidate = WindowsPath.NumberedName(stem, extension, number);
            if (ReadUnreserved(candidate, read) is { } observed)
            {
                if (verifyExisting && MetadataMatches(source, observed))
                {
                    lock (_gate)
                    {
                        if (_names.TryAdd(candidate, new Reservation(++_nextClaim, kind)))
                            return new Placement.Current(observed);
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
