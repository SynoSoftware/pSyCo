using System.Collections.Immutable;
using System.ComponentModel;
using System.Text;
using Syno.Files;
using Syno.SyCo;
using Syno.SyCo.Services.Desktop;
using Syno.SyCo.Services.Storage;
using Syno.SyCo.ViewModels;

/// <summary>
/// The Multi-Rename page's batch steps: Edit names with a wrong count of lines gives no names, a loaded file's invalid
/// name marks only its row, a moved row takes the counter value of its new place, Next step lets a second rule read the
/// first rule's names while Undo still reverses only the last batch, and a history text taken out stays out after a restart.
/// </summary>
static class MultiRenameChecks
{
    internal static async Task CheckAsync()
    {
        var root = Directory.CreateTempSubdirectory("pSyCo-MultiRenameSteps-");
        var folder = root.CreateSubdirectory("files").FullName;
        var data = root.CreateSubdirectory("data").FullName;
        foreach (var name in new[] { "a.txt", "b.txt", "c.txt", "x.txt" })
            await File.WriteAllTextAsync(Path.Join(folder, name), name);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = deadline.Token;
        var session = (await FileOperations.OpenAsync(Path.Join(root.FullName, "recovery"), cancellationToken: token)).Operations;
        var rulesFile = new RenameRulesFile(data);
        var typedName = "";
        var replaces = false;
        List<string> asked = [];
        var batch = new RenameBatch(
            async (rows, names) => await session.StartRename(rows, names).Completion,
            async (report, _) => await session.UndoRename(report).Completion,
            new(_ => Task.FromResult(true), _ => Task.FromResult<string?>(typedName), AskReplaceAsync, _ => Task.FromResult(true)),
            () => Task.FromResult<ClipboardTextRead>(new ClipboardTextRead.NoText()), LoadRulesAsync(), rulesFile.SaveAsync);
        try
        {
            batch.Open(Draft(folder, "a.txt", "b.txt", "c.txt"));
            var shown = await NamesAsync(batch, token);
            Check(shown.Text == "a.txt\r\nb.txt\r\nc.txt", "Edit names did not list the new names in the list's order.");
            Check(batch.Scope == $"3 entries from {folder}", "The header did not say how many entries the list holds and from where.");

            Check(!await batch.SetNamesAsync(shown, "x.txt\r\ny.txt\r\n\r\n") &&
                  batch.Status == "2 names for 3 entries. Write one name on each line." &&
                  batch.Rows.All(row => !batch.IsEdited(row)),
                "Edit names with fewer lines than entries gave names, or did not say the two counts.");

            var list = Path.Join(root.FullName, "names.txt");
            await File.WriteAllTextAsync(list, "one.txt\r\nb<d.txt\r\nthree.txt\r\n", Encoding.Unicode);
            var loaded = await batch.ReadNamesFileAsync(list) ?? throw new InvalidOperationException("The names file did not load.");
            Check(await batch.SetNamesAsync(loaded, loaded.Text), "The names of a file with one line for each entry were not used.");
            await NamesAsync(batch, token);
            Check(batch.Rows is [{ NewName: "one.txt", State: RenameItemState.Changed }, { NewName: "b.txt", State: RenameItemState.Invalid },
                    { NewName: "three.txt", State: RenameItemState.Changed }],
                "A UTF-16 names file with an invalid name did not mark only that row as Not valid.");

            batch.Reset.Execute(null);
            batch.NameMask = "[N]-[C]";
            await NamesAsync(batch, token);
            Check(batch.Rows is [{ NewName: "a-1.txt" }, { NewName: "b-2.txt" }, { NewName: "c-3.txt" }],
                "The counter did not follow the list's order.");
            var moved = batch.Rows[1];
            batch.Move(moved, -1);
            await NamesAsync(batch, token);
            Check(batch.Rows is [{ NewName: "b-1.txt" } first, { NewName: "a-2.txt" }, { NewName: "c-3.txt" }] && first == moved,
                "A row moved up did not take the counter value of its new place.");

            batch.Rename.Execute(null);
            await UntilAsync(batch, () => batch.Rows.Count == 0 && batch.Undo.CanExecute(null), token);
            Check(File.Exists(Path.Join(folder, "b-1.txt")) && File.Exists(Path.Join(folder, "a-2.txt")),
                "The first batch did not rename in the moved order.");

            batch.Open(Draft(folder, "x.txt"));
            batch.NameMask = "[N]-one";
            await NamesAsync(batch, token);
            batch.NextStep.Execute(null);
            await UntilAsync(batch, () => batch.Status.StartsWith("Step 2.", StringComparison.Ordinal), token);
            await NamesAsync(batch, token);
            Check(batch.NameMask == "[N]" && batch.Rows is [{ NewName: "x-one.txt" }] &&
                  File.Exists(Path.Join(folder, "x.txt")) && batch.Undo.CanExecute(null),
                "Next step renamed something, kept the rules, lost the step's name, or dropped Undo of the last batch.");
            batch.NameMask = "[N]-two";
            await NamesAsync(batch, token);
            Check(batch.Rows is [{ NewName: "x-one-two.txt" }], "The second rule did not read the name of the first step.");

            batch.Rename.Execute(null);
            await UntilAsync(batch, () => batch.Rows.Count == 0, token);
            Check(File.Exists(Path.Join(folder, "x-one-two.txt")) && !File.Exists(Path.Join(folder, "x.txt")),
                "Rename did not give the entry the name of the last step in one batch.");
            batch.Undo.Execute(null);
            await UntilAsync(batch, () => batch.Status.StartsWith("Undid", StringComparison.Ordinal), token);
            Check(File.Exists(Path.Join(folder, "x.txt")) && !File.Exists(Path.Join(folder, "x-one-two.txt")) &&
                  File.Exists(Path.Join(folder, "b-1.txt")) && !batch.Undo.CanExecute(null),
                "Undo did not reverse both steps of the last batch, or reversed the batch before it.");

            foreach (var name in new[] { "m.txt", "n.txt" })
                await File.WriteAllTextAsync(Path.Join(folder, name), name);
            batch.Open(Draft(folder, "m.txt", "n.txt"));
            batch.NameMask = "photo";
            await NamesAsync(batch, token);
            batch.SetEdit(batch.Rows[0], "b<d.txt");
            await NamesAsync(batch, token);
            Check(batch.Rows is [{ State: RenameItemState.Invalid }, { NewName: "photo.txt", State: RenameItemState.Changed }],
                "A typed name that is not valid still took the rule's name from the next row.");
            batch.SetEdit(batch.Rows[0], "other.txt");
            await NamesAsync(batch, token);
            Check(batch.Rows is [{ NewName: "other.txt" }, { NewName: "photo.txt", State: RenameItemState.Changed }],
                "A typed name did not free the rule's name for the next row.");
            batch.SetEdit(batch.Rows[1], "other.txt");
            await NamesAsync(batch, token);
            Check(batch.Rows is [{ NewName: "other.txt" }, { NewName: "other (2).txt", State: RenameItemState.Numbered }],
                "Two rows with the same typed name did not show the number that Rename gives.");

            typedName = " Photos ";
            batch.NameMask = "[N]-first";
            await batch.SaveRulesAsync().WaitAsync(token);
            batch.NameMask = "[N]-second";
            await batch.SaveRulesAsync().WaitAsync(token);
            var (kept, _) = await new RenameRulesFile(data).LoadAsync();
            replaces = true;
            await batch.SaveRulesAsync().WaitAsync(token);
            var (replaced, _) = await new RenameRulesFile(data).LoadAsync();
            Check(asked.SequenceEqual(["Photos", "Photos"]) && kept.Find("Photos")?.Fields.Name == "[N]-first" &&
                  replaced.Find("Photos")?.Fields.Name == "[N]-second",
                "Save replaced a saved rename without the person's yes, or did not replace it after the yes.");

            await batch.ForgetAsync(RenameField.Name, "[N]-[C]");
            var (reloaded, _) = await new RenameRulesFile(data).LoadAsync();
            Check(!reloaded.NameMasks.Contains("[N]-[C]") && reloaded.NameMasks.Contains("[N]-two"),
                "A history text taken out came back after a restart, or took another text with it.");
        }
        finally
        {
            await batch.CloseAsync();
            await session.ShutdownAsync();
            root.Delete(recursive: true);
        }

        Task<bool> AskReplaceAsync(string name)
        {
            asked.Add(name);
            return Task.FromResult(replaces);
        }

        async Task<Syno.SyCo.Models.RenameRules> LoadRulesAsync() => (await rulesFile.LoadAsync()).Rules;
    }

    private static RenameDraft Draft(string folder, params string[] names) => new(
        [.. names.Select(name => new RenameRow(folder, new FolderEntry(name, FileAttributes.Normal, null, null)))],
        static (directory, name) => Path.Exists(Path.Join(directory, name)));

    /// <summary>Waits until the names shown belong to the rules and rows shown.</summary>
    private static async Task<RenameNames> NamesAsync(RenameBatch batch, CancellationToken token) =>
        await batch.ReadNamesAsync().WaitAsync(token) ?? throw new InvalidOperationException("The new names were not shown.");

    private static async Task UntilAsync(RenameBatch batch, Func<bool> done, CancellationToken token)
    {
        while (!done())
        {
            var changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            PropertyChangedEventHandler handler = (_, _) => changed.TrySetResult();
            batch.PropertyChanged += handler;
            try
            {
                if (!done())
                    await changed.Task.WaitAsync(token);
            }
            finally
            {
                batch.PropertyChanged -= handler;
            }
        }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
