namespace Syno.Index;

internal static class BrowseCoverage
{
    internal static bool Includes(IndexStatus status, string folder, bool descendants = false)
    {
        if (folder.Length < 3 || !char.IsAsciiLetter(folder[0]) || folder[1] != ':' || folder[2] != '\\' ||
            status.Visibility is IndexVisibility.Unidentified or IndexVisibility.Unknown ||
            status.Inclusion is not { ExcludesHidden: false, ExcludesSystem: false, ExcludedNames.Length: 0 } include ||
            status.Aliases is not { } aliases)
            return false;

        var root = folder[..2];
        var location = folder.TrimEnd('\\');
        IndexVolume? drive = null;
        foreach (var volume in status.Volumes)
        {
            foreach (var mount in volume.Mounts)
            {
                var path = mount.TrimEnd('\\');
                if (path.Equals(root, StringComparison.OrdinalIgnoreCase))
                {
                    if (drive is not null)
                        return false;
                    drive = volume;
                }
                else if (AffectsScope(path, location, descendants))
                {
                    return false;
                }
            }
        }

        if (drive is not { Phase: "Live" } ||
            (descendants && (drive.MetadataPending || drive.UnreadFolders != 0)) ||
            aliases.Any(alias => AffectsScope(alias.TrimEnd('\\'), location, descendants)) ||
            status.ExcludedMounts.Any(mounts => mounts.Any(mount => AffectsScope(mount.TrimEnd('\\'), location, descendants))))
            return false;

        var choice = include.Drives.FirstOrDefault(driveChoice =>
            driveChoice.Volume.Equals(drive.Id, StringComparison.OrdinalIgnoreCase));
        return choice is null ? include.IncludesNewDrives : choice.Indexed &&
            !choice.Folders.Any(rule => !rule.Indexed && AffectsScope(
                $"{root}\\{rule.Path.Trim('\\')}".TrimEnd('\\'), location, descendants));
    }

    private static bool AffectsScope(string path, string folder, bool descendants)
    {
        if (path.Length == 0)
            return true;
        if (path.Equals(folder, StringComparison.OrdinalIgnoreCase) || IsBelow(folder, path))
            return true;
        return IsBelow(path, folder) && (descendants || !path.AsSpan(folder.Length + 1).Contains('\\'));
    }

    private static bool IsBelow(string path, string parent) =>
        path.Length > parent.Length && path[parent.Length] == '\\' &&
        path.StartsWith(parent, StringComparison.OrdinalIgnoreCase);
}
