using System.Collections.Immutable;
using System.Diagnostics;
using static Syno.Files.EntryEdits;

namespace Syno.Files;

/// <summary>What the run before a drive went away did with a file that this run meets again.</summary>
internal enum EarlierCopy
{
    /// <summary>Nothing, or it made a whole copy.</summary>
    Settled,
    /// <summary>The file failed, so a copy can be there.</summary>
    Tried,
    /// <summary>A copy is there, and it can lack data: it was made just before, was cut or was not read back.</summary>
    Unproven
}

/// <summary>The drives and shares that a transfer reads and writes, and whether one of them went away.</summary>
internal sealed class TransferReach
{
    private static readonly TimeSpan FirstPause = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan LongestPause = TimeSpan.FromSeconds(30);
    // A drive that is back before that needs no words.
    private static readonly TimeSpan Quiet = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan Unwritten = TimeSpan.FromMinutes(1);
    // A file that is on the way each time the drive resets can be what makes it reset, so the transfer leaves it in the end.
    private const int MostResets = 3;
    private readonly Lock _gate = new();
    private readonly ImmutableArray<Location> _locations;
    // The copies of the last minute, oldest first. Windows may not have written them when the drive goes.
    private readonly Queue<(long Ended, string? Folder, string Name)> _recent = new();
    private readonly Dictionary<string, EarlierCopy> _earlier = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, TransferItem> _failed = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (int Resets, TransferItem Item)> _resets = new(StringComparer.OrdinalIgnoreCase);
    private volatile bool _isLost;
    private bool _isReset;

    private TransferReach(ImmutableArray<Location> locations, TransferReach? lost)
    {
        _locations = locations;
        Copies = lost?.Copies ?? new(StringComparer.OrdinalIgnoreCase);
        // The clock that dates a file is a little behind.
        Since = lost?.Since ?? DateTimeOffset.UtcNow.AddMilliseconds(-100);
        if (lost is null)
            return;
        foreach (var (source, earlier) in lost._earlier)
            _earlier.Add(source, earlier);
        foreach (var (source, item) in lost._failed)
        {
            if (item.Leftover is not null)
                _earlier[source] = EarlierCopy.Unproven;
            else
                _earlier.TryAdd(source, EarlierCopy.Tried);
        }
        foreach (var (_, folder, name) in lost._recent)
            _earlier[Path.Join(folder, name)] = EarlierCopy.Unproven;
        foreach (var (source, count) in lost._resets)
            _resets.Add(source, count);
        if (!lost._isReset)
            return;
        foreach (var (source, item) in lost._failed)
            _resets[source] = (_resets.GetValueOrDefault(source).Resets + 1, item);
    }

    /// <param name="folders">The folders of the transfer, held open, with the identity that each had when it was opened.</param>
    /// <param name="lost">The run that this one goes on for.</param>
    /// <returns>Null when nothing can tell whether the drives are there.</returns>
    internal static TransferReach? Open(IEnumerable<(EditParent Folder, EntryIdentity Identity)> folders, TransferReach? lost)
    {
        ImmutableArray<Location> locations = [.. folders.Select(static folder => Location.Of(folder.Folder, folder.Identity.Volume))
            .OfType<Location>().DistinctBy(static location => (location.Root, location.Volume))];
        return locations.IsEmpty ? null : new(locations, lost);
    }

    /// <summary>When the transfer began, before the first drive went away.</summary>
    internal DateTimeOffset Since { get; }

    /// <summary>The files of a Move that are copied and whose source could not be removed, by source path.</summary>
    internal Dictionary<string, TransferItem.Copied> Copies { get; }

    /// <summary>For the checks: says in the place of Windows whether a drive or share is there.</summary>
    internal static Func<string, bool>? IsReached { private get; set; }

    /// <summary>For the checks: says in the place of Windows whether the folders that the transfer holds open still answer.</summary>
    internal static Func<bool>? KeepsFolders { private get; set; }

    /// <summary>For the checks: replaces the minute in which Windows can still have data of a copy to write.</summary>
    internal static TimeSpan? UnwrittenFor { private get; set; }

    /// <summary>For the checks: shortens the waits for a drive.</summary>
    internal static double WaitScale { private get; set; } = 1;

    /// <summary>A drive or share went away, so the transfer hands out no more work.</summary>
    internal bool IsLost => _isLost;

    /// <summary>Whether an entry failed because a drive or share went away. The entry then did not fail: the transfer meets it
    /// again when the drive is back. The roots decide, because Windows gives the same errors for one broken or deleted
    /// file.</summary>
    internal bool Loses(TransferItem item)
    {
        if (!_isLost)
        {
            if (!CanMeanAway(item) || GivenUp(item.Source) is not null)
                return false;
            // A drive that is back already still took the folders that the transfer held open.
            var isThere = IsThere();
            if (isThere && _locations.All(static location => location.IsHeld()))
                return false;
            lock (_gate)
            {
                _isReset |= isThere;
                _isLost = true;
            }
        }
        if (!item.HasFailed && item is not TransferItem.InterruptedOutput)
            return false;
        // A question is asked again, and nothing was written for it.
        if (item is TransferItem.Conflict)
            return true;
        lock (_gate)
            _failed[item.Source] = item is TransferItem.InterruptedOutput { Failure: { } failure } cut
                ? new TransferItem.Edit(cut.Source, failure) { Leftover = cut.Identity } : item;
        return true;
    }

    /// <summary>Notes a finished copy, by its folder and name so that no path is built for each file.</summary>
    internal void NoteCopied(string? folder, string name)
    {
        var now = Stopwatch.GetTimestamp();
        lock (_gate)
        {
            if (_earlier.Count != 0)
                _earlier.Remove(Path.Join(folder, name));
            _recent.Enqueue((now, folder, name));
            while (_recent.TryPeek(out var oldest) && Stopwatch.GetElapsedTime(oldest.Ended, now) > (UnwrittenFor ?? Unwritten))
                _recent.Dequeue();
        }
    }

    internal EarlierCopy EarlierCopyOf(string source)
    {
        lock (_gate)
            return _earlier.GetValueOrDefault(source);
    }

    /// <summary>Why the transfer does not try the source any more; null when it does.</summary>
    internal TransferItem? GivenUp(string source) => _resets.Count != 0 && _resets.TryGetValue(source, out var count) &&
        count.Resets >= MostResets ? count.Item : null;

    /// <summary>Whether every drive and share is there.</summary>
    internal bool IsThere() => _locations.All(static location => location.IsThere());

    /// <summary>Waits until every drive and share is there again.</summary>
    /// <param name="publish">Receives the name of the one that is missing; null when none is.</param>
    internal async Task WaitAsync(Action<string?> publish, CancellationToken token)
    {
        var started = Stopwatch.GetTimestamp();
        for (var pause = FirstPause; ; pause = pause * 2 < LongestPause ? pause * 2 : LongestPause)
        {
            await Task.Delay(pause * WaitScale, token).ConfigureAwait(false);
            // Windows can take a minute to say that a server does not answer, and neither Stop nor the name waits for that.
            var looks = _locations.Select(static location => Task.Run(location.IsThere)).ToArray();
            var all = Task.WhenAll(looks);
            var quiet = Quiet * WaitScale - Stopwatch.GetElapsedTime(started);
            if (quiet > TimeSpan.Zero)
                await Task.WhenAny(all, Task.Delay(quiet, token)).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (!all.IsCompleted)
                Publish();
            await all.WaitAsync(token).ConfigureAwait(false);
            if (looks.All(static look => look.Result))
                break;
            if (Stopwatch.GetElapsedTime(started) >= Quiet * WaitScale)
                Publish();

            void Publish()
            {
                if (Array.FindIndex(looks, static look => !look.IsCompletedSuccessfully || !look.Result) is var missing and >= 0)
                    publish(_locations[missing].Name);
            }
        }
        publish(null);
    }

    private static bool CanMeanAway(TransferItem item) => item switch
    {
        TransferItem.Edit edit => CanMeanAway(edit.Outcome),
        TransferItem.InterruptedOutput { Failure: { } failure } => CanMeanAway(failure),
        TransferItem.Copied copied => CanMeanAway(copied.RemovalFailure),
        _ => false
    };

    private static bool CanMeanAway(EntryEditOutcome? outcome) => outcome switch
    {
        EntryEditOutcome.Refused refused => CanMeanAway(refused.WindowsError),
        EntryEditOutcome.CopyFailed failed when (failed.HResult & 0xFFFF0000) == 0x80070000 => CanMeanAway(failed.HResult & 0xFFFF),
        EntryEditOutcome.ReplacementIncomplete incomplete => CanMeanAway(incomplete.Failure),
        // The path of an open handle cannot be read once its drive is gone.
        EntryEditOutcome.UnresolvedPath => true,
        _ => false
    };

    // ERROR_FILE_NOT_FOUND, ERROR_PATH_NOT_FOUND, ERROR_INVALID_HANDLE, ERROR_INVALID_DRIVE, ERROR_NOT_READY, ERROR_GEN_FAILURE,
    // ERROR_BAD_NETPATH, ERROR_NETWORK_BUSY, ERROR_DEV_NOT_EXIST, ERROR_VC_DISCONNECTED, ERROR_CONNECTION_INVALID,
    // ERROR_UNEXP_NET_ERR, ERROR_NETNAME_DELETED, ERROR_BAD_NET_NAME, ERROR_SEM_TIMEOUT, ERROR_NO_SUCH_DEVICE,
    // ERROR_FILE_INVALID, ERROR_IO_DEVICE, ERROR_DEVICE_NOT_CONNECTED, ERROR_CONNECTION_UNAVAIL, ERROR_NO_NET_OR_BAD_PATH,
    // ERROR_NO_NETWORK, ERROR_NETWORK_UNREACHABLE, ERROR_HOST_UNREACHABLE, ERROR_CONNECTION_ABORTED and ERROR_DEVICE_REMOVED.
    private static bool CanMeanAway(int windowsError) => windowsError is 2 or 3 or 6 or 15 or 21 or 31 or 53 or 54 or 55 or 59 or 64 or 67
        or 121 or 240 or 433 or 1006 or 1117 or 1167 or 1201 or 1203 or 1222 or 1229 or 1231 or 1232 or 1236 or 1617;

    /// <param name="Name">What the person knows the location by.</param>
    /// <param name="Folder">The transfer's own folder there, open while the transfer runs.</param>
    private sealed record Location(string Root, ulong Volume, string Name, EntryHandle Folder)
    {
        /// <summary>Finds the root whose volume holds the folder: the root of its path, or of the path that a junction or
        /// a mounted folder leads to.</summary>
        internal static Location? Of(EditParent folder, ulong volume)
        {
            var root = Path.GetPathRoot(folder.Path) ?? folder.Path;
            if (Holds(root, volume))
                return new(root, volume, Path.TrimEndingDirectorySeparator(root), folder.Handle);
            return folder.Handle.ReadResolvedPath() is { } resolved && Path.GetPathRoot(resolved) is { Length: > 0 } other && Holds(other, volume)
                ? new(other, volume, folder.Path, folder.Handle) : null;
        }

        /// <summary>Whether the folder that the transfer opened still answers.</summary>
        internal bool IsHeld() => KeepsFolders is { } known ? known() : Folder.ReadIdentity(out _) == 0;

        /// <summary>Whether the root opens and is the same volume, because another stick can have the letter.</summary>
        internal bool IsThere()
        {
            return IsReached is { } known ? known(Root) : Holds(Root, Volume);
        }

        private static bool Holds(string path, ulong volume)
        {
            if (EntryHandle.OpenParent(path) is not EntryOpen.Opened opened)
                return false;
            using var root = opened.Entry;
            return root.ReadIdentity(out var identity) == 0 && identity.Volume == volume;
        }
    }
}
