using System.Net.Http.Headers;
using Syno.SyCo.Models;

namespace Syno.SyCo.Services;

/// <summary>
/// Asks GitHub for pSyCo's latest release. This is pSyCo's only network request. It carries the product's name and
/// version and nothing about the person or the machine.
/// </summary>
internal static class ReleaseFeed
{
    /// <summary>The most bytes a reply may hold. GitHub's description of one release with its notes is a few kilobytes.</summary>
    internal const int MaxReplyBytes = 1024 * 1024;

    private static readonly Uri Latest = new("https://api.github.com/repos/SynoSoftware/pSyCo/releases/latest");

    // One client for the process. The caller's token owns the time limit, so the client has none of its own.
    private static readonly HttpClient Client = CreateClient();

    /// <summary>Reads the latest release's description, off the calling thread.</summary>
    /// <exception cref="HttpRequestException">GitHub could not be reached, or answered with an error status.</exception>
    /// <exception cref="InvalidDataException">The reply is larger than <see cref="MaxReplyBytes"/>.</exception>
    internal static async Task<byte[]> ReadLatestAsync(CancellationToken token)
    {
        using var response = await Client.GetAsync(Latest, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength > MaxReplyBytes)
            throw new InvalidDataException("The reply is too large.");
        await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        using var reply = new MemoryStream();
        var chunk = new byte[16 * 1024];
        int read;
        while ((read = await stream.ReadAsync(chunk, token).ConfigureAwait(false)) > 0)
        {
            if (reply.Length + read > MaxReplyBytes)
                throw new InvalidDataException("The reply is too large.");
            await reply.WriteAsync(chunk.AsMemory(0, read), token).ConfigureAwait(false);
        }
        return reply.ToArray();
    }

    private static HttpClient CreateClient()
    {
        var client = new HttpClient(new SocketsHttpHandler
        {
            UseCookies = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        })
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };
        // GitHub refuses a request without a User-Agent.
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("pSyCo", ReleaseVersion.Running.ToString()));
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        return client;
    }
}
