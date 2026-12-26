using System.Collections.Immutable;

namespace Syno.Files;

/// <summary>The drives and shares that a transfer reads and writes, and whether one of them went away.</summary>
internal sealed class TransferReach
{
    private static readonly TimeSpan FirstPause = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan LongestPause = TimeSpan.FromSeconds(30);
    // A drive that is back before that needs no words.
    private const int QuietTries = 2;
    private readonly ImmutableArray<Location> _locations;
    private volatile bool _isLost;

    /// <param name="folders">The folders of the transfer, with the identity that each had when the transfer opened it.</param>
    internal TransferReach(IEnumerable<(string Path, EntryIdentity Identity)> folders) => _locations =
        [.. folders.Select(static folder => new Location(Path.GetPathRoot(folder.Path) ?? folder.Path, folder.Identity.Volume)).Distinct()];

    /// <summary>For the checks: says in the place of Windows whether a drive or share is there.</summary>
    internal static Func<string, bool>? IsReached { private get; set; }

    /// <summary>A drive or share went away, so the transfer hands out no more work.</summary>
    internal bool IsLost => _isLost;

    /// <summary>Whether an entry failed because a drive or share went away. The entry then did not fail: the transfer meets it
    /// again when the drive is back. The roots decide, because Windows gives the same errors for one broken or deleted
    /// file.</summary>
    internal bool Loses(TransferItem item)
    {
        if (_isLost)
            return item.HasFailed;
        if (!CanMeanAway(item) || _locations.All(static location => location.IsThere()))
            return false;
        _isLost = true;
        return true;
    }

    /// <summary>Waits until every drive and share is there again.</summary>
    /// <param name="publish">Receives the name of the one that is missing; null when none is.</param>
    internal async Task WaitAsync(Action<string?> publish, CancellationToken token)
    {
        var pause = FirstPause;
        for (var tries = 1; ; tries++)
        {
            await Task.Delay(pause, token).ConfigureAwait(false);
            // Windows can take a minute to say that a server does not answer, and Stop does not wait for that.
            var missing = await Task.Run(() => _locations.FirstOrDefault(static location => !location.IsThere()), CancellationToken.None)
                .WaitAsync(token).ConfigureAwait(false);
            if (missing.Root is null)
                break;
            if (tries >= QuietTries)
                publish(Path.TrimEndingDirectorySeparator(missing.Root));
            pause = pause * 2 < LongestPause ? pause * 2 : LongestPause;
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

    // ERROR_FILE_NOT_FOUND, ERROR_PATH_NOT_FOUND, ERROR_INVALID_DRIVE, ERROR_NOT_READY, ERROR_BAD_NETPATH, ERROR_DEV_NOT_EXIST,
    // ERROR_UNEXP_NET_ERR, ERROR_NETNAME_DELETED, ERROR_BAD_NET_NAME, ERROR_SEM_TIMEOUT, ERROR_NO_SUCH_DEVICE,
    // ERROR_FILE_INVALID, ERROR_IO_DEVICE, ERROR_DEVICE_NOT_CONNECTED, ERROR_CONNECTION_UNAVAIL, ERROR_NO_NET_OR_BAD_PATH,
    // ERROR_NO_NETWORK, ERROR_NETWORK_UNREACHABLE, ERROR_HOST_UNREACHABLE, ERROR_CONNECTION_ABORTED and ERROR_DEVICE_REMOVED.
    private static bool CanMeanAway(int windowsError) => windowsError is 2 or 3 or 15 or 21 or 53 or 55 or 59 or 64 or 67 or 121 or 433
        or 1006 or 1117 or 1167 or 1201 or 1203 or 1222 or 1231 or 1232 or 1236 or 1617;

    private readonly record struct Location(string Root, ulong Volume)
    {
        /// <summary>Whether the root opens and is the same volume, because another stick can have the letter.</summary>
        internal bool IsThere()
        {
            if (IsReached is { } known)
                return known(Root);
            if (EntryHandle.OpenParent(Root) is not EntryOpen.Opened opened)
                return false;
            using var root = opened.Entry;
            return root.ReadIdentity(out var identity) == 0 && identity.Volume == Volume;
        }
    }
}
