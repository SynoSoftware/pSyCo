using System.Collections.Immutable;
using System.Runtime.InteropServices;

namespace Syno.SyCo.Services.Desktop;

/// <param name="Paths">Each entry's path, the \\server\share form where it has one, in the order asked.</param>
/// <param name="Local">The entries that have no network form, so their local paths stand in <paramref name="Paths"/>.</param>
internal sealed record NetworkPaths(ImmutableArray<string> Paths, int Local);

/// <summary>The \\server\share form of paths on mapped network drives.</summary>
internal static class NetworkPath
{
    /// <summary>Off the UI thread, because Windows may ask a network provider about a drive.</summary>
    internal static Task<NetworkPaths> ResolveAsync(IReadOnlyList<string> paths) => Task.Run(() => Resolve(paths, ReadShare));

    /// <param name="readShare">The share a drive such as Z: is mapped to; null for any other drive. It is asked once per drive.</param>
    internal static NetworkPaths Resolve(IReadOnlyList<string> paths, Func<string, string?> readShare)
    {
        var shares = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        var resolved = ImmutableArray.CreateBuilder<string>(paths.Count);
        var local = 0;
        foreach (var path in paths)
        {
            if (path.StartsWith(@"\\", StringComparison.Ordinal))
            {
                resolved.Add(path);
                continue;
            }
            string? share = null;
            if (path.Length >= 2 && path[1] == ':')
            {
                var drive = path[..2];
                if (!shares.TryGetValue(drive, out share))
                    shares.Add(drive, share = readShare(drive));
            }
            if (share is null)
                local++;
            resolved.Add(share is null ? path : share.TrimEnd('\\') + path[2..]);
        }
        return new(resolved.MoveToImmutable(), local);
    }

    private static string? ReadShare(string drive)
    {
        var buffer = new char[260];
        var length = buffer.Length;
        var error = WNetGetConnectionW(drive, buffer, ref length);
        if (error == ErrorMoreData && length is > 0 and <= MaxPathChars)
        {
            buffer = new char[length];
            error = WNetGetConnectionW(drive, buffer, ref length);
        }
        if (error != 0)
            return null;
        var end = Array.IndexOf(buffer, '\0');
        return end > 0 ? new string(buffer, 0, end) : null;
    }

    private const int ErrorMoreData = 234;
    private const int MaxPathChars = 32_767;

    [DllImport("mpr.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int WNetGetConnectionW(string lpLocalName, [Out] char[] lpRemoteName, ref int lpnLength);
}
