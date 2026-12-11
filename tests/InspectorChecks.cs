using Syno.Files;
using Syno.SyCo;
using Syno.SyCo.Models;
using Syno.SyCo.Services;
using Syno.SyCo.ViewModels;

/// <summary>The inspector behind Quick View, on real temporary files: a hidden pane reads nothing, a newer cursor
/// position drops the older read, and a file that cannot be read still shows its facts and the reason.</summary>
static class InspectorChecks
{
    internal static async Task CheckAsync()
    {
        var root = Directory.CreateTempSubdirectory("pSyCo-Inspector-");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = deadline.Token;
        var commander = new Commander(new ViewState(), new Engine(new Folders(index: null)));
        var tab = commander.Left;
        var inspector = new Inspector();
        try
        {
            File.WriteAllText(Path.Join(root.FullName, "alpha.txt"), "alpha text");
            File.WriteAllText(Path.Join(root.FullName, "beta.txt"), "beta text");
            var locked = Path.Join(root.FullName, "locked.txt");
            File.WriteAllText(locked, "locked");
            await tab.NavigateAsync(root.FullName).WaitAsync(token);
            EntryRow Row(string name) => tab.Rows.Single(row => row.Name == name);

            List<string> pages = [];
            inspector.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName == nameof(Inspector.Preview) && inspector.Preview is InspectorPreview.Page page)
                    pages.Add(page.Text);
            };

            tab.SetMarksAndFocus([], Row("alpha.txt"));
            Check(inspector.Preview is null && inspector.Facts.IsEmpty, "The inspector took a cursor move while its pane was hidden.");
            // The pane shows and hides again before the cursor settles: the read of alpha.txt must end there.
            inspector.Follow(tab);
            inspector.Follow(null);
            tab.SetMarksAndFocus([], Row("beta.txt"));
            Check(inspector.Title == "alpha.txt", "A hidden inspector followed the cursor.");

            // Shown again, it reads the cursor's entry now. beta.txt's read starts after alpha.txt's would have, so a
            // read that the hidden pane did not cancel would show alpha.txt first.
            inspector.Follow(tab);
            await WaitUntilAsync(() => inspector.Preview is InspectorPreview.Page, token);
            Check(pages is ["beta text"] && inspector.Title == "beta.txt",
                "A hidden pane's read showed, or the pane did not read the cursor's entry when it showed again.");

            tab.SetMarksAndFocus([], Row("alpha.txt"));
            tab.SetMarksAndFocus([], Row("beta.txt"));
            tab.SetMarksAndFocus([], Row("alpha.txt"));
            await WaitUntilAsync(() => inspector.Preview is InspectorPreview.Page, token);
            Check(pages is ["beta text", "alpha text"] && inspector.Title == "alpha.txt",
                "The read of an entry the cursor left showed, or the entry under the cursor did not.");

            using (new FileStream(locked, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                tab.SetMarksAndFocus([], Row("locked.txt"));
                await WaitUntilAsync(() => inspector.Preview is InspectorPreview.Message, token);
                Check(inspector.Preview is InspectorPreview.Message { Text: var reason } &&
                    reason.StartsWith("Windows couldn’t read locked.txt: ", StringComparison.Ordinal) &&
                    reason.Length > "Windows couldn’t read locked.txt: ".Length &&
                    inspector.Facts.Contains(new("Name", "locked.txt")) && inspector.Facts.Contains(new("Path", locked)) &&
                    inspector.Facts.Contains(new("Size", "6 B (6 bytes)")),
                    "A file that cannot be read did not show its facts and the reason.");
            }

            var active = commander.ActiveTab;
            var covered = ReferenceEquals(active, commander.Left) ? commander.Right : commander.Left;
            commander.ToggleQuickView();
            commander.SetShown(false);
            commander.SetShown(true);
            Check(active.IsActive && !covered.IsActive, "The panel Quick View covers became active again when the page showed.");
            commander.SwapPanels();
            Check(active.IsActive && !covered.IsActive && commander.QuickViewSide != commander.ActiveSide,
                "Swap panels left Quick View over the active panel.");
            commander.CloseQuickView();
            Check(active.IsActive && covered.IsActive, "Closing Quick View did not make the covered panel active again.");
        }
        finally
        {
            inspector.Follow(null);
            commander.Close();
            root.Delete(recursive: true);
        }
    }

    private static async Task WaitUntilAsync(Func<bool> condition, CancellationToken token)
    {
        while (!condition())
        {
            token.ThrowIfCancellationRequested();
            await Task.Yield();
        }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
