using System.Collections.Immutable;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Syno.Files;

/// <summary>A drive letter that belongs to the person's session: a share, or a folder. The administrator process has a session of its
/// own and does not see it, so the window names it in the orders.</summary>
/// <param name="Letter">Such as "Z:".</param>
/// <param name="Target">The share or the folder.</param>
internal sealed partial record SessionLetter(string Letter, string Target, bool IsShare)
{
    /// <summary>The letters that the paths need.</summary>
    internal static ImmutableArray<SessionLetter> Of(IEnumerable<string> paths)
    {
        var letters = new Dictionary<char, SessionLetter>();
        foreach (var path in paths)
        {
            // The folder behind a letter can stand on another such letter.
            for (var next = path; next is [var letter, ':', ..] && !letters.ContainsKey(char.ToUpperInvariant(letter)) && Read(next[..2]) is { } found;
                next = found.Target)
                letters.Add(char.ToUpperInvariant(letter), found);
        }
        return [.. letters.Values];
    }

    /// <returns>Null for the letter of a drive, which every session has.</returns>
    private static SessionLetter? Read(string letter)
    {
        if (OperationVolume.ReadRemote(letter) is { } share)
            return new(letter, share, IsShare: true);
        return ReadFolder(letter) is { } folder ? new(letter, folder, IsShare: false) : null;
    }

    /// <returns>The folder that a letter stands for, as after subst; null when it stands for something else.</returns>
    internal static string? ReadFolder(string letter)
    {
        const string paths = @"\??\";
        const string shares = @"UNC\";
        if (ReadDevice(letter) is not { } device || !device.StartsWith(paths, StringComparison.Ordinal))
            return null;
        var target = device[paths.Length..];
        return target.StartsWith(shares, StringComparison.OrdinalIgnoreCase) ? @"\\" + target[shares.Length..] : target;
    }

    internal static unsafe string? ReadDevice(string letter)
    {
        const int targetUnits = 1024;
        var target = stackalloc char[targetUnits];
        return QueryDosDeviceW(letter, target, targetUnits) != 0 ? new string(target) : null;
    }

    /// <summary>Gives this process the letters. One that it already has stays as it is.</summary>
    /// <returns>Takes them away again.</returns>
    internal static IDisposable Define(ImmutableArray<SessionLetter> letters)
    {
        var defined = new Definitions();
        foreach (var letter in letters)
        {
            if (ReadDevice(letter.Letter) is not null)
                continue;
            var error = letter.IsShare ? Connect(letter) : DefineDosDeviceW(0, letter.Letter, letter.Target) != 0 ? 0 : Marshal.GetLastPInvokeError();
            if (error == 0)
                defined.Add(letter);
            else
                Trace.TraceWarning("Could not define the drive {0} for the administrator process: Windows error {1}", letter.Letter, error);
        }
        return defined;
    }

    private static unsafe int Connect(SessionLetter letter)
    {
        const uint disk = 1;
        const uint temporary = 4;
        fixed (char* local = letter.Letter)
        fixed (char* remote = letter.Target)
        {
            var resource = new NETRESOURCEW { Type = disk, LocalName = local, RemoteName = remote };
            return (int)WNetAddConnection2W(&resource, null, null, temporary);
        }
    }

    private void Remove()
    {
        const uint removeExactly = 2 | 4;
        if (IsShare)
            _ = WNetCancelConnection2W(Letter, 0, 1);
        else
            _ = DefineDosDeviceW(removeExactly, Letter, Target);
    }

    private sealed class Definitions : List<SessionLetter>, IDisposable
    {
        public void Dispose()
        {
            foreach (var letter in this)
                letter.Remove();
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct NETRESOURCEW
    {
        internal uint Scope;
        internal uint Type;
        internal uint DisplayType;
        internal uint Usage;
        internal char* LocalName;
        internal char* RemoteName;
        internal char* Comment;
        internal char* Provider;
    }

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static unsafe partial uint QueryDosDeviceW(string lpDeviceName, char* lpTargetPath, uint ucchMax);

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    private static partial int DefineDosDeviceW(uint dwFlags, string lpDeviceName, string lpTargetPath);

    [LibraryImport("mpr.dll")]
    private static unsafe partial uint WNetAddConnection2W(NETRESOURCEW* lpNetResource, char* lpPassword, char* lpUserName, uint dwFlags);

    [LibraryImport("mpr.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint WNetCancelConnection2W(string lpName, uint dwFlags, int fForce);
}
