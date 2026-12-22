using System.Collections.Immutable;
using System.Diagnostics;
using Syno.Index;
using Syno.SyCo.Models;
using Syno.SyCo.Services;
using Syno.SyCo.Services.Storage;

namespace Syno.SyCo.ViewModels;

/// <summary>
/// The warnings about writing. The index service watches the limits of the settings while this waits for its answer.
/// One thing gets one warning: a file or folder that crosses two limits warns once, everything but a drive warns at most
/// once a day, and a drive warns again only after its week was back under the limit. The settings file keeps what
/// the person was told, so a restart repeats none of it.
/// </summary>
internal sealed class WriteWarnings
{
    // The service reads the drives every 5 minutes. After two reads, a drive that it has not reported is under its limit.
    private static readonly TimeSpan DriveReads = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan RetryInterval = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan Quiet = TimeSpan.FromDays(1);

    private readonly Func<WriteLimits, WritePosition, CancellationToken, Task<IndexOutcome<WriteEvents>>> _wait;
    private readonly PreferencesFile _preferences;
    private readonly TimeProvider _clock;
    private readonly Func<bool> _isWindowSeen;
    // The first one shows; the others wait for it to close.
    private readonly List<WriteWarning> _warnings = [];
    // The subject of the shown warning, once the person could see it.
    private string? _seen;
    private readonly HashSet<string> _drivesOver = new(StringComparer.OrdinalIgnoreCase);
    private ImmutableDictionary<string, DateTimeOffset> _warned;
    private WarningLimits _limits;
    private CancellationTokenSource? _watching;
    // Until the service has read the drives, a drive that warned before and is reported is still over its limit. A
    // cancelled one waits for the service to answer again.
    private CancellationTokenSource? _readingDrives;

    /// <param name="isWindowSeen">Whether the window that shows <see cref="Current"/> is on the screen, not hidden or minimized.</param>
    internal WriteWarnings(IndexClient index, PreferencesFile preferences, Func<bool> isWindowSeen)
        : this((limits, after, token) => index.WaitForWritesAsync(limits, after, ConnectTimeout, token), preferences,
            isWindowSeen, TimeProvider.System) { }

    internal WriteWarnings(Func<WriteLimits, WritePosition, CancellationToken, Task<IndexOutcome<WriteEvents>>> wait,
        PreferencesFile preferences, Func<bool> isWindowSeen, TimeProvider clock)
    {
        _wait = wait;
        _preferences = preferences;
        _isWindowSeen = isWindowSeen;
        _clock = clock;
        _warned = preferences.Current.WarnedWrites;
        _limits = preferences.Current.Warnings;
        preferences.Changed += OnPreferencesChanged;
    }

    /// <summary>Raised when <see cref="Current"/> is another warning or has new figures.</summary>
    internal event Action? Changed;

    /// <summary>Raised with each new warning, also one that waits for another to close.</summary>
    internal event Action<WriteWarning>? Arrived;

    internal WriteWarning? Current => _warnings.FirstOrDefault();

    /// <summary>Watches the limits from now on, and again from the start when the person changes them.</summary>
    internal void Start()
    {
        Stop();
        var limits = ToIndex(_limits);
        if (limits.IsOff)
            return;
        _watching = new CancellationTokenSource();
        _ = Work.ObserveAsync(WatchAsync(limits, _watching.Token));
    }

    /// <summary>Closes a warning; the next one then shows.</summary>
    internal void Dismiss(WriteWarning warning)
    {
        // New figures replace a warning, so its subject finds it.
        var index = _warnings.FindIndex(other => other.Subject == warning.Subject);
        if (index < 0)
            return;
        _warnings.RemoveAt(index);
        if (index > 0)
            return;
        _seen = null;
        NoteSeen();
        Changed?.Invoke();
    }

    /// <summary>
    /// Remembers the shown warning once the person can see it; the window calls this when it comes on the screen. A
    /// warning that nobody saw is not remembered, so it comes again after a restart.
    /// </summary>
    internal void NoteSeen()
    {
        if (Current is not { } warning || warning.Subject == _seen || !_isWindowSeen())
            return;
        _seen = warning.Subject;
        Remember(warning);
    }

    /// <summary>The person was told of <paramref name="warning"/>, so its subject stays quiet.</summary>
    internal void Remember(WriteWarning warning)
    {
        var now = _clock.GetUtcNow();
        SetWarned(_warned.RemoveRange(_warned.Where(known => !WriteWarning.IsDrive(known.Key) && !IsRecent(known.Value, now))
            .Select(static known => known.Key)).SetItems(warning.Covers.Select(subject => KeyValuePair.Create(subject, now))));
    }

    internal void Close()
    {
        _preferences.Changed -= OnPreferencesChanged;
        Stop();
    }

    private void Stop()
    {
        _watching?.Cancel();
        _watching = null;
        _readingDrives?.Cancel();
        _readingDrives = null;
    }

    private void OnPreferencesChanged()
    {
        if (_preferences.Current.Warnings == _limits)
            return;
        _limits = _preferences.Current.Warnings;
        Start();
    }

    private static WriteLimits ToIndex(WarningLimits limits)
    {
        return new(FileWrites: Count(limits.FileWrites), FileBytes: Bytes(limits.FileGibibytes), FolderBytes: Bytes(limits.FolderGibibytes),
            ProgramBytes: Bytes(limits.ProgramGibibytes), DriveWeeks: Count(limits.DriveWeeks), limits.CopiedIntoItself);

        static uint? Count(WarningLimit limit) => limit.IsOn ? (uint)limit.Value : null;
        static ulong? Bytes(WarningLimit limit) => limit.IsOn ? (ulong)limit.Value << 30 : null;
    }

    private async Task WatchAsync(WriteLimits limits, CancellationToken cancellationToken)
    {
        var position = default(WritePosition);
        try
        {
            while (true)
            {
                var outcome = await _wait(limits, position, cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                if (outcome is not IndexOutcome<WriteEvents>.Available { Value: var reply })
                {
                    // Settings says why the service does not answer; here it only means that no warning can come yet,
                    // and that a drive that is not reported can still be over its limit.
                    _ = _readingDrives?.CancelAsync();
                    await Task.Delay(RetryInterval, _clock, cancellationToken);
                    continue;
                }
                var isNewRun = reply.Position.Run != position.Run;
                if (isNewRun)
                    _drivesOver.Clear();
                if (limits.DriveWeeks is not null && (isNewRun || _readingDrives is { IsCancellationRequested: true }))
                    _ = Work.ObserveAsync(AwaitDriveReadsAsync(cancellationToken));
                position = reply.Position;
                Take(reply.Events);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    /// <summary>Waits until the service has read the drives, then forgets the drives that are back under their limit.</summary>
    private async Task AwaitDriveReadsAsync(CancellationToken cancellationToken)
    {
        _ = _readingDrives?.CancelAsync();
        var reading = _readingDrives = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        try
        {
            await Task.Delay(DriveReads, _clock, reading.Token);
        }
        catch (OperationCanceledException) when (reading.IsCancellationRequested)
        {
        }
        // The watch ended, or the service stopped answering or started again meanwhile.
        if (reading.IsCancellationRequested)
            return;
        _readingDrives = null;
        var under = _warned.Keys.Where(subject => WriteWarning.IsDrive(subject) && !_drivesOver.Contains(subject)).ToArray();
        if (under.Length > 0)
            SetWarned(_warned.RemoveRange(under));
    }

    private void Take(IReadOnlyList<WriteEvent> events)
    {
        // A file covers its folder, so the folder's event comes after it.
        foreach (var warning in events.Where(static item => !IsOwnWriting(item))
            .OrderBy(static item => item is WriteEvent.FolderBytes).Select(static item => new WriteWarning(item)))
        {
            if (WriteWarning.IsDrive(warning.Subject))
                _drivesOver.Add(warning.Subject);
            var shown = _warnings.FindIndex(other => other.Covers.Contains(warning.Subject, StringComparer.OrdinalIgnoreCase));
            if (shown >= 0)
            {
                if (_warnings[shown].Cause.GetType() != warning.Cause.GetType())
                    continue;
                _warnings[shown] = warning;
                if (shown == 0)
                    Changed?.Invoke();
                continue;
            }
            if (IsQuiet(warning.Subject))
                continue;
            _warnings.Add(warning);
            if (_warnings.Count == 1)
            {
                NoteSeen();
                Changed?.Invoke();
            }
            Arrived?.Invoke(warning);
        }
    }

    // The person started pSyCo's copies, so their size is no news. The service gives only the program's file name when it
    // may not tell this user where the program is.
    private static bool IsOwnWriting(WriteEvent item) => item is WriteEvent.ProgramBytes program &&
        Environment.ProcessPath is { } own &&
        program.Path.Equals(Path.IsPathFullyQualified(program.Path) ? own : Path.GetFileName(own), StringComparison.OrdinalIgnoreCase);

    // After the service has read the drives, it reports a drive only when the drive crossed its limit again.
    private bool IsQuiet(string subject) => _warned.TryGetValue(subject, out var warned) &&
        (WriteWarning.IsDrive(subject) ? _readingDrives is not null : IsRecent(warned, _clock.GetUtcNow()));

    // A time in the future comes from a clock that was set back, and must not keep a subject quiet for long.
    private static bool IsRecent(DateTimeOffset warned, DateTimeOffset now) => now - warned is var passed && passed >= TimeSpan.Zero && passed < Quiet;

    private void SetWarned(ImmutableDictionary<string, DateTimeOffset> warned)
    {
        _warned = warned;
        _ = SaveAsync();
    }

    private async Task SaveAsync()
    {
        try
        {
            await _preferences.UpdateAsync(current => current with { WarnedWrites = _warned });
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // This run still knows what warned; only the next one can repeat a warning.
            Trace.TraceWarning("Unable to save what warned about writing: {0}", error);
        }
    }
}
