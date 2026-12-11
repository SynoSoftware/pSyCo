namespace Syno.Files;

/// <summary>Lists a captured selection: each selected file, and every folder and file below each selected folder.</summary>
/// <remarks>Folders are read in name order: a folder's files, then its subfolders. Links to folders are listed but not followed.</remarks>
internal static class SelectionWalk
{
    /// <param name="Relative">The path below the selection's folder, such as <c>docs\a.txt</c>.</param>
    internal readonly record struct Item(string Path, string Relative, bool IsDirectory);

    /// <param name="unreadable">Receives each folder whose children could not be read; the walk continues with the others.</param>
    internal static List<Item> List(string folder, IEnumerable<FolderEntry> entries, Action<string, Exception> unreadable,
        CancellationToken stop)
    {
        var root = Path.GetFullPath(folder);
        var items = new List<Item>();
        foreach (var entry in entries)
        {
            stop.ThrowIfCancellationRequested();
            var path = Path.Join(root, entry.Name);
            if (!entry.IsDirectory)
                items.Add(new(path, entry.Name, IsDirectory: false));
            else if ((entry.Attributes & FileAttributes.ReparsePoint) == 0)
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
                    if (children[index] is DirectoryInfo directory && (directory.Attributes & FileAttributes.ReparsePoint) == 0)
                        folders.Push((directory.FullName, Path.Join(current.Relative, directory.Name)));
                }
            }
        }
    }
}
