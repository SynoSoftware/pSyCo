namespace Syno.Files;

/// <summary>Lists a captured selection: each selected file, and every folder and file below each selected folder.</summary>
/// <remarks>Folders are read in name order: a folder's files, then its subfolders. A link to a folder is not followed and
/// not listed.</remarks>
internal static class SelectionWalk
{
    /// <param name="Relative">The path below the selection's folder, such as <c>docs\a.txt</c>.</param>
    internal readonly record struct Item(string Path, string Relative, bool IsDirectory);

    /// <param name="unreadable">Receives each folder whose children could not be read; the walk continues with the others.</param>
    /// <param name="link">Receives each link to a folder.</param>
    internal static List<Item> List(string folder, IEnumerable<FolderEntry> entries, Action<string, Exception> unreadable,
        Action<string> link, CancellationToken stop)
    {
        var root = Path.GetFullPath(folder);
        var items = new List<Item>();
        foreach (var entry in entries)
        {
            stop.ThrowIfCancellationRequested();
            var path = Path.Join(root, entry.Name);
            if (!entry.IsDirectory)
                items.Add(new(path, entry.Name, IsDirectory: false));
            else if (IsLink(path, entry.Attributes))
                link(path);
            else
                Walk(path, entry.Name);
        }
        return items;

        void Walk(string top, string topRelative)
        {
            var folders = new Stack<(string Path, string Relative)>();
            folders.Push((top, topRelative));
            while (folders.TryPop(out var current))
            {
                stop.ThrowIfCancellationRequested();
                items.Add(new(current.Path, current.Relative, IsDirectory: true));
                List<FileSystemInfo> children;
                try
                {
                    children = [.. new DirectoryInfo(current.Path).EnumerateFileSystemInfos("*", new EnumerationOptions
                    {
                        AttributesToSkip = 0, IgnoreInaccessible = false, RecurseSubdirectories = false
                    })];
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    unreadable(current.Path, error);
                    continue;
                }
                children.Sort(static (left, right) => StringComparer.OrdinalIgnoreCase.Compare(left.Name, right.Name));
                foreach (var child in children)
                {
                    if (child is not DirectoryInfo)
                        items.Add(new(child.FullName, Path.Join(current.Relative, child.Name), IsDirectory: false));
                }
                // Pushed in reverse, so subfolders are read in name order.
                for (var index = children.Count - 1; index >= 0; index--)
                {
                    if (children[index] is not DirectoryInfo directory)
                        continue;
                    if (IsLink(directory.FullName, directory.Attributes))
                        link(directory.FullName);
                    else
                        folders.Push((directory.FullName, Path.Join(current.Relative, directory.Name)));
                }
            }
        }
    }

    /// <remarks>The attribute also marks a cloud folder, whose files belong to the selection, so only a folder that has it
    /// is opened. One that cannot be opened counts as a link, because following a link can lead back to a folder above.</remarks>
    private static bool IsLink(string folder, FileAttributes attributes)
    {
        if ((attributes & FileAttributes.ReparsePoint) == 0)
            return false;
        if (EntryHandle.OpenParent(Path.GetDirectoryName(folder)!, EntryAccess.Traverse) is not EntryOpen.Opened parent)
            return true;
        using var above = parent.Entry;
        if (above.OpenChild(Path.GetFileName(folder), EntryAccess.Inspect) is not EntryOpen.Opened child)
            return true;
        using var entry = child.Entry;
        return entry.ReadTag(out var tag) != 0 || tag.IsNameSurrogate;
    }
}
