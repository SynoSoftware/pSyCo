using System.Collections.Immutable;
using System.Runtime.InteropServices;

namespace Syno.Files;

/// <summary>A drive letter that belongs to the person's session: a share, or a folder. The administrator process has a session of its
/// own and does not see it, so the window names it in the orders.</summary>
/// <param name="Letter">Such as "Z:".</param>
/// <param name="Target">The share or the folder.</param>
internal sealed partial record SessionLetter(string Letter, string Target)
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
            return new(letter, share);
        return ReadFolder(letter) is { } folder ? new(letter, folder) : null;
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

    /// <summary>Gives this process the letters.</summary>
    /// <remarks>Every administrator process of the person shares them. Windows keeps one definition above the other, so each process
    /// makes its own and takes away only that one.</remarks>
    /// <param name="refused">The letter that this process cannot have; then no path of the orders may be used.</param>
    /// <returns>Takes them away again.</returns>
    internal static IDisposable Define(ImmutableArray<SessionLetter> letters, out EntryEditOutcome.Refused? refused)
    {
        const int alreadyAssigned = 85;
        refused = null;
        var defined = new Definitions();
        foreach (var letter in letters)
        {
            // The letter can be another folder here, and the files would go there.
            var error = ReadDevice(letter.Letter) is not null &&
                !letter.Target.Equals(Read(letter.Letter)?.Target, StringComparison.OrdinalIgnoreCase) ? alreadyAssigned
                : DefineDosDeviceW(0, letter.Letter, letter.Target) != 0 ? 0 : Marshal.GetLastPInvokeError();
            if (error != 0)
            {
                refused = new(letter.Letter, error);
                break;
            }
            defined.Add(letter);
        }
        return defined;
    }

    private void Remove()
    {
        const uint removeExactly = 2 | 4;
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

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static unsafe partial uint QueryDosDeviceW(string lpDeviceName, char* lpTargetPath, uint ucchMax);

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    private static partial int DefineDosDeviceW(uint dwFlags, string lpDeviceName, string lpTargetPath);
}
