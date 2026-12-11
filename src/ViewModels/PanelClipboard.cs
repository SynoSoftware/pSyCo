using System.Collections.Immutable;
using Syno.Files;
using Syno.SyCo.Services.Desktop;

namespace Syno.SyCo.ViewModels;

/// <summary>
/// The clipboard commands of the active panel: files as File Explorer cuts, copies and pastes
/// them, and names or paths as text. Success shows nothing; a failure shows one notice.
/// </summary>
internal sealed class PanelClipboard(Commander commander, Operations operations, Func<string, Task> showNotice)
{
    internal async Task PutFilesAsync(bool move)
    {
        var paths = await CapturePathsAsync();
        if (paths.IsEmpty)
            return;
        if (ShellItem.DescribeClipboard(await FileClipboard.PutAsync(paths, move)) is { } failure)
            await showNotice(failure);
    }

    /// <summary>Puts the selection's paths or names on the clipboard as text, one to a line.</summary>
    internal async Task PutTextAsync(bool fullPaths)
    {
        var paths = await CapturePathsAsync();
        if (paths.IsEmpty)
            return;
        var text = string.Join("\r\n", fullPaths ? paths : paths.Select(Path.GetFileName));
        if (ShellItem.DescribeClipboard(await ShellItem.CopyTextAsync(text)) is { } failure)
            await showNotice(failure);
    }

    /// <summary>
    /// Pastes into the active panel's folder with the engine: cut files move and copied files copy,
    /// whichever program put them on the clipboard.
    /// </summary>
    internal async Task PasteAsync()
    {
        var tab = commander.ActiveTab;
        if (!tab.HasFolder)
            return;
        var destination = tab.Path;
        if (await FileClipboard.ReadAsync() is not { } files)
        {
            await showNotice("The clipboard holds no files.");
            return;
        }

        var kind = files.IsMove ? FileOperationKind.Move : FileOperationKind.Copy;
        if (await operations.TransferPathsAsync(kind, files.Paths, destination) is not { } transfers)
            return;
        if (files.IsMove && transfers.Started > 0)
            await FileClipboard.ClearAsync(files);
        if (transfers.Skipped > 0)
            await showNotice(transfers.Skipped == 1 ? "1 item on the clipboard was not found."
                : $"{transfers.Skipped:N0} items on the clipboard were not found.");
    }

    /// <summary>Copies or moves files dropped on a panel into <paramref name="destination"/>, as a paste
    /// does: the drop is a paste whose files and destination the drag named.</summary>
    internal async Task DropAsync(FileOperationKind kind, IReadOnlyList<string> paths, string destination)
    {
        if (commander.Left.Archive is { } left && Models.FolderRows.InnerPath(left.Path, destination) is not null ||
            commander.Right.Archive is { } right && Models.FolderRows.InnerPath(right.Path, destination) is not null)
        {
            await showNotice("Archives open read only, so nothing can be dropped into one.");
            return;
        }
        if (await operations.TransferPathsAsync(kind, paths, destination) is { Skipped: > 0 } transfers)
            await showNotice(transfers.Skipped == 1 ? "1 dropped item was not found."
                : $"{transfers.Skipped:N0} dropped items were not found.");
    }

    private Task<ImmutableArray<string>> CapturePathsAsync() => commander.ActiveTab.CaptureSelection() is { } snapshot
        ? Task.Run(() => snapshot.SelectedPaths(CancellationToken.None))
        : Task.FromResult(ImmutableArray<string>.Empty);
}
