using System.Collections.Immutable;
using Syno.SyCo.Services.Desktop;

namespace Syno.SyCo.ViewModels;

/// <summary>What Create shortcut asks about.</summary>
/// <param name="Targets">The full paths of the entries that get a shortcut.</param>
/// <param name="Folder">The panel's folder, which a relative destination starts from.</param>
/// <param name="Destination">The folder offered for the shortcuts; empty when the other panel shows none.</param>
internal sealed record ShortcutPrompt(ImmutableArray<string> Targets, string Folder, string Destination)
{
    /// <returns>The folder <paramref name="text"/> names; null when it is not a valid path.</returns>
    internal string? Resolve(string text)
    {
        var typed = text.Trim();
        if (typed.Length == 0 || typed.IndexOfAny(['*', '?', '"', '<', '>', '|']) >= 0)
            return null;
        try
        {
            return Path.GetFullPath(typed, Folder);
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or IOException)
        {
            return null;
        }
    }
}

/// <param name="Replace">Shortcuts that are already there are written over; otherwise they stay.</param>
internal sealed record ShortcutOptions(string Folder, bool Replace);

/// <summary>
/// The Windows shell's own windows and programs for the active panel: Properties, File Explorer
/// the editor and Open with. Without a selection Properties and Show in File Explorer show the panel's folder.
/// </summary>
/// <param name="editor">Reads the full path of the program Edit opens files in; empty for the Edit command of the file's type.</param>
/// <param name="viewer">Reads the full path of the external viewer; empty when the person chose none.</param>
internal sealed class PanelShell(Commander commander, Func<string, Task> showNotice, Func<string> editor, Func<string> viewer)
{
    /// <summary>Shows one Properties sheet for the selected entries, or the folder's without a selection.</summary>
    internal async Task ShowPropertiesAsync() => await ShowPropertiesAsync(await CaptureAsync());

    internal async Task ShowFolderPropertiesAsync()
    {
        var tab = commander.ActiveTab;
        if (tab.HasFolder)
            await ShowPropertiesAsync([tab.Path]);
    }

    internal async Task ShowInExplorerAsync()
    {
        var paths = await CaptureAsync();
        if (paths.Count == 0)
            return;
        if (await ShellItem.ShowInExplorerAsync(paths) is { } failed &&
            ShellOpen.Describe(failed.Error, NameOf(failed.Path)) is { } failure)
            await showNotice(failure);
    }

    /// <summary>Opens the panel's folder itself in File Explorer.</summary>
    internal async Task OpenFolderInExplorerAsync()
    {
        var tab = commander.ActiveTab;
        if (!tab.HasFolder)
            return;
        var folder = tab.Path;
        if (ShellOpen.Describe(await ShellOpen.ExploreAsync(folder), NameOf(folder)) is { } failure)
            await showNotice(failure);
    }

    /// <summary>Opens the file under the cursor in an editor.</summary>
    internal async Task EditAsync()
    {
        if (commander.ActiveTab.Current is { Entry.IsDirectory: false } row)
            await EditAsync(Path.Join(row.Folder, row.Name));
    }

    /// <summary>Shows Windows' Open with dialog for the file under the cursor.</summary>
    internal async Task OpenWithAsync()
    {
        if (commander.ActiveTab.Current is not { Entry.IsDirectory: false } row)
            return;
        var file = Path.Join(row.Folder, row.Name);
        if (ShellOpen.Describe(await ShellOpen.OpenWithAsync(file, row.Folder), row.Name) is { } failure)
            await showNotice(failure);
    }

    /// <summary>Opens the file under the cursor in the external viewer, as Total Commander's Alt+F3 does.</summary>
    internal async Task ViewExternallyAsync()
    {
        if (commander.ActiveTab.Current is not { Entry.IsDirectory: false } row)
            return;
        if (viewer() is not { Length: > 0 } program)
        {
            await showNotice(Strings.Get("panel", "no_viewer"));
            return;
        }
        if (ShellOpen.DescribeProgram(await ShellOpen.StartAsync(program, Path.Join(row.Folder, row.Name), row.Folder), program)
            is { } failure)
            await showNotice(failure);
    }

    /// <summary>Opens <paramref name="file"/>, a full path, in an editor.</summary>
    internal async Task EditAsync(string file)
    {
        var folder = Path.GetDirectoryName(file)!;
        var failure = editor() is { Length: > 0 } program
            ? ShellOpen.DescribeProgram(await ShellOpen.StartAsync(program, file, folder), program)
            : ShellOpen.Describe(await ShellOpen.EditAsync(file, folder), Path.GetFileName(file));
        if (failure is not null)
            await showNotice(failure);
    }

    /// <summary>
    /// Writes a shortcut file to each marked entry, or to the cursor's, as Total Commander's Ctrl+Shift+F5 does. The
    /// panel that shows the folder lists the new files by itself, so only what was not written gives a notice.
    /// </summary>
    internal async Task CreateShortcutsAsync(Tab tab, string destination, Func<ShortcutPrompt, Task<ShortcutOptions?>> ask)
    {
        if (tab.CaptureSelection() is not { } snapshot)
            return;
        var folder = tab.Path;
        var targets = await Task.Run(() => snapshot.SelectedPaths(CancellationToken.None));
        if (targets.IsEmpty || await ask(new ShortcutPrompt(targets, folder, destination)) is not { } options)
            return;
        var outcomes = await ShellLink.CreateAsync(targets, options.Folder, options.Replace);
        if (Describe(outcomes, options.Folder) is { } problems)
            await showNotice(problems);
    }

    /// <returns>What was written and what was not, each failure by name up to a limit; null when every shortcut was written.</returns>
    internal static string? Describe(ImmutableArray<ShortcutOutcome> outcomes, string folder)
    {
        const int NamedFailures = 3;
        var written = outcomes.Count(static outcome => outcome.IsWritten);
        if (written == outcomes.Length)
            return null;
        if (outcomes.All(static outcome => outcome.Error == ShellLink.ErrorPathNotFound))
            return Strings.Format("links", "no_folder", folder);

        List<string> sentences = [Strings.Format("links", "created", written, outcomes.Length)];
        if (outcomes.Where(static outcome => outcome.Exists).ToArray() is [var first, ..] kept)
            sentences.Add(Strings.FormatCount("links", "kept", kept.Length, NameOf(first.Target)));
        var failed = outcomes.Where(static outcome => outcome.Error != 0).ToArray();
        sentences.AddRange(failed.Take(NamedFailures).Select(static outcome => outcome.Error == ShellLink.ErrorAccessDenied
            ? Strings.Format("links", "access_denied", NameOf(outcome.Target))
            : Strings.Format("links", "failed", NameOf(outcome.Target), outcome.Error)));
        if (failed.Length > NamedFailures)
            sentences.Add(Strings.FormatCount("links", "more_failed", failed.Length - NamedFailures));
        return string.Join(" ", sentences);
    }

    /// <summary>Shows one Properties sheet for the entries at <paramref name="paths"/>.</summary>
    internal async Task ShowPropertiesAsync(IReadOnlyList<string> paths)
    {
        if (paths.Count == 0)
            return;
        if (await ShellItem.ShowPropertiesAsync(paths) is { } failed &&
            ShellOpen.Describe(failed.Error, NameOf(failed.Path)) is { } failure)
            await showNotice(failure);
    }

    // A drive root has no file name, so its path names it.
    private static string NameOf(string path) => Path.GetFileName(path) is { Length: > 0 } name ? name : path;

    private async Task<IReadOnlyList<string>> CaptureAsync()
    {
        var tab = commander.ActiveTab;
        if (!tab.HasFolder)
            return [];
        var folder = tab.Path;
        var selected = tab.CaptureSelection() is { } snapshot
            ? await Task.Run(() => snapshot.SelectedPaths(CancellationToken.None)) : [];
        return selected.IsEmpty ? [folder] : selected;
    }
}
