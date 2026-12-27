using static Syno.Files.EntryEdits;

namespace Syno.Files;

internal sealed partial class TransferOperation
{
    private const int MissingFile = 2;
    private const int MissingPath = 3;
    private const int NotDirectory = 267;

    private static bool IsMissing(EntryEditOutcome outcome) =>
        outcome is EntryEditOutcome.Refused { WindowsError: MissingFile or MissingPath };

    /// <summary>Whether the path itself is wrong, so another try ends in the same way.</summary>
    private static bool IsWrongPath(EntryEditOutcome.Refused refused)
    {
        const int invalidName = 123;
        const int badPath = 161;
        const int tooLong = 206;
        return refused.WindowsError is NotDirectory or invalidName or badPath or tooLong;
    }

    /// <param name="source">Null when the source folder did not open.</param>
    private static SelectedDestination OpenSelectedDestination(EditParent? source, TransferDestination.Typed destination, FolderEntry item)
    {
        var path = destination.Path;
        var folder = OpenParent(path, EntryAccess.Traverse);
        var name = Path.GetFileName(path);
        if (folder is EditParentOpen.Opened opened)
        {
            if (source is not { } selectedFrom || !item.IsDirectory || !name.Equals(item.Name, StringComparison.OrdinalIgnoreCase) ||
                !IsSelectedDirectory(selectedFrom, item.Name, opened.Parent.Handle))
                return new(folder);
            opened.Parent.Handle.Dispose();
        }
        else if (((EditParentOpen.Failed)folder).Outcome is not EntryEditOutcome.Refused { WindowsError: MissingFile or MissingPath or NotDirectory })
            return new(folder);

        if (NormalizeName(name) != name || Path.GetDirectoryName(path) is not { } parent)
            return new(new EditParentOpen.Failed(new EntryEditOutcome.InvalidName(name)));
        return new(OpenParent(parent, EntryAccess.Traverse), name);
    }

    private static bool IsSelectedDirectory(EditParent source, string name, EntryHandle proposed)
    {
        if (source.Handle.OpenChild(name, EntryAccess.Inspect) is not EntryOpen.Opened selected)
            return false;
        using var handle = selected.Entry;
        return handle.ReadIdentity(out var before) == 0 && proposed.ReadIdentity(out var after) == 0 && before == after;
    }

    private static EditParentOpen FindDestinationAnchor(string path, Stack<string> missing, CancellationToken token)
    {
        var current = Path.TrimEndingDirectorySeparator(path);
        while (Path.GetDirectoryName(current) is { } parent && parent != current)
        {
            token.ThrowIfCancellationRequested();
            var name = Path.GetFileName(current);
            if (!WindowsPath.IsLeaf(name))
                return new EditParentOpen.Failed(new EntryEditOutcome.InvalidParent(path));
            missing.Push(name);
            var opened = OpenParent(parent, EntryAccess.Traverse);
            if (opened is not EditParentOpen.Failed unavailable || !IsMissing(unavailable.Outcome))
                return opened;
            current = parent;
        }
        return new EditParentOpen.Failed(new EntryEditOutcome.Refused(current, MissingPath));
    }

    private static EditParentOpen CreateDestination(EditParent anchor, Stack<string> missing, TransferStallWatch? stall,
        CancellationToken token)
    {
        var path = anchor.Path;
        EntryHandle? owned = null;
        try
        {
            foreach (var name in missing)
            {
                token.ThrowIfCancellationRequested();
                var parent = owned ?? anchor.Handle;
                var ignoreCase = !parent.IsCaseSensitiveDirectory();
                path = Path.Join(path, name);
                var opened = parent.CreateChildDirectory(name, ignoreCase, writeThrough: true);
                if (opened is EntryOpen.Failed conflict && IsNameInUse(conflict.WindowsError))
                    opened = parent.OpenChild(name, EntryAccess.Traverse, new(IgnoreCase: ignoreCase));
                if (opened is EntryOpen.Failed unavailable)
                    return new EditParentOpen.Failed(new EntryEditOutcome.Refused(path, unavailable.WindowsError));

                owned?.Dispose();
                owned = ((EntryOpen.Opened)opened).Entry;
                var error = owned.ReadTag(out var tag);
                if (error != 0 || !tag.IsDirectory || tag.IsNameSurrogate)
                    return new EditParentOpen.Failed(error == 0 ? new EntryEditOutcome.UnsupportedEntry(path)
                        : new EntryEditOutcome.Refused(path, error));
                stall?.Progressed();
            }

            var destination = new EditParentOpen.Opened(new EditParent(path,
                owned ?? throw new InvalidOperationException("The destination has no missing component.")));
            owned = null;
            return destination;
        }
        finally
        {
            owned?.Dispose();
        }
    }

    private static EntryEditOutcome? CheckNewDestination(TransferSource from, EditParent source, string resolvedDestination,
        string destination)
    {
        if (source.Handle.ReadResolvedPath() is not { } resolvedSource)
            return new EntryEditOutcome.UnresolvedPath(source.Path);

        var sourcePath = resolvedSource.AsSpan().TrimEnd('\\');
        var targetPath = resolvedDestination.AsSpan().TrimEnd('\\');
        if (from is TransferSource.Folder)
            return IsAtOrBelow(sourcePath, targetPath) || IsAtOrBelow(targetPath, sourcePath)
                ? new EntryEditOutcome.DestinationInsideSource(destination) : null;

        if (targetPath.Length <= sourcePath.Length || !IsAtOrBelow(sourcePath, targetPath))
            return null;

        var first = targetPath[(sourcePath.Length + 1)..];
        var separator = first.IndexOf('\\');
        if (separator >= 0)
            first = first[..separator];
        var comparison = source.Handle.IsCaseSensitiveDirectory() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        foreach (var selected in ((TransferSource.Selection)from).Entries)
        {
            if (selected.IsDirectory && first.Equals(selected.Name, comparison))
                return new EntryEditOutcome.DestinationInsideSource(destination);
        }
        return null;
    }

    private sealed record SelectedDestination(EditParentOpen Parent, string? Name = null);
}
