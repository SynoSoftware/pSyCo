using System.ComponentModel;
using System.Globalization;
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

/// <summary>One drive on the Drives and service page, with the facts its state is worded from when a cell shows it.</summary>
/// <param name="Count">The entries the index holds for the drive; null when the service does not say or the page shows none.</param>
public sealed record IndexDriveRow(string Name, IndexDriveState State, ulong? Count)
{
    /// <summary>An indexed drive's sizes and dates are not all read yet.</summary>
    internal bool MetadataPending { get; init; }

    /// <summary>How far an indexing drive's build has come; null when the service does not say.</summary>
    internal IndexBuild? Build { get; init; }

    /// <summary>The service's own words for why the drive is not indexed.</summary>
    internal string? Reason { get; init; }

    /// <summary>A phase the service reports that pSyCo does not know, so the drive counts as not indexed.</summary>
    internal string? UnknownPhase { get; init; }

    public string StateText => State switch
    {
        IndexDriveState.Indexed => MetadataPending ? Strings.Get("index", "indexed_pending") : Strings.Get("index", "indexed"),
        IndexDriveState.Indexing => Build switch
        {
            { IsPreparing: true } => Strings.Get("index", "indexing_preparing"),
            { Percent: { } percent } => Strings.Format("index", "indexing_percent", Math.Min(percent, (byte)100)),
            { } build => Strings.Format("index", "indexing_entries", build.Entries),
            null => Strings.Get("index", "indexing")
        },
        IndexDriveState.NotUpdating => Strings.Get("index", "not_updating"),
        IndexDriveState.LeftOut => Strings.Get("index", "left_out"),
        _ when UnknownPhase is { } phase => Strings.Format("index", "unknown_phase", phase),
        _ => Reason is { Length: > 0 } reason ? Strings.Format("index", "not_indexed_reason", reason) : Strings.Get("index", "not_indexed")
    };

    /// <summary>The count alone, because the column's name says what it counts.</summary>
    public string Entries => Count?.ToString("N0", CultureInfo.CurrentCulture) ?? string.Empty;
}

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
    // The service's own words for its failure, or Windows' words when _isWindowsFailure; empty when neither gave any.
    private string _failure = string.Empty;
    private bool _isWindowsFailure;
    private FixStep _fixStep;
    private IndexFix _fixRun;
    private ElevatedRun? _fixFailure;
    private long _reads;

    internal IndexHealth(IndexClient client) : this(new ServiceSource(client)) { }

    /// <remarks>The window keeps one for its whole life, so it never stops following the language.</remarks>
    internal IndexHealth(IIndexHealthSource source)
    {
        _source = source;
        Strings.Changed += ApplyText;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>Raised when the service answers again after it did not, so a failed search can run again.</summary>
    internal event Action? Recovered;

    internal IndexServiceHealth Health { get; private set; } = IndexServiceHealth.Checking;

    /// <summary>The service's state from the latest read; null while the service gives none.</summary>
    internal IndexStatus? Status => _status;

    public string Headline => HeadlineOf(Health);

    private static string HeadlineOf(IndexServiceHealth health) => health switch
    {
        IndexServiceHealth.Checking => Strings.Get("index", "checking"),
        IndexServiceHealth.Answering => Strings.Get("index", "answering"),
        IndexServiceHealth.NotAnswering => Strings.Get("index", "not_answering"),
        IndexServiceHealth.Stopped => Strings.Get("index", "stopped"),
        IndexServiceHealth.Disabled => Strings.Get("index", "disabled"),
        IndexServiceHealth.NotInstalled => Strings.Get("index", "not_installed"),
        IndexServiceHealth.OtherVersion => Strings.Get("index", "other_version"),
        IndexServiceHealth.Untrusted => Strings.Get("index", "untrusted"),
        _ => Strings.Get("index", "unreadable")
    };

    /// <summary>What the person can do or must know about <see cref="Headline"/>; empty when nothing.</summary>
    public string Detail => Health switch
    {
        IndexServiceHealth.Answering => _status!.Server,
        IndexServiceHealth.NotAnswering => Strings.Get("index", "not_answering_detail"),
        IndexServiceHealth.NotInstalled => Strings.Get("index", "not_installed_detail"),
        IndexServiceHealth.OtherVersion => Strings.Format("index", "other_version_detail", IndexClient.ProtocolVersion, FailureText),
        IndexServiceHealth.Untrusted => Strings.Get("index", "untrusted_detail"),
        IndexServiceHealth.Unreadable => FailureText,
        _ => string.Empty
    };

    /// <summary>Why the service failed: the service's words, or Windows' after pSyCo's own sentence.</summary>
    private string FailureText => _isWindowsFailure ? Strings.Format("index", "windows_unreadable", _failure)
        : _failure.Length == 0 && Health == IndexServiceHealth.Unreadable ? Strings.Get("index", "no_reason") : _failure;

    internal IndexFix Fix => Health switch
    {
        IndexServiceHealth.Stopped => IndexFix.Start,
        IndexServiceHealth.Disabled => IndexFix.TurnOn,
        _ => IndexFix.None
    };

    public bool HasFix => Fix != IndexFix.None;
    public bool CanFix => HasFix && !IsFixing;
    public string FixCaption => Fix == IndexFix.TurnOn ? Strings.Get("index", "turn_on") : Strings.Get("index", "start");

    public string FixTooltip => Fix == IndexFix.TurnOn ? Strings.Get("index", "turn_on_tip") : Strings.Get("index", "start_tip");

    public bool IsFixing => _fixStep is FixStep.Running or FixStep.Waiting;

    /// <summary>The running fix's step, or how the last fix ended; empty when there is nothing to say.</summary>
    public string FixMessage => _fixStep switch
    {
        FixStep.Running => _fixRun == IndexFix.TurnOn ? Strings.Get("index", "turning_on") : Strings.Get("index", "starting"),
        FixStep.Waiting => Strings.Get("index", "waiting"),
        FixStep.Refused => Strings.Get("index", "refused"),
        FixStep.Failed => _fixRun == IndexFix.TurnOn
            ? Strings.Format("index", "turn_on_failed", ReasonOf(_fixFailure!))
            : Strings.Format("index", "start_failed", ReasonOf(_fixFailure!)),
        FixStep.NoResponse => Strings.Get("index", "no_response"),
        _ => string.Empty
    };

    private static string ReasonOf(ElevatedRun failure) => failure switch
    {
        ElevatedRun.Failed failed => failed.Reason,
        ElevatedRun.Ended ended => Strings.Format("index", "commands_ended", ended.Code),
        _ => Strings.Get("index", "commands_not_started")
    };

    public IReadOnlyList<IndexDriveRow> Drives { get; private set; } = [];

    /// <summary>What the drive list holds and what it lacks, such as "Showing 9 of 12 drives. 3 drives are not indexed yet: E:\, F:\, G:\."</summary>
    public string DriveSummary
    {
        get
        {
            if (_status is null)
                return Health == IndexServiceHealth.Checking ? string.Empty : Strings.Get("index", "drives_unreadable");
            var total = Drives.Count + _missingDrives.Count;
            return _missingDrives.Count == 0
                ? Strings.FormatCount("index", "drives", total)
                : Strings.FormatCount("index", "drives_missing", _missingDrives.Count, Drives.Count, total,
                    string.Join(", ", _missingDrives));
        }
    }

    private static readonly string[] Worded =
        [nameof(Headline), nameof(Detail), nameof(FixCaption), nameof(FixTooltip), nameof(FixMessage), nameof(DriveSummary)];

    /// <summary>Words the state again in the new language. A drive row words its state when a cell shows it.</summary>
    private void ApplyText()
    {
        foreach (var name in Worded)
            PropertyChanged?.Invoke(this, new(name));
    }

    /// <summary>A surface that shows the index state starts or stops showing it.</summary>
    internal void SetViewing(IndexViewer viewer, bool viewing)
    {
        if (!(viewing ? _viewers.Add(viewer) : _viewers.Remove(viewer)))
            return;
        var observed = _viewers.Contains(IndexViewer.SearchFailure) || _viewers.Contains(IndexViewer.SearchLocations) ||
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
        var isWindowsFailure = false;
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
                    Remember(() => $"Couldn't list the drives: {error.Message}");
                }
                break;
            case IndexOutcome<IndexStatus>.Failed { Failure: var problem }:
                failure = problem.Message;
                if (problem.Kind is IndexFailureKind.Unavailable or IndexFailureKind.TimedOut)
                {
                    (health, var reason) = await ReadServiceAsync(cancellationToken);
                    if (reason is not null)
                    {
                        failure = reason;
                        isWindowsFailure = true;
                    }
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
                break;
            default:
                throw new InvalidOperationException("An index outcome is either available or failed.");
        }
        cancellationToken.ThrowIfCancellationRequested();
        if (read != _reads)
            return;

        var changed = health != IndexServiceHealth.Answering &&
            (health != Health || failure != _failure || isWindowsFailure != _isWindowsFailure);
        var recovered = health == IndexServiceHealth.Answering && Health != IndexServiceHealth.Answering;
        Health = health;
        _status = status;
        _failure = failure;
        _isWindowsFailure = isWindowsFailure;
        if (changed)
            Remember(() => FailureText.Length == 0 ? Headline : Strings.Format("index", "headline_reason", Headline, FailureText));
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
            return (IndexServiceHealth.Unreadable, error.Message);
        }
    }

    private void ShowDrives(IndexStatus? status, IReadOnlyList<string> windowsDrives)
    {
        if (status is null)
        {
            Drives = [];
            _missingDrives = [];
            return;
        }

        var rows = status.Volumes.Select(Row)
            .Concat(status.ExcludedMounts.Select(mounts =>
                new IndexDriveRow(NameOf(mounts, Strings.Get("index", "a_drive")), IndexDriveState.LeftOut, null)))
            .OrderBy(row => row.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var known = status.Volumes.SelectMany(volume => volume.Mounts).Concat(status.ExcludedMounts.SelectMany(mounts => mounts))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        _missingDrives = windowsDrives.Where(root => !known.Contains(root)).ToArray();
        if (!rows.SequenceEqual(Drives))
            Drives = rows;
    }

    private static IndexDriveRow Row(IndexVolume volume)
    {
        var name = NameOf(volume.Mounts, volume.Id);
        return (StateOf(volume.Phase), volume.Phase) switch
        {
            (IndexDriveState.Indexed, _) => new(name, IndexDriveState.Indexed, volume.Entries) { MetadataPending = volume.MetadataPending },
            (IndexDriveState.Indexing, _) => new(name, IndexDriveState.Indexing, volume.Entries) { Build = volume.Build },
            (IndexDriveState.NotUpdating, _) => new(name, IndexDriveState.NotUpdating, volume.Entries),
            (_, "Failed") => new(name, IndexDriveState.NotIndexed, null) { Reason = volume.FailureReason },
            (_, var phase) => new(name, IndexDriveState.NotIndexed, volume.Entries) { UnknownPhase = phase }
        };
    }

    /// <summary>A volume's index phase, as the service names it, as the state the window words: a failed or unknown
    /// phase is not indexed.</summary>
    internal static IndexDriveState StateOf(string phase) => phase switch
    {
        "Live" or "Snapshot" => IndexDriveState.Indexed,
        "Bootstrapping" or "Rescanning" => IndexDriveState.Indexing,
        "Offline" => IndexDriveState.NotUpdating,
        _ => IndexDriveState.NotIndexed
    };

    private static string NameOf(IReadOnlyList<string> mounts, string fallback) => mounts.Count == 0 ? fallback : string.Join("; ", mounts);

    /// <summary>Runs the fix that fits the service's state, then waits for the service to answer.</summary>
    internal async Task RunFixAsync()
    {
        var fix = Fix;
        if (fix == IndexFix.None || IsFixing)
            return;
        _fixRun = fix;
        ShowFix(FixStep.Running);
        var run = await (fix == IndexFix.TurnOn ? _source.TurnOnServiceAsync() : _source.StartServiceAsync());
        switch (run)
        {
            case ElevatedRun.Refused:
                ShowFix(FixStep.Refused);
                return;
            case not ElevatedRun.Done:
                _fixFailure = run;
                ShowFix(FixStep.Failed);
                Remember(() => FixMessage);
                return;
        }

        ShowFix(FixStep.Waiting);
        var deadline = DateTime.UtcNow + FixWait;
        while (true)
        {
            await RefreshAsync();
            if (Health == IndexServiceHealth.Answering)
            {
                ShowFix(FixStep.None);
                return;
            }
            if (DateTime.UtcNow >= deadline)
            {
                ShowFix(FixStep.NoResponse);
                Remember(() => FixMessage);
                return;
            }
            await Task.Delay(FixPoll);
        }
    }

    private void ShowFix(FixStep step)
    {
        _fixStep = step;
        PropertyChanged?.Invoke(this, new(string.Empty));
    }

    /// <summary>Keeps an error for the report, worded in English as the report is.</summary>
    private void Remember(Func<string> error)
    {
        _errors.Add($"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  {Strings.InEnglish(error)}");
        if (_errors.Count > ErrorLimit)
            _errors.RemoveAt(0);
    }

    /// <summary>
    /// The state of the service and its drives as text to paste into a bug report, from the latest read. It is English
    /// in every language, as gozler's report is, because a bug report quotes it; the page follows the language.
    /// </summary>
    internal string Report() => Strings.InEnglish(WordReport);

    private string WordReport()
    {
        var text = new StringBuilder();
        text.AppendLine($"pSyCo index report, {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        text.AppendLine($"pSyCo {Syno.SyCo.Models.ReleaseVersion.RunningText}, index protocol {IndexClient.ProtocolVersion}");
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
                text.AppendLine($"  {row.Name.PadRight(width)}  {row.StateText}{(row.Count is { } count ? ", " + Strings.FormatCount("index", "entries", (long)count) : "")}");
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

/// <summary>Where the window's fix of the index service stands, from the person's click to its end.</summary>
internal enum FixStep
{
    None,
    Running,

    /// <summary>The commands ran; the window waits for the service to answer.</summary>
    Waiting,
    Refused,
    Failed,

    /// <summary>The service did not answer in time after the commands ran.</summary>
    NoResponse
}

/// <summary>A surface that shows <see cref="IndexHealth"/>. The Drives and service task counts only while the Settings page shows.</summary>
internal enum IndexViewer
{
    SettingsPage,
    DrivesTask,
    SearchFailure,

    /// <summary>Search's filter pane, whose Location list names the index's volumes and their states.</summary>
    SearchLocations
}
