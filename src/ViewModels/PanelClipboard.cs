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
    internal async Task PutFilesAsync(bool move) => await PutFilesAsync(await CapturePathsAsync(), move);

    /// <summary>Puts the entries at <paramref name="paths"/> on the clipboard, as File Explorer's Cut or Copy does.</summary>
    internal async Task PutFilesAsync(IReadOnlyList<string> paths, bool move)
    {
        if (paths.Count == 0)
            return;
        if (ShellItem.DescribeClipboard(await FileClipboard.PutAsync(paths, move)) is { } failure)
            await showNotice(failure);
    }

    /// <summary>Puts the selection's paths or names on the clipboard as text, one to a line.</summary>
    internal async Task PutTextAsync(bool fullPaths) => await PutTextAsync(await CapturePathsAsync(), fullPaths);

    /// <summary>Puts <paramref name="paths"/>, or their names, on the clipboard as text, one to a line.</summary>
    internal async Task PutTextAsync(IReadOnlyList<string> paths, bool fullPaths)
    {
        if (paths.Count == 0)
            return;
        var text = string.Join("\r\n", fullPaths ? paths : paths.Select(Path.GetFileName));
        if (ShellItem.DescribeClipboard(await ShellItem.CopyTextAsync(text)) is { } failure)
            await showNotice(failure);
    }

    /// <summary>
    /// Puts the selection's paths on the clipboard in their \\server\share form, as Total Commander's "Copy names with
    /// UNC path" does. An entry without one gives its local path, and a notice counts those.
    /// </summary>
    internal async Task PutNetworkPathsAsync()
    {
        var paths = await CapturePathsAsync();
        if (paths.IsEmpty)
            return;
        var network = await NetworkPath.ResolveAsync(paths);
        if (ShellItem.DescribeClipboard(await ShellItem.CopyTextAsync(string.Join("\r\n", network.Paths))) is { } failure)
            await showNotice(failure);
        else if (network.Local > 0)
            await showNotice(Strings.FormatCount("panel", "no_network_path", network.Local));
    }

    /// <summary>Puts the folder of the panel that is not active on the clipboard as text.</summary>
    internal Task PutOtherPathAsync() => PutTextAsync([commander.OtherTab.Path], fullPaths: true);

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
            await showNotice(Strings.Get("panel", "clipboard_empty"));
            return;
        }

        var kind = files.IsMove ? FileOperationKind.Move : FileOperationKind.Copy;
        if (await operations.TransferPathsAsync(kind, files.Paths, destination) is not { } transfers)
            return;
        if (files.IsMove && transfers.Started > 0)
            await FileClipboard.ClearAsync(files);
        if (transfers.Skipped > 0)
            await showNotice(Strings.FormatCount("panel", "clipboard_missing", transfers.Skipped));
    }

    /// <summary>Copies or moves files dropped on a panel into <paramref name="destination"/>, as a paste
    /// does: the drop is a paste whose files and destination the drag named.</summary>
    internal async Task DropAsync(FileOperationKind kind, IReadOnlyList<string> paths, string destination)
    {
        if (commander.Left.IsInsideArchive(destination) || commander.Right.IsInsideArchive(destination))
        {
            await showNotice(Strings.Get("panel", "drop_into_archive"));
            return;
        }
        if (await operations.TransferPathsAsync(kind, paths, destination) is { Skipped: > 0 } transfers)
            await showNotice(Strings.FormatCount("panel", "drop_missing", transfers.Skipped));
    }

    private Task<ImmutableArray<string>> CapturePathsAsync() => commander.ActiveTab.CaptureSelection() is { } snapshot
        ? Task.Run(() => snapshot.SelectedPaths(CancellationToken.None))
        : Task.FromResult(ImmutableArray<string>.Empty);
}
