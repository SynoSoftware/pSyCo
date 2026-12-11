using System.ComponentModel;
using System.Text;
using Syno.Index;
using Syno.SyCo.Services.Desktop;

namespace Syno.SyCo.ViewModels;

/// <summary>What <see cref="IndexHealth"/> reads, so its checks can answer without gozlerd, Windows' services or the disks.</summary>
internal interface IIndexHealthSource
{
    Task<IndexOutcome<IndexStatus>> ReadStatusAsync(CancellationToken cancellationToken);

    /// <exception cref="Win32Exception">Windows could not say what state the service is in.</exception>
    Task<IndexServiceState> ReadServiceAsync(CancellationToken cancellationToken);

    /// <summary>The roots of the fixed drives Windows lists with a file system gozlerd indexes, NTFS or ReFS.
    /// A drive that cannot be read is left out, so it never hides the others.</summary>
    /// <exception cref="IOException">Windows could not list the drives.</exception>
    Task<IReadOnlyList<string>> ReadFixedDrivesAsync(CancellationToken cancellationToken);

    Task<ElevatedRun> StartServiceAsync();
    Task<ElevatedRun> TurnOnServiceAsync();
}

/// <summary>The state of the index service, in the cases that need different words or a different fix.</summary>
internal enum IndexServiceHealth
{
    Checking,
    Answering,

    /// <summary>The service runs or is changing state, but its pipe does not answer yet.</summary>
    NotAnswering,
    Stopped,
    Disabled,
    NotInstalled,

    /// <summary>The service speaks another protocol version than this window.</summary>
    OtherVersion,
    Untrusted,

    /// <summary>Neither the service nor Windows says what is wrong.</summary>
    Unreadable
}

/// <summary>The fix the window can run for the service's state; each runs only on the person's click.</summary>
internal enum IndexFix
{
    None,
    Start,
    TurnOn
}

public enum IndexDriveState
{
    Indexed,
    Indexing,

    /// <summary>Indexed, but the service no longer follows its changes.</summary>
    NotUpdating,
    NotIndexed,
    LeftOut
}

/// <summary>One drive on the Drives and service page.</summary>
public sealed record IndexDriveRow(string Name, IndexDriveState State, string StateText, string Entries);

/// <summary>
/// The index service and its drives as a person needs them: whether the service is installed, runs and answers,
/// what each drive's index holds, the fix that fits, and a report to copy. It reads them every 2 seconds while
/// a surface that shows them is visible, and not otherwise. One fix runs at a time, from the person's click.
/// </summary>
internal sealed class IndexHealth : INotifyPropertyChanged
{
    // gozler-ui's Drives and service page refreshes this often while it is shown.
    private static readonly TimeSpan RefreshInterval = TimeSpan.FromSeconds(2);
    // gozler-ui waits this long for the service to answer after a fix's commands.
    private static readonly TimeSpan FixWait = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan FixPoll = TimeSpan.FromSeconds(1);
    private const int ErrorLimit = 5;

    private readonly IIndexHealthSource _source;
    private readonly HashSet<IndexViewer> _viewers = [];
    private readonly List<string> _errors = [];
    private CancellationTokenSource? _observing;
    private IndexStatus? _status;
    private IReadOnlyList<string> _missingDrives = [];
    private string _failure = string.Empty;
    private long _reads;

    internal IndexHealth(IndexClient client) : this(new ServiceSource(client)) { }

    internal IndexHealth(IIndexHealthSource source) => _source = source;

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>Raised when the service answers again after it did not, so a failed search can run again.</summary>
    internal event Action? Recovered;

    internal IndexServiceHealth Health { get; private set; } = IndexServiceHealth.Checking;

    public string Headline => HeadlineOf(Health);

    private static string HeadlineOf(IndexServiceHealth health) => health switch
    {
        IndexServiceHealth.Checking => "Checking the index service…",
        IndexServiceHealth.Answering => "The index service is running.",
        IndexServiceHealth.NotAnswering => "The index service is starting, so searches wait for it.",
        IndexServiceHealth.Stopped => "The index service is stopped, so you can't search.",
        IndexServiceHealth.Disabled => "The index service is turned off, so you can't search.",
        IndexServiceHealth.NotInstalled => "The index service isn't installed, so you can't search.",
        IndexServiceHealth.OtherVersion => "The index service is a version pSyCo can't use.",
        IndexServiceHealth.Untrusted => "The index service failed its owner check.",
        _ => "pSyCo can't tell what state the index service is in."
    };

    /// <summary>What the person can do or must know about <see cref="Headline"/>; empty when nothing.</summary>
    public string Detail => Health switch
    {
        IndexServiceHealth.Answering => _status!.Server,
        IndexServiceHealth.NotAnswering => "pSyCo checks again every 2 seconds.",
        IndexServiceHealth.NotInstalled => "Install Gozler, which provides the index service, and start the gozler service.",
        IndexServiceHealth.OtherVersion =>
            $"Update Gozler to the version that serves index protocol {IndexClient.ProtocolVersion}. The service says: {_failure}",
        IndexServiceHealth.Untrusted => "Restart Windows so the gozler service starts first.",
        IndexServiceHealth.Unreadable => _failure,
        _ => string.Empty
    };

    internal IndexFix Fix => Health switch
    {
        IndexServiceHealth.Stopped => IndexFix.Start,
        IndexServiceHealth.Disabled => IndexFix.TurnOn,
        _ => IndexFix.None
    };

    public bool HasFix => Fix != IndexFix.None;
    public bool CanFix => HasFix && !IsFixing;
    public string FixCaption => Fix == IndexFix.TurnOn ? "Turn on" : "Start";

    public string FixTooltip => Fix == IndexFix.TurnOn
        ? "Let the gozler index service start with Windows, and start it now. Windows asks for permission."
        : "Start the gozler index service. Windows asks for permission.";

    public bool IsFixing { get; private set; }

    /// <summary>The running fix's step, or how the last fix ended; empty when there is nothing to say.</summary>
    public string FixMessage { get; private set; } = string.Empty;

    public IReadOnlyList<IndexDriveRow> Drives { get; private set; } = [];

    /// <summary>What the drive list holds and what it lacks, such as "Showing 9 of 12 drives. 3 drives are not indexed yet: E:\, F:\, G:\."</summary>
    public string DriveSummary { get; private set; } = string.Empty;

    /// <summary>A surface that shows the index state starts or stops showing it.</summary>
    internal void SetViewing(IndexViewer viewer, bool viewing)
    {
        if (!(viewing ? _viewers.Add(viewer) : _viewers.Remove(viewer)))
            return;
        var observed = _viewers.Contains(IndexViewer.SearchFailure) ||
            _viewers.Contains(IndexViewer.SettingsPage) && _viewers.Contains(IndexViewer.DrivesTask);
        if (observed == _observing is not null)
            return;
        if (observed)
        {
            _observing = new CancellationTokenSource();
            _ = ObserveAsync(_observing.Token);
        }
        else
        {
            _observing!.Cancel();
            _observing.Dispose();
            _observing = null;
        }
    }

    private async Task ObserveAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (true)
            {
                await RefreshAsync(cancellationToken);
                await Task.Delay(RefreshInterval, cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    /// <summary>Reads the service and its drives once and shows them, unless a later read started meanwhile.</summary>
    internal async Task RefreshAsync(CancellationToken cancellationToken = default)
    {
        var read = ++_reads;
        var outcome = await _source.ReadStatusAsync(cancellationToken);
        IndexServiceHealth health;
        IndexStatus? status = null;
        var failure = string.Empty;
        IReadOnlyList<string> windowsDrives = [];
        switch (outcome)
        {
            case IndexOutcome<IndexStatus>.Available available:
                health = IndexServiceHealth.Answering;
                status = available.Value;
                try
                {
                    windowsDrives = await _source.ReadFixedDrivesAsync(cancellationToken);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    Remember($"Couldn't list the drives: {error.Message}");
                }
                break;
            case IndexOutcome<IndexStatus>.Failed { Failure: var problem }:
                failure = problem.Message;
                if (problem.Kind is IndexFailureKind.Unavailable or IndexFailureKind.TimedOut)
                {
                    (health, var reason) = await ReadServiceAsync(cancellationToken);
                    failure = reason ?? failure;
                }
                else
                {
                    health = problem.Kind switch
                    {
                        IndexFailureKind.Incompatible => IndexServiceHealth.OtherVersion,
                        IndexFailureKind.Untrusted => IndexServiceHealth.Untrusted,
                        _ => IndexServiceHealth.Unreadable
                    };
                }
                if (health == IndexServiceHealth.Unreadable && failure.Length == 0)
                    failure = "The index service gave no reason.";
                break;
            default:
                throw new InvalidOperationException("An index outcome is either available or failed.");
        }
        cancellationToken.ThrowIfCancellationRequested();
        if (read != _reads)
            return;

        if (health != IndexServiceHealth.Answering && (health != Health || failure != _failure))
            Remember(failure.Length == 0 ? HeadlineOf(health) : $"{HeadlineOf(health)} {failure}");
        var recovered = health == IndexServiceHealth.Answering && Health != IndexServiceHealth.Answering;
        Health = health;
        _status = status;
        _failure = failure;
        ShowDrives(status, windowsDrives);
        PropertyChanged?.Invoke(this, new(string.Empty));
        if (recovered)
            Recovered?.Invoke();
    }

    // The pipe does not answer, so Windows' Service Control Manager tells which of gozler's failures it is.
    private async Task<(IndexServiceHealth Health, string? Reason)> ReadServiceAsync(CancellationToken cancellationToken)
    {
        try
        {
            return (await _source.ReadServiceAsync(cancellationToken) switch
            {
                IndexServiceState.NotInstalled => IndexServiceHealth.NotInstalled,
                IndexServiceState.Stopped => IndexServiceHealth.Stopped,
                IndexServiceState.Disabled => IndexServiceHealth.Disabled,
                _ => IndexServiceHealth.NotAnswering
            }, null);
        }
        catch (Win32Exception error)
        {
            return (IndexServiceHealth.Unreadable, $"Windows can't say what state the gozler service is in: {error.Message}");
        }
    }

    private void ShowDrives(IndexStatus? status, IReadOnlyList<string> windowsDrives)
    {
        if (status is null)
        {
            Drives = [];
            _missingDrives = [];
            DriveSummary = Health == IndexServiceHealth.Checking ? string.Empty
                : "pSyCo can't read the drives while the index service doesn't answer.";
            return;
        }

        var rows = status.Volumes.Select(Row)
            .Concat(status.ExcludedMounts.Select(mounts =>
                new IndexDriveRow(NameOf(mounts, "A drive"), IndexDriveState.LeftOut, "Left out by the Include settings", string.Empty)))
            .OrderBy(row => row.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var known = status.Volumes.SelectMany(volume => volume.Mounts).Concat(status.ExcludedMounts.SelectMany(mounts => mounts))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        _missingDrives = windowsDrives.Where(root => !known.Contains(root)).ToArray();
        if (!rows.SequenceEqual(Drives))
            Drives = rows;

        var total = rows.Length + _missingDrives.Count;
        DriveSummary = _missingDrives.Count == 0
            ? total == 1 ? "1 drive." : $"{total:N0} drives."
            : $"Showing {rows.Length:N0} of {total:N0} drives. " + (_missingDrives.Count == 1
                ? $"1 drive is not indexed yet: {_missingDrives[0]}"
                : $"{_missingDrives.Count:N0} drives are not indexed yet: {string.Join(", ", _missingDrives)}");
    }

    private static IndexDriveRow Row(IndexVolume volume)
    {
        var name = NameOf(volume.Mounts, volume.Id);
        var entries = volume.Entries is { } count ? count == 1 ? "1 entry" : $"{count:N0} entries" : string.Empty;
        return volume.Phase switch
        {
            "Live" or "Snapshot" => new(name, IndexDriveState.Indexed,
                volume.MetadataPending ? "Indexed, some sizes and dates unknown" : "Indexed", entries),
            "Bootstrapping" or "Rescanning" => new(name, IndexDriveState.Indexing, volume.Build switch
            {
                { IsPreparing: true } => "Indexing: preparing the index",
                { Percent: { } percent } => $"Indexing: {Math.Min(percent, (byte)100)}%",
                { } build => $"Indexing: {build.Entries:N0} entries read",
                null => "Indexing"
            }, entries),
            "Offline" => new(name, IndexDriveState.NotUpdating, "Indexed, but changes aren't followed", entries),
            "Failed" => new(name, IndexDriveState.NotIndexed,
                volume.FailureReason is { Length: > 0 } reason ? $"Not indexed: {reason}" : "Not indexed", string.Empty),
            var phase => new(name, IndexDriveState.NotIndexed, $"Not indexed: the service reports \"{phase}\"", entries)
        };
    }

    private static string NameOf(IReadOnlyList<string> mounts, string fallback) => mounts.Count == 0 ? fallback : string.Join("; ", mounts);

    /// <summary>Runs the fix that fits the service's state, then waits for the service to answer.</summary>
    internal async Task RunFixAsync()
    {
        var fix = Fix;
        if (fix == IndexFix.None || IsFixing)
            return;
        ShowFix(true, fix == IndexFix.TurnOn ? "Turning on the service…" : "Starting the service…");
        var run = await (fix == IndexFix.TurnOn ? _source.TurnOnServiceAsync() : _source.StartServiceAsync());
        switch (run)
        {
            case ElevatedRun.Refused:
                ShowFix(false, "Permission wasn't granted.");
                return;
            case ElevatedRun.Failed failed:
                var message = $"Couldn't {(fix == IndexFix.TurnOn ? "turn on" : "start")} the service. {failed.Reason}";
                Remember(message);
                ShowFix(false, message);
                return;
        }

        ShowFix(true, "Waiting for the service to respond…");
        var deadline = DateTime.UtcNow + FixWait;
        while (true)
        {
            await RefreshAsync();
            if (Health == IndexServiceHealth.Answering)
            {
                ShowFix(false, string.Empty);
                return;
            }
            if (DateTime.UtcNow >= deadline)
            {
                Remember("The service didn't respond after the commands ran.");
                ShowFix(false, "The service didn't respond after the commands ran.");
                return;
            }
            await Task.Delay(FixPoll);
        }
    }

    private void ShowFix(bool running, string message)
    {
        IsFixing = running;
        FixMessage = message;
        PropertyChanged?.Invoke(this, new(string.Empty));
    }

    private void Remember(string error)
    {
        _errors.Add($"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  {error}");
        if (_errors.Count > ErrorLimit)
            _errors.RemoveAt(0);
    }

    /// <summary>The state of the service and its drives as text to paste into a bug report, from the latest read.</summary>
    internal string Report()
    {
        var text = new StringBuilder();
        text.AppendLine($"pSyCo index report, {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        text.AppendLine($"pSyCo {typeof(IndexHealth).Assembly.GetName().Version}, index protocol {IndexClient.ProtocolVersion}");
        text.AppendLine($"Service: {Headline}");
        if (Detail.Length > 0)
            text.AppendLine($"         {Detail}");
        if (_status is { } status)
        {
            var sees = status.Visibility switch
            {
                IndexVisibility.EveryFile => "every file",
                IndexVisibility.Filtered => "only the files in folders you can open",
                IndexVisibility.Unidentified => "nothing: the service can't tell who you are",
                _ => "unknown"
            };
            text.AppendLine($"Ready: {(status.Ready ? "yes" : "no")}");
            text.AppendLine($"You see: {sees}");
            text.AppendLine("Drives:");
            var width = Drives.Select(row => row.Name.Length).Concat(_missingDrives.Select(root => root.Length)).DefaultIfEmpty(0).Max();
            foreach (var row in Drives)
                text.AppendLine($"  {row.Name.PadRight(width)}  {row.StateText}{(row.Entries.Length > 0 ? $", {row.Entries}" : "")}");
            foreach (var root in _missingDrives)
                text.AppendLine($"  {root.PadRight(width)}  Not indexed yet: the service lists no index for it");
        }
        text.AppendLine(_errors.Count == 0 ? "Last errors: none" : "Last errors:");
        foreach (var error in _errors)
            text.AppendLine($"  {error}");
        return text.ToString();
    }

    private sealed class ServiceSource(IndexClient client) : IIndexHealthSource
    {
        private static readonly TimeSpan StatusTimeout = TimeSpan.FromSeconds(2);

        public Task<IndexOutcome<IndexStatus>> ReadStatusAsync(CancellationToken cancellationToken) =>
            client.ReadStatusAsync(StatusTimeout, cancellationToken);

        public Task<IndexServiceState> ReadServiceAsync(CancellationToken cancellationToken) =>
            Task.Run(IndexService.ReadState, cancellationToken);

        public Task<IReadOnlyList<string>> ReadFixedDrivesAsync(CancellationToken cancellationToken) =>
            Task.Run<IReadOnlyList<string>>(() => DriveInfo.GetDrives().Where(IsIndexable).Select(drive => drive.Name).ToArray(),
                cancellationToken);

        // gozlerd indexes fixed NTFS and ReFS drives. A drive that does not answer is left out, not every drive.
        private static bool IsIndexable(DriveInfo drive)
        {
            try
            {
                return drive.DriveType == DriveType.Fixed && drive.DriveFormat is "NTFS" or "ReFS";
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                return false;
            }
        }

        public Task<ElevatedRun> StartServiceAsync() => IndexServiceControl.StartAsync();
        public Task<ElevatedRun> TurnOnServiceAsync() => IndexServiceControl.TurnOnAsync();
    }
}

/// <summary>A surface that shows <see cref="IndexHealth"/>. The Drives and service task counts only while the Settings page shows.</summary>
internal enum IndexViewer
{
    SettingsPage,
    DrivesTask,
    SearchFailure
}
