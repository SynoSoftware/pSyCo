namespace Syno.SyCo.Models;

/// <summary>A path without its first folders, for a place too narrow for the whole path.</summary>
internal static class ShortPath
{
    /// <summary>
    /// The longest form of <paramref name="path"/> that <paramref name="fits"/> takes: the drive or share stays, the
    /// folders after it go from the left, and "…" stands for them, as in "C:\…\lucide\icons". The end tells two paths
    /// apart, so the last name always stays, even when it does not fit.
    /// </summary>
    /// <returns>Null for a path with nothing to leave out.</returns>
    internal static string? Fit(string path, Func<string, bool> fits)
    {
        var first = Path.GetPathRoot(path)?.Length ?? 0;
        // A share's root ends without the separator that a drive's root has.
        if (first < path.Length && path[first] == '\\')
            first++;
        List<int> starts = [];
        for (var index = first; index < path.Length - 1; index++)
        {
            if (path[index] == '\\')
                starts.Add(index + 1);
        }
        if (starts.Count == 0)
            return null;

        // Each later start gives a shorter text, so halving finds the first that fits in a few measurements.
        var (low, high) = (0, starts.Count - 1);
        while (low < high)
        {
            var middle = (low + high) / 2;
            if (fits(From(starts[middle])))
                high = middle;
            else
                low = middle + 1;
        }
        return From(starts[low]);

        string From(int start) => string.Concat(path.AsSpan(0, first), @"…\", path.AsSpan(start));
    }
}
