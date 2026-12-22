using System.Net;
using System.Text;
using Syno.SyCo.Models;
using Syno.SyCo.Services.Storage;
using Syno.SyCo.ViewModels;

/// <summary>
/// Check for updates offers only a newer release on pSyCo's own GitHub page, compares versions number by number, and
/// never reports a failed or unreadable answer as up to date. A fake reply source stands in for GitHub.
/// </summary>
static class UpdateCheckChecks
{
    private static readonly ReleaseVersion Running = ReleaseVersion.TryParse("1.3.2")!;

    internal static async Task CheckAsync()
    {
        CheckVersions();
        await CheckRepliesAsync();
        await CheckFailuresAsync();
        CheckAutomaticInterval();
        var root = Directory.CreateTempSubdirectory("pSyCo-Updates-");
        try
        {
            await CheckSavedFactsAsync(root.FullName);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    private static void CheckVersions()
    {
        Check(Parse("1.10.0").IsNewerThan(Parse("1.9.3")), "1.10.0 was not newer than 1.9.3.");
        Check(Parse("v1.4").CompareTo(Parse("1.4.0")) == 0, "A missing number did not count as 0.");
        Check(Parse("2").IsNewerThan(Parse("1.99.99")), "A higher first number was not newer.");
        Check(ReleaseVersion.TryParse("1.4.0-beta") is null && ReleaseVersion.TryParse("nightly") is null &&
            ReleaseVersion.TryParse("1..2") is null && ReleaseVersion.TryParse("1.2.3.4.5") is null &&
            ReleaseVersion.TryParse("99999999999") is null && ReleaseVersion.TryParse("") is null,
            "A pre-release, a name or a malformed tag was read as a version.");
        Check(Parse("v1.4.0").ToString() == "1.4.0", "A version did not show as its numbers.");
    }

    private static async Task CheckRepliesAsync()
    {
        var newer = await CheckReplyAsync(Reply("v1.4.0", "https://github.com/SynoSoftware/pSyCo/releases/tag/v1.4.0"));
        Check(newer is UpdateOutcome.Available { Latest: var latest, Page: var page } && latest.ToString() == "1.4.0" &&
            page.AbsoluteUri == "https://github.com/SynoSoftware/pSyCo/releases/tag/v1.4.0",
            "A newer release was not offered with its page.");
        Check(await CheckReplyAsync(Reply("1.3.2", ReleasePage)) is UpdateOutcome.Current,
            "The same version was not up to date.");
        Check(await CheckReplyAsync(Reply("1.2.9", ReleasePage)) is UpdateOutcome.Current,
            "An older release was offered.");
        Check(await CheckReplyAsync(Reply("v1.10.0", ReleasePage)) is UpdateOutcome.Available,
            "1.10.0 was not offered over 1.3.2.");
        Check(await CheckReplyAsync(Reply("v1.5.0-rc1", ReleasePage)) is UpdateOutcome.Failed,
            "A pre-release tag was offered or reported as up to date.");
        Check(await CheckReplyAsync(Reply("v1.5.0", ReleasePage, prerelease: true)) is UpdateOutcome.Failed,
            "A release marked as a pre-release was offered or reported as up to date.");
        Check(await CheckReplyAsync(Reply("nightly", ReleasePage)) is UpdateOutcome.Failed { Reason: UpdateFailure.NoVersion { Tag: "nightly" } },
            "A tag that is not a version was not named as the reason.");

        foreach (var malformed in new[] { "", "{", "[]", "\"text\"", "{\"tag_name\": 140}", "{\"html_url\": \"" + ReleasePage + "\"}" })
            Check(await CheckReplyAsync(Encoding.UTF8.GetBytes(malformed)) is UpdateOutcome.Failed,
                $"A malformed reply was read as an answer: {malformed}");

        foreach (var foreign in new[]
        {
            "https://evil.example/SynoSoftware/pSyCo/releases/tag/v9.0.0",
            "http://github.com/SynoSoftware/pSyCo/releases/tag/v9.0.0",
            "https://github.com/Someone/pSyCo/releases/tag/v9.0.0",
            "https://github.com/SynoSoftware/pSyCo/../../Someone/x",
            "https://github.com.evil.example/SynoSoftware/pSyCo/",
            "https://user@github.com/SynoSoftware/pSyCo/releases",
            "https://github.com:8443/SynoSoftware/pSyCo/releases",
            "file:///C:/Windows/System32/calc.exe",
        })
            Check(await CheckReplyAsync(Reply("v9.0.0", foreign)) is UpdateOutcome.Failed,
                $"A release page outside pSyCo's releases was accepted: {foreign}");
    }

    private static async Task CheckFailuresAsync()
    {
        var hanging = new UpdateCheck(async token =>
        {
            await Task.Delay(Timeout.Infinite, token);
            return [];
        }, Running, TimeSpan.FromMilliseconds(50));
        Check(await hanging.CheckAsync(CancellationToken.None) is UpdateOutcome.Failed { Reason: UpdateFailure.TimedOut { Seconds: 1 } },
            "A check that timed out was not a failure that names the wait.");

        using var closed = new CancellationTokenSource();
        var closing = hanging.CheckAsync(closed.Token);
        closed.Cancel();
        var canceled = false;
        try
        {
            await closing;
        }
        catch (OperationCanceledException)
        {
            canceled = true;
        }
        Check(canceled, "Closing the dialog did not cancel the check.");

        Check(await Failing(new HttpRequestException("No such host is known.")) is UpdateOutcome.Failed
            { Reason: UpdateFailure.Unreachable { Detail: "No such host is known." } },
            "An unreachable GitHub did not state Windows' reason.");
        Check(await Failing(new HttpRequestException("Not found", null, HttpStatusCode.NotFound)) is UpdateOutcome.Failed,
            "A missing release was reported as up to date.");
        Check(await Failing(new HttpRequestException("Rate limit", null, HttpStatusCode.Forbidden)) is UpdateOutcome.Failed
            { Reason: UpdateFailure.RateLimited }, "GitHub's rate limit was not named.");
        Check(await Failing(new InvalidDataException("too large")) is UpdateOutcome.Failed,
            "A reply over the size limit was read.");

        static Task<UpdateOutcome> Failing(Exception error) =>
            new UpdateCheck(_ => Task.FromException<byte[]>(error), Running, UpdateCheck.DefaultTimeout).CheckAsync(CancellationToken.None);
    }

    private static void CheckAutomaticInterval()
    {
        var now = new DateTimeOffset(2026, 12, 11, 9, 0, 0, TimeSpan.Zero);
        Check(UpdateCheck.IsDue(null, now), "The first automatic check was not due.");
        Check(!UpdateCheck.IsDue(now.AddHours(-23), now), "The automatic check ran twice in a day.");
        Check(UpdateCheck.IsDue(now.AddDays(-1), now), "The automatic check did not run after a day.");
        Check(UpdateCheck.IsDue(now.AddDays(3), now), "A clock set back stopped the automatic check.");
    }

    // The automatic check is off unless the person turns it on, and the two remembered facts survive a restart.
    private static async Task CheckSavedFactsAsync(string folder)
    {
        var file = await PreferencesFile.OpenAsync(folder);
        Check(!file.Current.CheckForUpdates && file.Current.LastUpdateCheck is null && !file.Current.HasShownRunningNotice,
            "A new installation checked for updates or skipped the running notice.");
        var checkedAt = new DateTimeOffset(2026, 12, 11, 9, 30, 15, TimeSpan.FromHours(-3));
        await file.UpdateAsync(current => current with { CheckForUpdates = true, LastUpdateCheck = checkedAt, HasShownRunningNotice = true });
        var reopened = await PreferencesFile.OpenAsync(folder);
        Check(reopened.LoadError is null && reopened.Current.CheckForUpdates && reopened.Current.LastUpdateCheck == checkedAt &&
            reopened.Current.HasShownRunningNotice, "The update setting or a remembered fact did not survive a restart.");

        var reads = 0;
        var found = new TaskCompletionSource<ReleaseVersion>(TaskCreationOptions.RunContinuationsAsynchronously);
        await file.UpdateAsync(current => current with { CheckForUpdates = false, LastUpdateCheck = null });
        var daily = new DailyUpdateCheck(new UpdateCheck(_ =>
        {
            Interlocked.Increment(ref reads);
            return Task.FromResult(Reply("v1.4.0", ReleasePage));
        }, Running, UpdateCheck.DefaultTimeout), file);
        daily.Found += release => found.TrySetResult(release);
        await daily.CheckWhenDueAsync();
        Check(reads == 0, "pSyCo asked GitHub for updates while the setting was off.");
        await file.UpdateAsync(current => current with { CheckForUpdates = true });
        var release = await found.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await daily.CheckWhenDueAsync();
        Check(release.ToString() == "1.4.0" && reads == 1 && file.Current.LastUpdateCheck is not null,
            "Turning the setting on did not check at once, or the check ran twice in a day.");
        daily.Close();
    }

    private const string ReleasePage = "https://github.com/SynoSoftware/pSyCo/releases/tag/v1";

    private static Task<UpdateOutcome> CheckReplyAsync(byte[] reply) =>
        new UpdateCheck(_ => Task.FromResult(reply), Running, UpdateCheck.DefaultTimeout).CheckAsync(CancellationToken.None);

    private static byte[] Reply(string tag, string page, bool prerelease = false) => Encoding.UTF8.GetBytes(
        $$"""{ "tag_name": "{{tag}}", "html_url": "{{page}}", "prerelease": {{(prerelease ? "true" : "false")}}, "draft": false, "assets": [] }""");

    private static ReleaseVersion Parse(string tag) => ReleaseVersion.TryParse(tag)!;

    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
