using System.Net;
using System.Text.Json;
using Syno.SyCo.Models;

namespace Syno.SyCo.ViewModels;

/// <summary>What a check for updates found.</summary>
internal abstract record UpdateOutcome
{
    private UpdateOutcome() { }

    /// <summary>A newer release. <see cref="Page"/> is its page among pSyCo's releases on GitHub.</summary>
    internal sealed record Available(ReleaseVersion Latest, Uri Page) : UpdateOutcome;

    /// <summary>The running version is the latest release, or newer than it.</summary>
    internal sealed record Current(ReleaseVersion Latest) : UpdateOutcome;

    /// <summary>The check found no answer, for <see cref="Reason"/>.</summary>
    internal sealed record Failed(UpdateFailure Reason) : UpdateOutcome;
}

/// <summary>Why a check for updates found no answer. The view words it.</summary>
internal abstract record UpdateFailure
{
    private UpdateFailure() { }

    /// <summary>GitHub did not answer within the check's time limit of <see cref="Seconds"/>.</summary>
    internal sealed record TimedOut(int Seconds) : UpdateFailure;

    /// <summary>github.com could not be reached. <see cref="Detail"/> is Windows' message.</summary>
    internal sealed record Unreachable(string Detail) : UpdateFailure;

    /// <summary>The connection broke while the reply was read. <see cref="Detail"/> is Windows' message.</summary>
    internal sealed record ConnectionBroke(string Detail) : UpdateFailure;

    /// <summary>pSyCo has no published release on GitHub.</summary>
    internal sealed record NoRelease : UpdateFailure;

    /// <summary>GitHub refused, because this network asked too often.</summary>
    internal sealed record RateLimited : UpdateFailure;

    /// <summary>GitHub answered with another error <see cref="Status"/>.</summary>
    internal sealed record ErrorStatus(int Status) : UpdateFailure;

    /// <summary>The reply was larger than a release's description can be.</summary>
    internal sealed record TooLarge : UpdateFailure;

    /// <summary>The reply could not be read as a release.</summary>
    internal sealed record Unreadable : UpdateFailure;

    /// <summary>The latest release, shown as <see cref="Tag"/>, is a pre-release or a draft.</summary>
    internal sealed record PreRelease(string Tag) : UpdateFailure;

    /// <summary>The latest release's tag, shown as <see cref="Tag"/>, names no version.</summary>
    internal sealed record NoVersion(string Tag) : UpdateFailure;

    /// <summary>The reply named a page outside pSyCo's releases, which is never opened.</summary>
    internal sealed record ForeignPage : UpdateFailure;
}

/// <summary>
/// Compares the running version with the latest release of pSyCo on GitHub. A failed check is never "up to date".
/// pSyCo downloads and installs nothing itself: a newer release offers its page, where the person downloads the setup.
/// </summary>
/// <param name="readLatest">Reads the reply about the latest release; <see cref="Services.ReleaseFeed.ReadLatestAsync"/> outside checks.</param>
internal sealed class UpdateCheck(Func<CancellationToken, Task<byte[]>> readLatest, ReleaseVersion running, TimeSpan timeout)
{
    internal static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(15);

    /// <summary>The automatic check runs at most once in this time.</summary>
    internal static readonly TimeSpan AutomaticInterval = TimeSpan.FromDays(1);

    private const string ReleasesPath = "/SynoSoftware/pSyCo/";
    private const int ShownTagLimit = 64;

    internal ReleaseVersion Running => running;

    /// <summary>Asks for the latest release off the calling thread, within the time limit.</summary>
    /// <exception cref="OperationCanceledException"><paramref name="token"/> was canceled.</exception>
    internal async Task<UpdateOutcome> CheckAsync(CancellationToken token)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(timeout);
        byte[] reply;
        try
        {
            reply = await Task.Run(() => readLatest(limit.Token), limit.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            return new UpdateOutcome.Failed(new UpdateFailure.TimedOut((int)Math.Max(1, Math.Ceiling(timeout.TotalSeconds))));
        }
        catch (HttpRequestException error)
        {
            return new UpdateOutcome.Failed(Classify(error));
        }
        catch (InvalidDataException)
        {
            return new UpdateOutcome.Failed(new UpdateFailure.TooLarge());
        }
        catch (IOException error)
        {
            return new UpdateOutcome.Failed(new UpdateFailure.ConnectionBroke(error.Message));
        }
        return Read(reply, running);
    }

    /// <summary>Whether the automatic check is due. A last check in the future means the clock was set back.</summary>
    internal static bool IsDue(DateTimeOffset? lastCheck, DateTimeOffset now) =>
        lastCheck is not { } last || last > now || now - last >= AutomaticInterval;

    /// <summary>
    /// Reads the two facts of GitHub's reply that the check needs: the release's tag and its page. The reply is
    /// untrusted. Other members are ignored, a member of another type counts as missing, and a page outside pSyCo's
    /// releases on github.com is refused, so it is never opened.
    /// </summary>
    internal static UpdateOutcome Read(byte[] reply, ReleaseVersion running)
    {
        string? tag = null;
        string? page = null;
        var isPrerelease = false;
        try
        {
            using var document = JsonDocument.Parse(reply);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return Unreadable;
            if (root.TryGetProperty("tag_name", out var tagValue) && tagValue.ValueKind == JsonValueKind.String)
                tag = tagValue.GetString();
            if (root.TryGetProperty("html_url", out var pageValue) && pageValue.ValueKind == JsonValueKind.String)
                page = pageValue.GetString();
            isPrerelease = IsTrue(root, "prerelease") || IsTrue(root, "draft");
        }
        catch (JsonException)
        {
            return Unreadable;
        }

        if (string.IsNullOrWhiteSpace(tag))
            return Unreadable;
        var shownTag = tag.Length <= ShownTagLimit ? tag : string.Concat(tag.AsSpan(0, ShownTagLimit - 1), "…");
        if (isPrerelease)
            return new UpdateOutcome.Failed(new UpdateFailure.PreRelease(shownTag));
        if (ReleaseVersion.TryParse(tag) is not { } latest)
            return new UpdateOutcome.Failed(new UpdateFailure.NoVersion(shownTag));
        if (ReleasePage(page) is not { } releasePage)
            return new UpdateOutcome.Failed(new UpdateFailure.ForeignPage());
        return latest.IsNewerThan(running) ? new UpdateOutcome.Available(latest, releasePage) : new UpdateOutcome.Current(latest);
    }

    /// <summary>The page if it is an https page of pSyCo's repository on github.com; otherwise null.</summary>
    internal static Uri? ReleasePage(string? text) =>
        Uri.TryCreate(text, UriKind.Absolute, out var page) && page.Scheme == Uri.UriSchemeHttps && page.IsDefaultPort &&
        page.UserInfo.Length == 0 && string.Equals(page.Host, "github.com", StringComparison.OrdinalIgnoreCase) &&
        page.AbsolutePath.StartsWith(ReleasesPath, StringComparison.OrdinalIgnoreCase)
            ? page : null;

    private static readonly UpdateOutcome.Failed Unreadable = new(new UpdateFailure.Unreadable());

    private static bool IsTrue(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;

    private static UpdateFailure Classify(HttpRequestException error) => error.StatusCode switch
    {
        HttpStatusCode.NotFound => new UpdateFailure.NoRelease(),
        // GitHub answers 403 or 429 when one network asked more than 60 times in an hour without signing in.
        HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests => new UpdateFailure.RateLimited(),
        { } status => new UpdateFailure.ErrorStatus((int)status),
        null => new UpdateFailure.Unreachable((error.InnerException ?? error).Message)
    };
}
