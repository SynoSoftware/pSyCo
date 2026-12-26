using System.IO.Compression;
using Syno.Files;
using Syno.SyCo;
using Syno.SyCo.Commands;
using Syno.SyCo.Models;
using Syno.SyCo.Services;
using Syno.SyCo.ViewModels;

/// <summary>
/// Menus and keys show each command's last announced answer and check. After every step of a session on a real
/// temporary folder, both equal a fresh evaluation, and a command whose answer did not change announced nothing.
/// </summary>
static class CommandAvailabilityChecks
{
    internal static async Task CheckAsync()
    {
        var root = Directory.CreateTempSubdirectory("pSyCo-CommandAvailability-");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var commander = new Commander(new ViewState(), new Engine(new Folders(index: null)));
        string?[] viewed = [];
        var window = new MainViewModel(() => { }, commander, (_, _) => { }, _ => Task.FromResult<string?>(null),
            _ => Task.CompletedTask, (_, _) => Task.CompletedTask,
            actions: new CommandActions
            {
                RequestFilterMask = _ => Task.FromResult<NameMask?>(null),
                View = (files, index) => viewed = [.. files.Select(static file => Path.GetFileName(file)), index.ToString()],
            });
        var commands = window.Commands.All;
        var announced = commands.ToDictionary(command => command, _ => 0);
        foreach (var command in commands)
            command.CanExecuteChanged += (_, _) => announced[command]++;
        var tab = commander.ActiveTab;
        try
        {
            File.WriteAllText(Path.Join(root.FullName, "a.txt"), "a");
            var hidden = Path.Join(root.FullName, "hidden.txt");
            File.WriteAllText(hidden, "hidden");
            File.SetAttributes(hidden, File.GetAttributes(hidden) | FileAttributes.Hidden);
            File.WriteAllText(Path.Join(root.CreateSubdirectory("sub").FullName, "deep.txt"), "deep");
            using (var archive = ZipFile.Open(Path.Join(root.FullName, "pack.zip"), ZipArchiveMode.Create))
            using (var writer = new StreamWriter(archive.CreateEntry("inside.txt").Open()))
                writer.Write("inside");

            Settled("the start");

            await tab.NavigateAsync(root.FullName).WaitAsync(deadline.Token);
            Settled("opening a folder", (CommandId.SelectAll, 1));

            var file = tab.Rows.Single(row => row.Name == "a.txt");
            tab.SetMarksAndFocus([], file);
            Settled("moving the cursor to a file", (CommandId.Rename, 1), (CommandId.SelectAll, 0), (CommandId.NewFolder, 0));

            tab.SetMarksAndFocus([file], file);
            Settled("marking the file", (CommandId.ClearSelection, 1), (CommandId.Rename, 0), (CommandId.Delete, 0));

            await tab.OpenAsync(tab.Rows.Single(row => row.Name == "pack.zip")).WaitAsync(deadline.Token);
            Check(tab.Archive is not null, "Enter on a ZIP did not open it.");
            Settled("entering an archive", (CommandId.NewFolder, 1), (CommandId.SelectAll, 0));

            await tab.UpAsync().WaitAsync(deadline.Token);
            Check(tab.Archive is null && tab.Path == root.FullName, "Going up from the archive's root did not return to its folder.");
            Settled("leaving the archive", (CommandId.NewFolder, 1));

            file = tab.Rows.Single(row => row.Name == "a.txt");
            tab.SetMarksAndFocus([], file);
            Settled("moving the cursor to the file again");
            tab.SetMarksAndFocus([.. tab.Rows.Where(static row => row.Name is "a.txt" or "pack.zip" or "sub").Reverse()], file);
            Named(CommandId.View).Execute(null);
            Check(viewed is ["pack.zip", "a.txt", "1"],
                "View did not get the marked files in the order the panel shows them, without the folder.");
            tab.SetMarksAndFocus([], file);
            Settled("viewing the marked files");
            var shown = tab.Rows.Count;
            Named(CommandId.ToggleHiddenFiles).Execute(null);
            Check(tab.Rows.Count != shown, "Hidden files did not change the rows the panel shows.");
            Settled("toggling hidden files", (CommandId.Rename, 0), (CommandId.SelectAll, 0));

            Named(CommandId.ShowOnlyPrograms).Execute(null);
            Check(Named(CommandId.FilterByMask).IsOn == false, "Filter by mask was checked for Show only programs' own mask.");
            Settled("showing only programs");
            Named(CommandId.ShowOnlyPrograms).Execute(null);
            Settled("showing every entry again");

            Named(CommandId.QuickView).Execute(null);
            Check(commander.Cover == PanelCover.QuickView && Named(CommandId.QuickView).IsOn == true,
                "Ctrl+Q did not open Quick View, or its menu item was not checked.");
            Settled("opening Quick View", (CommandId.Rename, 0), (CommandId.SelectAll, 0));
            Named(CommandId.QuickView).Execute(null);
            Settled("closing Quick View", (CommandId.SelectAll, 0));

            // Each batch of the branch view's results publishes Search and Rows; the folder commands keep their answer.
            await tab.ToggleBranchAsync().WaitAsync(deadline.Token);
            Check(tab.Search is { IsBranch: true, State: PanelSearchState.Finished } && Named(CommandId.BranchView).IsOn == true,
                "The branch view did not end, or its menu item was not checked.");
            Settled("a branch view that ended", (CommandId.NewFolder, 0), (CommandId.SelectAll, 0));
            tab.EndSearch();
            Check(Named(CommandId.BranchView).IsOn == false, "Branch view stayed checked after the folder showed again.");
            Settled("leaving the branch view", (CommandId.NewFolder, 0));

            Named(CommandId.LockTab).Execute(null);
            Check(tab.Lock == TabLock.Locked && Named(CommandId.LockTab).IsOn == true &&
                Named(CommandId.LockTabAllowingFolderChanges).IsOn == false,
                "Lock tab did not lock the active tab, or the wrong lock was checked.");
            Settled("locking the tab", (CommandId.ShowAllEntries, 0), (CommandId.GoToLockedFolder, 0));
            Named(CommandId.LockTab).Execute(null);
            Settled("unlocking the tab");

            Named(CommandId.ShowSearch).Execute(null);
            Check(window.Page == PageId.Search, "Show Search did not show the Search page.");
            Settled("showing the Search page", (CommandId.SelectAll, 1), (CommandId.ShowOperations, 0));
            Named(CommandId.Inspector).Execute(null);
            Settled("switching the Search inspector");

            // The tab reads its folder again when it shows; the read publishes its rows.
            var readAgain = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void OnRows(object? sender, System.ComponentModel.PropertyChangedEventArgs change)
            {
                if (change.PropertyName == nameof(Tab.Rows))
                    readAgain.TrySetResult();
            }
            tab.PropertyChanged += OnRows;
            window.Back();
            Check(window.Page == PageId.Commander, "Back did not return to the Commander page.");
            Settled("returning to Commander", (CommandId.SelectAll, 1), (CommandId.ShowOperations, 0));
            await readAgain.Task.WaitAsync(deadline.Token);
            tab.PropertyChanged -= OnRows;
            Settled("reading the folder again after Search");
        }
        finally
        {
            commander.Close();
            root.Delete(recursive: true);
        }

        Command Named(CommandId id) => commands.Single(command => command.Id == id);

        // Every command's last announced answer is the live one, and each named command announced this many changes
        // since the step before.
        void Settled(string step, params (CommandId Id, int Changes)[] expected)
        {
            var stale = commands.Where(command => command.LastAnswer != command.CanExecute(null) || command.IsOn != command.ReadIsOn())
                .Select(command => command.Id).ToArray();
            Check(stale.Length == 0,$"After {step}, menus and keys kept a stale answer for {string.Join(", ", stale)}.");
            foreach (var (id, changes) in expected)
                Check(announced[Named(id)] == changes, $"After {step}, {id} announced {announced[Named(id)]} changes instead of {changes}.");
            foreach (var command in commands)
                announced[command] = 0;
        }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
