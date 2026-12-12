using Syno.Index;
using Syno.SyCo;
using Syno.SyCo.Services.Desktop;
using Syno.SyCo.ViewModels;

/// <summary>What Drives and service and Search's failure state show for each state of the index service, from a fake
/// source, so no check needs gozlerd, Windows' services or the person's drives.</summary>
static class IndexHealthChecks
{
    internal static async Task CheckAsync()
    {
        var source = new FakeSource();
        var health = new IndexHealth(source);

        source.Status = Unavailable();
        source.Service = IndexServiceState.NotInstalled;
        await health.RefreshAsync();
        Require(health.Health == IndexServiceHealth.NotInstalled && !health.HasFix &&
                health.Headline.Contains("isn't installed") && health.Detail.Contains("Install Gozler"),
            "A missing service was not named, or it offered a fix the window cannot run.");
        Require(health.Drives.Count == 0 && health.DriveSummary.Contains("doesn't answer"),
            "The drive list did not say why it is empty while the service does not answer.");

        source.Service = IndexServiceState.Disabled;
        await health.RefreshAsync();
        Require(health.Fix == IndexFix.TurnOn && health.FixCaption == "Turn on" && health.FixTooltip.Contains("permission"),
            "A disabled service did not offer Turn on with a tooltip that says Windows asks for permission.");

        source.Status = new IndexOutcome<IndexStatus>.Failed(new(IndexFailureKind.Incompatible, "Protocol 21 is not served."));
        await health.RefreshAsync();
        Require(health.Health == IndexServiceHealth.OtherVersion && !health.HasFix &&
                health.Detail.Contains(IndexClient.ProtocolVersion.ToString()) && health.Detail.Contains("Protocol 21 is not served."),
            "A service of another version did not give this window's protocol and the service's own words.");

        source.Status = Unavailable();
        source.Service = IndexServiceState.Stopped;
        await health.RefreshAsync();
        Require(health.Health == IndexServiceHealth.Stopped && health.Fix == IndexFix.Start && health.FixCaption == "Start" &&
                health.Headline.Contains("stopped") && health.CanFix,
            "A stopped service did not offer Start.");
        Require(source.Starts == 0, "A fix ran without the person's click.");

        source.Start = new ElevatedRun.Refused();
        await health.RunFixAsync();
        Require(source.Starts == 1 && !health.IsFixing && health.FixMessage == "Permission wasn't granted." &&
                health.Health == IndexServiceHealth.Stopped,
            "A refused permission prompt was not reported, or the state changed without the service.");

        source.Start = new ElevatedRun.Failed("The service cannot be started, either because it is disabled.");
        await health.RunFixAsync();
        Require(health.FixMessage.StartsWith("Couldn't start the service.") && health.FixMessage.Contains("because it is disabled") &&
                health.Report().Contains("because it is disabled"),
            "A failed Start did not report Windows' reason, or the report left it out of the last errors.");

        var recovered = 0;
        health.Recovered += () => recovered++;
        source.Start = new ElevatedRun.Done();
        source.AfterStart = Answering(PartialDrives());
        source.Drives = [@"C:\", @"D:\", @"E:\", @"F:\", @"G:\"];
        await health.RunFixAsync();
        Require(source.Starts == 3 && health.Health == IndexServiceHealth.Answering && !health.IsFixing &&
                health.FixMessage.Length == 0 && recovered == 1,
            "A Start that brought the service back did not end the fix, or a failed search was not told to run again.");

        Require(health.Drives.Count == 4 &&
                health.Drives.Single(row => row.Name == @"C:\") is { State: IndexDriveState.Indexed } indexed &&
                indexed.Entries == $"{1204:N0} entries" &&
                health.Drives.Single(row => row.Name == @"D:\") is { State: IndexDriveState.Indexing, StateText: "Indexing: 42%" } &&
                health.Drives.Single(row => row.Name == @"E:\").State == IndexDriveState.LeftOut &&
                health.Drives.Single(row => row.Name == @"H:\") is { State: IndexDriveState.NotIndexed } failed &&
                failed.StateText.Contains("the journal is gone"),
            "A drive was missing, or an indexed, indexing, left-out or failed drive showed another state.");
        Require(health.DriveSummary == @"Showing 4 of 6 drives. 2 drives are not indexed yet: F:\, G:\",
            $"A partial drive list did not name the drives it lacks: \"{health.DriveSummary}\".");
        var report = health.Report();
        Require(report.Contains(@"F:\") && report.Contains($"{1204:N0} entries") && report.Contains("gozlerd 0.5.0") &&
                report.Contains("Indexing: 42%"),
            "The report left out the service's version, a drive or a drive's state.");

        source.Status = Answering(PartialDrives());
        source.DrivesFail = true;
        await health.RefreshAsync();
        Require(health.Drives.Count == 4 && health.DriveSummary == "4 drives." && health.Report().Contains("Couldn't list the drives"),
            "When Windows could not list its drives, the service's drives were hidden or the error was not kept.");
        CheckReportStaysEnglish(health);

        var reads = source.StatusReads;
        health.SetViewing(IndexViewer.DrivesTask, true);
        Require(source.StatusReads == reads, "The Drives and service task read the service while Settings was hidden.");
        health.SetViewing(IndexViewer.DrivesTask, false);
    }

    /// <summary>
    /// The report is English in every shipped language, because a bug report quotes it, while the page follows the
    /// language. Its first line holds the time, so the lines after it are compared.
    /// </summary>
    private static void CheckReportStaysEnglish(IndexHealth health)
    {
        var english = health.Report().Split('\n')[1..];
        var headline = health.Headline;
        try
        {
            foreach (var language in Strings.Languages.Where(static language => language != Strings.English))
            {
                Strings.Apply(language);
                Require(Strings.Language == language && health.Report().Split('\n')[1..].SequenceEqual(english),
                    $"The index service report followed the language {language} instead of staying English.");
                Require(health.Headline != headline, $"The index service page did not follow the language {language}.");
            }
        }
        finally
        {
            Strings.Apply(Strings.English);
        }
    }

    private static IndexOutcome<IndexStatus> Unavailable() =>
        new IndexOutcome<IndexStatus>.Failed(new(IndexFailureKind.Unavailable, "The pipe does not exist."));

    private static IndexOutcome<IndexStatus> Answering(IndexStatus status) => new IndexOutcome<IndexStatus>.Available(status);

    private static IndexStatus PartialDrives() => new()
    {
        Server = "gozlerd 0.5.0",
        Ready = true,
        Visibility = IndexVisibility.EveryFile,
        Volumes =
        [
            Volume(@"C:\", "Live", entries: 1204),
            Volume(@"D:\", "Bootstrapping", entries: null) with { Build = new(false, 500, 42) },
            Volume(@"H:\", "Failed", entries: null) with { FailureReason = "the journal is gone" },
        ],
        ExcludedMounts = [[@"E:\"]]
    };

    private static IndexVolume Volume(string mount, string phase, ulong? entries) => new()
    {
        Id = $@"\\?\Volume{{{mount[0]}}}\",
        Mounts = [mount],
        Phase = phase,
        MetadataPending = false,
        UnreadFolders = 0,
        Entries = entries
    };

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    private sealed class FakeSource : IIndexHealthSource
    {
        internal IndexOutcome<IndexStatus> Status { get; set; } = Unavailable();
        internal IndexOutcome<IndexStatus>? AfterStart { get; set; }
        internal IndexServiceState Service { get; set; }
        internal IReadOnlyList<string> Drives { get; set; } = [];
        internal bool DrivesFail { get; set; }
        internal ElevatedRun Start { get; set; } = new ElevatedRun.Done();
        internal int Starts { get; private set; }
        internal int StatusReads { get; private set; }

        public Task<IndexOutcome<IndexStatus>> ReadStatusAsync(CancellationToken cancellationToken)
        {
            StatusReads++;
            return Task.FromResult(Status);
        }

        public Task<IndexServiceState> ReadServiceAsync(CancellationToken cancellationToken) => Task.FromResult(Service);

        public Task<IReadOnlyList<string>> ReadFixedDrivesAsync(CancellationToken cancellationToken) =>
            DrivesFail ? Task.FromException<IReadOnlyList<string>>(new IOException("The device is not ready.")) : Task.FromResult(Drives);

        public Task<ElevatedRun> StartServiceAsync()
        {
            Starts++;
            if (Start is ElevatedRun.Done && AfterStart is { } answering)
                Status = answering;
            return Task.FromResult(Start);
        }

        public Task<ElevatedRun> TurnOnServiceAsync() => StartServiceAsync();
    }
}
