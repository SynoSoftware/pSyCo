using System.Collections.Immutable;
using System.Diagnostics;
using static Syno.Files.EntryEdits;

namespace Syno.Files;

/// <summary>The drives and shares that a transfer reads and writes, and whether one of them went away.</summary>
internal sealed class TransferReach
{
    private static readonly TimeSpan FirstPause = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan LongestPause = TimeSpan.FromSeconds(30);
    // A drive that is back before that needs no words.
    private static readonly TimeSpan Quiet = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan Unwritten = TimeSpan.FromMinutes(1);
    private readonly ImmutableArray<Location> _locations;
    private volatile bool _isLost;

    private TransferReach(ImmutableArray<Location> locations, Dictionary<string, TransferItem.Copied> copies) =>
        (_locations, Copies) = (locations, copies);

    /// <param name="folders">The folders of the transfer, held open, with the identity that each had when it was opened.</param>
    /// <param name="lost">The run that this one goes on for.</param>
    /// <returns>Null when nothing can tell whether the drives are there.</returns>
    internal static TransferReach? Open(IEnumerable<(EditParent Folder, EntryIdentity Identity)> folders, TransferReach? lost)
    {
        ImmutableArray<Location> locations = [.. folders.Select(static folder => Location.Of(folder.Folder, folder.Identity.Volume))
            .OfType<Location>().DistinctBy(static location => (location.Root, location.Volume))];
        return locations.IsEmpty ? null : new(locations, lost?.Copies ?? new(StringComparer.OrdinalIgnoreCase));
    }

    /// <summary>A copy that was made after this time can lack data that Windows had not written when the drive went away.</summary>
    internal DateTimeOffset WholeBefore { get; private set; }

    /// <summary>The files of a Move that are copied and whose source could not be removed, by source path.</summary>
    internal Dictionary<string, TransferItem.Copied> Copies { get; }

    /// <summary>How many files the lost run found already current at the destination.</summary>
    internal long AlreadyCurrent { get; set; }

    /// <summary>For the checks: says in the place of Windows whether a drive or share is there.</summary>
    internal static Func<string, bool>? IsReached { private get; set; }

    /// <summary>For the checks: replaces the minute in which Windows can still have data to write when the drive goes.</summary>
    internal static TimeSpan? UnwrittenFor { private get; set; }

    /// <summary>A drive or share went away, so the transfer hands out no more work.</summary>
    internal bool IsLost => _isLost;

    /// <summary>Whether an entry failed because a drive or share went away. The entry then did not fail: the transfer meets it
    /// again when the drive is back. The roots decide, because Windows gives the same errors for one broken or deleted
    /// file.</summary>
    internal bool Loses(TransferItem item)
    {
        if (_isLost)
            return item.HasFailed;
        // A drive that is back already still took the folders that the transfer held open.
        if (!CanMeanAway(item) || _locations.All(static location => location.IsThere() && location.IsHeld()))
            return false;
        WholeBefore = DateTimeOffset.UtcNow - (UnwrittenFor ?? Unwritten);
        _isLost = true;
        return true;
    }

    /// <summary>Whether every drive and share is there.</summary>
    internal bool IsThere() => _locations.All(static location => location.IsThere());

    /// <summary>Waits until every drive and share is there again.</summary>
    /// <param name="publish">Receives the name of the one that is missing; null when none is.</param>
    internal async Task WaitAsync(Action<string?> publish, CancellationToken token)
    {
        var started = Stopwatch.GetTimestamp();
        for (var pause = FirstPause; ; pause = pause * 2 < LongestPause ? pause * 2 : LongestPause)
        {
            await Task.Delay(pause, token).ConfigureAwait(false);
            // Windows can take a minute to say that a server does not answer, and neither Stop nor the name waits for that.
            var looks = _locations.Select(static location => Task.Run(location.IsThere)).ToArray();
            var all = Task.WhenAll(looks);
            var quiet = Quiet - Stopwatch.GetElapsedTime(started);
            if (quiet > TimeSpan.Zero)
                await Task.WhenAny(all, Task.Delay(quiet, token)).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (!all.IsCompleted)
                Publish();
            await all.WaitAsync(token).ConfigureAwait(false);
            if (looks.All(static look => look.Result))
                break;
            if (Stopwatch.GetElapsedTime(started) >= Quiet)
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
        internal bool IsHeld() => Folder.ReadIdentity(out _) == 0;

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
