using System.Collections.Immutable;
using Syno.Files;
using Windows.ApplicationModel.DataTransfer;
using Windows.ApplicationModel.DataTransfer.DragDrop;

namespace Syno.SyCo.Models;

/// <summary>
/// The files a drag brings to a panel, read once when the drag enters it, and File Explorer's rules for
/// what a drop of them into a folder does.
/// </summary>
internal sealed class DroppedFiles
{
    private readonly HashSet<string> _paths;
    private readonly HashSet<string> _folders;
    private readonly HashSet<string> _roots;

    private DroppedFiles(ImmutableArray<string> paths)
    {
        Paths = paths;
        _paths = new(paths.Select(Path.TrimEndingDirectorySeparator), StringComparer.OrdinalIgnoreCase);
        _folders = new(StringComparer.OrdinalIgnoreCase);
        _roots = new(StringComparer.OrdinalIgnoreCase);
        foreach (var path in paths)
        {
            if (Path.GetDirectoryName(path) is { } folder)
                _folders.Add(Path.TrimEndingDirectorySeparator(folder));
            _roots.Add(Path.GetPathRoot(path) ?? path);
        }
    }

    internal ImmutableArray<string> Paths { get; }

    /// <summary>The dropped items that have a path on a disk or a share. An item without one, such as a
    /// mail program's attachment, is left out, because the engine copies paths.</summary>
    /// <returns>Null when no item has a path.</returns>
    internal static DroppedFiles? From(IEnumerable<string?> paths)
    {
        var usable = ImmutableArray.CreateBuilder<string>();
        foreach (var path in paths)
        {
            if (!string.IsNullOrEmpty(path) && Path.IsPathFullyQualified(path))
                usable.Add(path);
        }
        return usable.Count == 0 ? null : new(usable.DrainToImmutable());
    }

    /// <summary>
    /// What a drop into <paramref name="destination"/> does, as File Explorer decides it: a move when every
    /// file is on the folder's volume, else a copy; Ctrl forces a copy and Shift a move, each only where the
    /// source allows it.
    /// </summary>
    /// <returns>Null when the drop does nothing: Alt or Ctrl+Shift ask for shortcuts, which pSyCo does not
    /// make; the destination is a dropped folder or inside one; or a move would leave every file where it is.</returns>
    internal FileOperationKind? KindFor(string destination, DataPackageOperation allowed, DragDropModifiers keys)
    {
        var control = keys.HasFlag(DragDropModifiers.Control);
        var shift = keys.HasFlag(DragDropModifiers.Shift);
        if (keys.HasFlag(DragDropModifiers.Alt) || (control && shift))
            return null;

        var canCopy = allowed.HasFlag(DataPackageOperation.Copy);
        var canMove = allowed.HasFlag(DataPackageOperation.Move);
        var folder = Path.TrimEndingDirectorySeparator(destination);
        var sameVolume = _roots.Count == 1 && _roots.Contains(Path.GetPathRoot(folder) ?? folder);
        FileOperationKind? kind = control ? (canCopy ? FileOperationKind.Copy : null)
            : shift ? (canMove ? FileOperationKind.Move : null)
            : sameVolume && canMove ? FileOperationKind.Move
            : canCopy ? FileOperationKind.Copy
            : canMove ? FileOperationKind.Move
            : null;
        if (kind is null || IsDroppedOrInside(folder))
            return null;
        if (kind == FileOperationKind.Move && _folders.Count == 1 && _folders.Contains(folder))
            return null;
        return kind;
    }

    /// <summary>
    /// What the menu of a right-button drop into <paramref name="destination"/> offers, as File Explorer's
    /// menu does: Copy and Move where <see cref="KindFor"/> allows each, and as its default the operation a
    /// left-button drop with the same keys would start.
    /// </summary>
    /// <returns>Null when a left-button drop there would do nothing.</returns>
    internal DropChoices? ChoicesFor(string destination, DataPackageOperation allowed, DragDropModifiers keys) =>
        KindFor(destination, allowed, keys) is { } preferred
            ? new DropChoices(preferred,
                KindFor(destination, allowed, DragDropModifiers.Control) == FileOperationKind.Copy,
                KindFor(destination, allowed, DragDropModifiers.Shift) == FileOperationKind.Move)
            : null;

    private bool IsDroppedOrInside(string folder)
    {
        for (string? current = folder; current is not null; current = Path.GetDirectoryName(current))
        {
            if (_paths.Contains(Path.TrimEndingDirectorySeparator(current)))
                return true;
        }
        return false;
    }
}

/// <summary>The items of a right-button drop's menu.</summary>
/// <param name="Default">The item Enter runs, shown in bold.</param>
internal readonly record struct DropChoices(FileOperationKind Default, bool CanCopy, bool CanMove);
