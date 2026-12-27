using System.Collections.Immutable;
using System.Security.AccessControl;
using System.Security.Principal;

namespace Syno.Files;

/// <summary>Where a link in the orders leads. Windows refuses the administrator process every junction that a program without
/// administrator rights made, so the window follows the links that only the person or an administrator can have made.</summary>
/// <remarks>Another user must not lead the administrator process, so any other link stays in the path, and Windows refuses it. The
/// letter of a folder counts as a link, because the folder can stand behind one.</remarks>
/// <param name="Path">The link as the orders name it.</param>
/// <param name="Real">The folder that it leads to.</param>
internal sealed record RealFolder(string Path, string Real)
{
    // A chain of links can be a circle.
    private const int MostLinks = 32;
    private static readonly (string? Target, bool IsOfOthers) Unreadable = (null, true);
    private static readonly Lazy<ImmutableHashSet<SecurityIdentifier>> Trusted = new(static () =>
    {
        using var person = WindowsIdentity.GetCurrent();
        return
        [
            person.User!, new(WellKnownSidType.BuiltinAdministratorsSid, null), new(WellKnownSidType.LocalSystemSid, null),
            // TrustedInstaller, which owns the links of Windows.
            new("S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464")
        ];
    });
    private static volatile Dictionary<string, string>? _used;

    /// <summary>The links in local paths. It asks once for each folder on the way.</summary>
    internal static ImmutableArray<RealFolder> Of(IEnumerable<string> paths)
    {
        var walk = new Walk(followsOthers: false);
        foreach (var path in paths)
            walk.Resolve(System.IO.Path.TrimEndingDirectorySeparator(path), MostLinks);
        return walk.Links.ToImmutable();
    }

    /// <summary>The folder that a link leads to, also when Windows refuses that folder; any other folder as it is.</summary>
    /// <param name="isLedByOthers">Whether another user can have made a link on the way. An administrator process must not get the
    /// folder then, because Windows could no longer refuse the link.</param>
    /// <returns>Null for a link on a server, whose target only the server knows, and for a circle of links.</returns>
    internal static string? Follow(string folder, out bool isLedByOthers)
    {
        isLedByOthers = false;
        folder = System.IO.Path.TrimEndingDirectorySeparator(folder);
        if (ReadLink(folder) is not { Target: not null })
            return folder;
        (var place, isLedByOthers) = new Walk(followsOthers: true).Resolve(folder, MostLinks);
        return IsLocal(folder) && ReadLink(place) is not { Target: not null } ? place : null;
    }

    // A link can lead to a volume without a letter.
    private static bool IsLocal(string folder) =>
        Administrator.Reaches(folder) || folder.StartsWith(@"\\?\Volume{", StringComparison.OrdinalIgnoreCase);

    private sealed class Walk(bool followsOthers)
    {
        private readonly Dictionary<string, (string Place, bool IsOfOthers)> _known = new(StringComparer.Ordinal);

        internal ImmutableArray<RealFolder>.Builder Links { get; } = ImmutableArray.CreateBuilder<RealFolder>();

        /// <returns>The folder without the links that may be followed, and whether a link of others is on the way. When that one may not
        /// be followed, nothing below it is, because the real folder would hide it.</returns>
        internal (string Place, bool IsOfOthers) Resolve(string folder, int linksLeft)
        {
            if (!IsLocal(folder))
                return (folder, false);
            if (_known.TryGetValue(folder, out var known))
                return known;
            string? target = null;
            var (place, isOfOthers) = (folder, false);
            if (System.IO.Path.GetDirectoryName(folder) is { } above)
            {
                (place, isOfOthers) = Resolve(above, linksLeft);
                place = System.IO.Path.Join(place, System.IO.Path.GetFileName(folder));
                if ((followsOthers || !isOfOthers) && IsLocal(place) && ReadLink(place) is { } link)
                {
                    isOfOthers |= link.IsOfOthers;
                    target = followsOthers || !isOfOthers ? link.Target : null;
                }
            }
            else if (folder is [_, ':', ..] && SessionLetter.ReadFolder(folder[..2]) is [_, ':', ..] behind)
                target = behind;
            if (linksLeft > 0 && target is not null)
            {
                (place, var isTargetOfOthers) = Resolve(target, linksLeft - 1);
                isOfOthers |= isTargetOfOthers;
                Links.Add(new(folder, place));
            }
            return _known[folder] = (place, isOfOthers);
        }
    }

    /// <returns>Null when the folder is no link or is not there. An entry that cannot be read counts as a link of others without a
    /// target, because it can be one.</returns>
    private static (string? Target, bool IsOfOthers)? ReadLink(string folder)
    {
        if (System.IO.Path.GetDirectoryName(folder) is not { } above)
            return null;
        var name = System.IO.Path.GetFileName(folder);
        var parent = EntryHandle.OpenParent(above);
        if (parent is EntryOpen.Failed { WindowsError: var missing })
            return missing is 2 or 3 ? null : Unreadable;
        using var container = ((EntryOpen.Opened)parent).Entry;
        // A link whose rights cannot be read is still followed, as one of others.
        var opened = container.OpenChild(name, EntryAccess.ReadSecurity, new(IgnoreCase: true));
        if (opened is EntryOpen.Failed)
            opened = container.OpenChild(name, EntryAccess.Inspect, new(IgnoreCase: true));
        if (opened is EntryOpen.Failed { WindowsError: var error })
            return error is 2 or 3 ? null : Unreadable;
        using var entry = ((EntryOpen.Opened)opened).Entry;
        if (entry.ReadTag(out var tag) != 0)
            return Unreadable;
        if (!tag.IsDirectory || !tag.IsNameSurrogate)
            return null;
        // The rights are read first. Who has none of them then cannot give the link another target before that is read.
        var isOfOthers = !IsOnlyOfTrusted(entry.ReadSecurity());
        if (entry.ReadTransferEntry(name, out var read, out _) == 0 && read.Link?.PathFrom(above) is { } target)
            return (System.IO.Path.TrimEndingDirectorySeparator(target), isOfOthers);
        return Unreadable;
    }

    /// <summary>Whether nobody else can have made or changed the link. Windows lets everyone who may write to an empty folder make a
    /// link of it, and the folder keeps its owner.</summary>
    private static bool IsOnlyOfTrusted(RawSecurityDescriptor? security)
    {
        const int genericWriteOrAll = 0x50000000;
        const int changes = genericWriteOrAll | (int)(FileSystemRights.WriteData | FileSystemRights.WriteAttributes |
            FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership);
        // Without a list, Windows allows everything to everyone.
        if (security is not { Owner: { } owner, DiscretionaryAcl: { } rules } || !Trusted.Value.Contains(owner))
            return false;
        foreach (var rule in rules)
        {
            if ((rule.AceFlags & AceFlags.InheritOnly) != 0 || rule is QualifiedAce { AceQualifier: AceQualifier.AccessDenied })
                continue;
            if (rule is not QualifiedAce allowed || (allowed.AccessMask & changes) != 0 && !Trusted.Value.Contains(allowed.SecurityIdentifier))
                return false;
        }
        return true;
    }

    /// <summary>Makes this process open the folders behind the links.</summary>
    /// <returns>Ends that.</returns>
    internal static IDisposable Use(ImmutableArray<RealFolder> links)
    {
        var used = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var link in links)
            used[link.Path] = link.Real;
        _used = used;
        return new Usage();
    }

    /// <returns>The path to open for <paramref name="path"/>.</returns>
    internal static string Find(string path)
    {
        if (_used is not { Count: not 0 } used)
            return path;
        for (var above = path; above is not null; above = System.IO.Path.GetDirectoryName(above))
        {
            if (used.TryGetValue(above, out var real))
                return System.IO.Path.Join(real, path[above.Length..]);
        }
        return path;
    }

    private sealed class Usage : IDisposable
    {
        public void Dispose() => _used = null;
    }
}
