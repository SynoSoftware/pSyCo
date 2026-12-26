using System.Text.Json.Nodes;
using Syno.Index;
using Syno.SyCo;
using Syno.SyCo.Models;
using Syno.SyCo.Services.Storage;
using Syno.SyCo.ViewModels;

/// <summary>
/// One thing warns once, also after a restart, and a drive warns again only after its week was back under the limit. The
/// index service is a fake, so no check needs gozlerd or a worn drive.
/// </summary>
static class WriteWarningsChecks
{
    private const string Log = @"C:\Sync\sync.log";
    private static readonly WriteEvent.DriveWeek First = Drive("First", @"C:\");
    private static readonly WriteEvent.DriveWeek Second = Drive("Second", @"D:\");

    internal static async Task CheckAsync()
    {
        var root = Directory.CreateTempSubdirectory("pSyCo-Warnings-");
        try
        {
            await CheckEntriesAsync(root.CreateSubdirectory("entries").FullName);
            await CheckDrivesAsync(root.CreateSubdirectory("drives").FullName);
            await CheckUnseenAsync(root.CreateSubdirectory("unseen").FullName);
            await CheckOutageAsync(root.CreateSubdirectory("outage").FullName);
            await CheckOwnWritingAsync(root.CreateSubdirectory("own").FullName);
            await CheckLimitsAsync(root.CreateSubdirectory("limits").FullName);
            await CheckEditedFileAsync(root.CreateSubdirectory("edited").FullName);
        }
        finally
        {
            root.Delete(recursive: true);
        }
        CheckHealthRows();
    }

    private static async Task CheckEntriesAsync(string folder)
    {
        var clock = new ManualClock();
        var file = await PreferencesFile.OpenAsync(folder);
        var service = new Service();
        var arrived = new List<WriteWarning>();
        var warnings = Watch(service, file, clock, arrived);
        service.Answer(1, 1);

        service.Answer(1, 4, new WriteEvent.FolderBytes(@"C:\Sync", 20, false), new WriteEvent.FileWrites(Log, 4210, false),
            new WriteEvent.FileBytes(Log, 30, false));
        Check(arrived.Count == 1 && warnings.Current is { Cause: WriteEvent.FileWrites, Message: var text } &&
            text.Contains("sync.log") && text.Contains($"{4210:N0}"),
            "A file that crossed two limits, or the folder it is in, gave a second warning.");

        service.Answer(1, 5, new WriteEvent.FileWrites(Log, 5000, false), new WriteEvent.ProgramBytes(@"C:\Tools\sync.exe", 40));
        Check(arrived.Count == 2 && warnings.Current?.Message.Contains($"{5000:N0}") == true,
            "New figures of a shown warning gave another warning instead of updating it.");
        warnings.Dismiss(arrived[0]);
        Check(warnings.Current?.Cause is WriteEvent.ProgramBytes, "Closing a warning did not show the one that waited.");
        warnings.Close();

        await SavedAsync(file);
        clock.Advance(TimeSpan.FromHours(1));
        file = await PreferencesFile.OpenAsync(folder);
        service = new Service();
        arrived.Clear();
        warnings = Watch(service, file, clock, arrived);
        service.Answer(2, 1);
        service.Answer(2, 2, new WriteEvent.FileWrites(Log, 4210, false));
        Check(arrived.Count == 0, "A restart repeated the warning about a file within a day.");
        clock.Advance(TimeSpan.FromDays(1));
        service.Answer(2, 3, new WriteEvent.FileWrites(Log, 4210, false));
        Check(arrived.Count == 1, "A file that is still written a day later did not warn again.");
        warnings.Close();
    }

    private static async Task CheckDrivesAsync(string folder)
    {
        var clock = new ManualClock();
        var file = await PreferencesFile.OpenAsync(folder);
        var service = new Service();
        var arrived = new List<WriteWarning>();
        var warnings = Watch(service, file, clock, arrived);
        service.Answer(1, 1, First, Second);
        warnings.Dismiss(arrived[0]);
        Check(arrived.Count == 2, "Two drives over their limit did not give two warnings.");
        Check(arrived[0].Action is StartAction.Search { Text: "startwith:\"C:\\\"", SortKey: SearchSortKey.Written, Descending: true },
            "Show of a drive did not list its most written files.");
        warnings.Close();
        await SavedAsync(file);

        // Two weeks later the first drive is still over its limit and the second is not.
        clock.Advance(TimeSpan.FromDays(14));
        file = await PreferencesFile.OpenAsync(folder);
        service = new Service();
        arrived.Clear();
        warnings = Watch(service, file, clock, arrived);
        service.Answer(2, 1);
        service.Answer(2, 2, First);
        Check(arrived.Count == 0, "A restart repeated the warning about a drive that never went under its limit.");
        clock.Advance(TimeSpan.FromMinutes(10));
        await UntilAsync(() => file.Current.WarnedWrites.Count == 1, "A drive back under its limit was not forgotten.");
        service.Answer(2, 3, Second);
        Check(arrived is [{ Cause: WriteEvent.DriveWeek { Model: "Second" } }],
            "A drive that crossed its limit again after it was under it did not warn.");
        warnings.Dismiss(arrived[0]);
        service.Answer(2, 4, First);
        Check(arrived.Count == 2, "A drive that the service reported again, after it read the drives, did not warn.");
        warnings.Close();
    }

    /// <summary>A warning in a window that nobody saw comes again after a restart; one that was seen does not.</summary>
    private static async Task CheckUnseenAsync(string folder)
    {
        var clock = new ManualClock();
        var file = await PreferencesFile.OpenAsync(folder);
        var service = new Service();
        var warnings = Watch(service, file, clock, [], static () => false);
        service.Answer(1, 1, First);
        warnings.NoteSeen();
        warnings.Close();
        await SavedAsync(file);
        Check(file.Current.WarnedWrites.IsEmpty, "A warning that nobody could see was remembered as told.");

        file = await PreferencesFile.OpenAsync(folder);
        service = new Service();
        var arrived = new List<WriteWarning>();
        var isSeen = false;
        warnings = Watch(service, file, clock, arrived, () => isSeen);
        service.Answer(2, 1, First);
        Check(arrived.Count == 1, "A warning that nobody saw did not come again after a restart.");
        isSeen = true;
        warnings.NoteSeen();
        warnings.Close();
        await SavedAsync(file);
        Check(file.Current.WarnedWrites.Count == 1, "A warning was not remembered when its window came on the screen.");
    }

    /// <summary>The time in which the service does not answer says nothing about the drives.</summary>
    private static async Task CheckOutageAsync(string folder)
    {
        var clock = new ManualClock();
        var file = await PreferencesFile.OpenAsync(folder);
        var service = new Service();
        var arrived = new List<WriteWarning>();
        var warnings = Watch(service, file, clock, arrived);
        service.Answer(1, 1, First);
        warnings.Close();
        await SavedAsync(file);

        file = await PreferencesFile.OpenAsync(folder);
        service = new Service();
        arrived.Clear();
        warnings = Watch(service, file, clock, arrived);
        service.Answer(2, 1);
        service.Fail();
        clock.Advance(TimeSpan.FromMinutes(30));
        await UntilAsync(() => service.IsHolding, "The service was not asked again after it failed.");
        service.Answer(3, 1, First);
        Check(arrived.Count == 0, "A drive over its limit warned again after the service came back.");
        warnings.Close();
    }

    private static async Task CheckOwnWritingAsync(string folder)
    {
        var own = Environment.ProcessPath!;
        var service = new Service();
        var arrived = new List<WriteWarning>();
        var warnings = Watch(service, await PreferencesFile.OpenAsync(folder), new ManualClock(), arrived);
        service.Answer(1, 1);
        service.Answer(1, 2, new WriteEvent.ProgramBytes(own, 40), new WriteEvent.ProgramBytes(Path.GetFileName(own), 40));
        Check(arrived.Count == 0, "pSyCo warned about its own copies.");
        service.Answer(1, 3, new WriteEvent.ProgramBytes(@"C:\Tools\" + Path.GetFileName(own), 40));
        Check(arrived.Count == 1, "Another program with pSyCo's file name did not warn.");
        warnings.Close();
    }

    private static async Task CheckLimitsAsync(string folder)
    {
        var file = await PreferencesFile.OpenAsync(folder);
        var service = new Service();
        var warnings = Watch(service, file, new ManualClock(), []);
        service.Answer(1, 7);
        Check(service is { After: { Run: 1, Number: 7 }, Limits: { DriveWeeks: 10, FileWrites: 3600, CopiedIntoItself: true, ProgramBytes: null } },
            "The next request did not start after the last answer, or a default limit is wrong.");
        await file.UpdateAsync(current => current with
        {
            Warnings = current.Warnings with { ProgramGibibytes = new(true, 8) }
        });
        Check(service is { After.Run: 0, Limits.ProgramBytes: 8UL << 30 }, "A changed limit was not watched from the start.");
        var restarted = await PreferencesFile.OpenAsync(folder);
        Check(restarted.Current.Warnings == file.Current.Warnings, "A changed limit did not survive a restart.");
        warnings.Close();
    }

    private static async Task CheckEditedFileAsync(string folder)
    {
        var path = Path.Join(folder, "settings.json");
        await File.WriteAllTextAsync(path, """
            { "warnings": { "driveWeeks": { "on": false, "value": 0 }, "fileWrites": 5, "copiedIntoItself": false },
              "warnedWrites": { "entry|C:\\a": "yesterday" } }
            """);
        var file = await PreferencesFile.OpenAsync(folder);
        Check(file.LoadError is null && file.Current.WarnedWrites.IsEmpty && file.Current.Warnings is
            {
                DriveWeeks: { IsOn: false, Value: 10 }, FileWrites: { IsOn: true, Value: 3600 }, CopiedIntoItself: false
            },
            "A limit that cannot be read did not fall back alone.");
        await file.UpdateAsync(current => current with { ShowKeyBar = false });
        Check((await PreferencesFile.OpenAsync(folder)).LoadError is null && JsonNode.Parse(await File.ReadAllTextAsync(path)) is not null,
            "A settings file with a limit that could not be read did not load again after a save.");
    }

    private static void CheckHealthRows()
    {
        var worn = DriveHealthRow.Of(new("Old", [@"E:\"], 17, 104, 611UL << 40, null, null));
        Check(worn is { Letters: "E:", IsPastRating: true, RatingText.Length: > 0 } && worn.UsedText.Contains("104") &&
            worn.WrittenText.Contains("611"),
            "A drive past its rated life did not show its figures and its warning.");
        var sata = DriveHealthRow.Of(new("Disk", [@"G:\", @"F:\"], 11, null, null, DriveUnread.UnsupportedBus, null));
        Check(sata is { Letters: "F:, G:", IsPastRating: false, UsedText: "Not reported" } && sata.UsedTip!.Contains("SATA"),
            "A drive without figures did not say why it has none.");
    }

    private static WriteWarnings Watch(Service service, PreferencesFile file, TimeProvider clock, List<WriteWarning> arrived,
        Func<bool>? isWindowSeen = null)
    {
        var warnings = new WriteWarnings(service.WaitAsync, file, isWindowSeen ?? (static () => true), clock);
        warnings.Arrived += arrived.Add;
        warnings.Start();
        return warnings;
    }

    // The file saves in order, so this waits for the saves before it.
    private static Task SavedAsync(PreferencesFile file) => file.UpdateAsync(static current => current);

    private static WriteEvent.DriveWeek Drive(string model, string mount) => new(model, [mount], 1UL << 41, TimeSpan.FromDays(7), 11.4);

    private static async Task UntilAsync(Func<bool> condition, string failure)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!condition())
        {
            Check(!deadline.IsCancellationRequested, failure);
            await Task.Delay(1);
        }
    }

    private static void Check(bool condition, string failure)
    {
        if (!condition)
            throw new InvalidOperationException(failure);
    }

    /// <summary>Holds one request, as gozlerd does. An answer runs the waiting code before it returns.</summary>
    private sealed class Service
    {
        private TaskCompletionSource<IndexOutcome<WriteEvents>>? _held;

        internal WriteLimits? Limits { get; private set; }
        internal WritePosition After { get; private set; }
        internal bool IsHolding => _held is { Task.IsCompleted: false };

        internal Task<IndexOutcome<WriteEvents>> WaitAsync(WriteLimits limits, WritePosition after, CancellationToken cancellationToken)
        {
            Limits = limits;
            After = after;
            var held = _held = new TaskCompletionSource<IndexOutcome<WriteEvents>>();
            cancellationToken.Register(() => held.TrySetCanceled(cancellationToken));
            return held.Task;
        }

        internal void Answer(ulong run, ulong number, params WriteEvent[] events) =>
            _held!.SetResult(new IndexOutcome<WriteEvents>.Available(new(new(run, number), events)));

        internal void Fail() =>
            _held!.SetResult(new IndexOutcome<WriteEvents>.Failed(new(IndexFailureKind.Unavailable, "The service stopped.")));
    }

    private sealed class ManualClock : TimeProvider
    {
        // The watch starts and ends its timers on threads of its own.
        private readonly Lock _gate = new();
        private readonly List<ManualTimer> _timers = [];
        private DateTimeOffset _now = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => _now;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new ManualTimer(this, () => callback(state), _now + dueTime);
            lock (_gate)
                _timers.Add(timer);
            return timer;
        }

        internal void Advance(TimeSpan time)
        {
            _now += time;
            ManualTimer[] due;
            lock (_gate)
                due = [.. _timers.Where(timer => timer.Due <= _now)];
            foreach (var timer in due)
            {
                if (Remove(timer))
                    timer.Fire();
            }
        }

        private bool Remove(ManualTimer timer)
        {
            lock (_gate)
                return _timers.Remove(timer);
        }

        private sealed class ManualTimer(ManualClock clock, Action fire, DateTimeOffset due) : ITimer
        {
            internal DateTimeOffset Due { get; } = due;
            internal void Fire() => fire();
            public bool Change(TimeSpan dueTime, TimeSpan period) => false;
            public void Dispose() => clock.Remove(this);

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }
}
