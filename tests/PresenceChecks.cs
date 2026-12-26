using Syno.Files;
using Syno.SyCo;
using Syno.SyCo.Commands;
using Syno.SyCo.Models;
using Syno.SyCo.Services;
using Syno.SyCo.Services.Desktop;
using Syno.SyCo.Services.Storage;
using Syno.SyCo.ViewModels;
using Windows.System;

/// <summary>
/// The window's presence in Windows: the notification icon's tooltip names the running work, a shortcut from any
/// program cannot take a key from every program, the sign-in entry and the settings keep what the person chose, and
/// a window in the notification area stops the work of the page it hides.
/// </summary>
static class PresenceChecks
{
    internal static async Task CheckAsync()
    {
        CheckTip();
        CheckGlobalShortcutKeys();
        CheckSignIn();
        var root = Directory.CreateTempSubdirectory("pSyCo-Presence-");
        try
        {
            await CheckSavedSettingsAsync(root.FullName);
            await CheckVisiblePageAsync(root.FullName);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    private static void CheckTip()
    {
        Check(NotificationTip.For(0, null) == "pSyCo", "The idle tooltip was not the product's name.");
        Check(NotificationTip.For(1, "Copying · 3 of 12") == "pSyCo · Copying · 3 of 12",
            "The tooltip of one operation did not show its status.");
        Check(NotificationTip.For(3, "Copying · 3 of 12") == "pSyCo · 3 operations · Copying · 3 of 12",
            "The tooltip of several operations did not count them.");
        var longTip = NotificationTip.For(2, new string('x', 300));
        Check(longTip.Length == NotificationTip.MaxLength && longTip.EndsWith('…'),
            "A long tooltip was not shortened to what Windows shows.");
    }

    private static void CheckGlobalShortcutKeys()
    {
        Check(!GlobalShortcuts.Accepts(new(VirtualKey.F, VirtualKeyModifiers.Control)) &&
            !GlobalShortcuts.Accepts(new(VirtualKey.F5, VirtualKeyModifiers.Shift)) && !GlobalShortcuts.Accepts(new(VirtualKey.F12)),
            "A shortcut from any program took a key with fewer than two modifiers.");
        Check(GlobalShortcuts.Accepts(new(VirtualKey.F, VirtualKeyModifiers.Control | VirtualKeyModifiers.Menu)) &&
            GlobalShortcuts.Accepts(new(VirtualKey.S, VirtualKeyModifiers.Windows)),
            "A shortcut from any program refused Ctrl+Alt or the Windows key.");
    }

    private static void CheckSignIn()
    {
        Check(SignInStart.Command(@"C:\Program Files\pSyCo\pSyCo.exe", null) == "\"C:\\Program Files\\pSyCo\\pSyCo.exe\" --sign-in",
            "The sign-in entry did not quote the program.");
        Check(SignInStart.Command(@"C:\pSyCo\pSyCo.exe", @"D:\") == "\"C:\\pSyCo\\pSyCo.exe\" --sign-in --data-dir \"D:\\\\\"",
            "The sign-in entry let a data folder's last backslash hide the closing quote.");
        var request = StartRequest.Parse(["--sign-in", "--data-dir", @"D:\"], @"C:\");
        Check(request.IsSignIn && request.DataFolder == @"D:\" && request.Problems.IsEmpty,
            "A start at sign-in was not recognized, or lost its data folder.");
    }

    // A key with one modifier, written by hand, is left out; keep-running and a valid key survive a restart.
    private static async Task CheckSavedSettingsAsync(string folder)
    {
        await File.WriteAllTextAsync(Path.Join(folder, "settings.json"), """
            { "keepRunning": true, "showSearchShortcut": "Ctrl+F", "showCommanderShortcut": "Ctrl+Alt+C" }
            """);
        var file = await PreferencesFile.OpenAsync(folder);
        var commanderKey = new Shortcut(VirtualKey.C, VirtualKeyModifiers.Control | VirtualKeyModifiers.Menu);
        Check(file.Current.KeepRunning && file.Current.ShowSearchShortcut is null && file.Current.ShowCommanderShortcut == commanderKey,
            "The settings file lost keep-running or a valid key, or kept a key with one modifier.");

        var searchKey = new Shortcut(VirtualKey.S, VirtualKeyModifiers.Windows | VirtualKeyModifiers.Shift);
        await file.UpdateAsync(current => current with { KeepRunning = false, ShowSearchShortcut = searchKey });
        var reopened = await PreferencesFile.OpenAsync(folder);
        Check(!reopened.Current.KeepRunning && reopened.Current.ShowSearchShortcut == searchKey &&
            reopened.Current.ShowCommanderShortcut == commanderKey,
            "Keep-running or a shortcut from any program did not survive a restart.");
    }

    /// <summary>
    /// A page's model works only while its page is the visible one, and a window in the notification area shows no
    /// page. The Commander page keeps its work there.
    /// </summary>
    private static async Task CheckVisiblePageAsync(string folder)
    {
        var commander = new Commander(TabChecks.Opened(folder, folder), new Engine(new Folders(index: null)));
        var shell = new MainViewModel(() => { }, commander, (_, _) => { }, _ => Task.FromResult<string?>(null));
        var operations = new Operations(commander, FileOperations.OpenAsync(Path.Join(folder, "recovery")),
            _ => Task.FromResult(DeleteChoice.Cancel), _ => Task.CompletedTask);
        var lanes = new OperationLanes(operations, new Problems(operations), shell, _ => Task.FromResult(false), _ => Task.FromResult(false));
        Search? search = null;
        try
        {
            shell.Show(PageId.Search);
            search = new Search(new FileSearch(index: null), shell, _ => Task.CompletedTask);
            Check(search.IsShown && !commander.IsShown && !lanes.IsAttached,
                "A Search created on the Search page did not start, or a hidden page kept working.");
            shell.SetInNotificationArea(true);
            Check(shell.VisiblePage is null && !search.IsShown, "Search kept working while the window was in the notification area.");
            shell.Show(PageId.Commander);
            Check(commander.IsShown && shell.VisiblePage is null,
                "The Commander page stopped its work in the notification area, or a page showed there.");
            shell.SetInNotificationArea(false);
            Check(shell.VisiblePage == PageId.Commander && !search.IsShown,
                "Returning from the notification area showed another page than Commander.");

            shell.Show(PageId.Operations);
            Check(lanes.IsAttached && !commander.IsShown, "File operations did not observe the operations while it showed.");
            shell.Back();
            Check(!lanes.IsAttached && commander.IsShown, "File operations kept observing the operations after Back.");

            shell.Show(PageId.Settings);
            Check(shell.VisiblePage == PageId.Settings, "The Settings page did not count as visible while it showed.");
            shell.SetInNotificationArea(true);
            Check(shell.VisiblePage is null,
                "The Settings page counted as visible in the notification area, so its index reads went on.");
        }
        finally
        {
            if (search is not null)
                await search.CloseAsync();
            await operations.CloseAsync();
            commander.Close();
        }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
