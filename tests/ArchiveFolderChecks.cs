using System.IO.Compression;
using Syno.Files;
using Syno.SyCo;
using Syno.SyCo.Models;
using Syno.SyCo.Services;
using Syno.SyCo.ViewModels;

/// <summary>An archive opened in a panel as a read-only folder, on a real temporary ZIP.</summary>
static class ArchiveFolderChecks
{
    internal static async Task CheckAsync()
    {
        var root = Directory.CreateTempSubdirectory("pSyCo-Archives-");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var commander = new Commander(new ViewState(), new Engine(new Folders(index: null)));
        var window = new MainViewModel(() => { }, commander, (_, _) => { }, _ => Task.FromResult<string?>(null),
            _ => Task.CompletedTask, (_, _) => Task.CompletedTask);
        var tab = commander.Left;
        string? revealed = null;
        tab.RevealRequested += (_, row) => revealed = row.Name;
        try
        {
            var passwords = ArchivePasswords.Add(ArchivePasswords.Add(null, @"C:\a.zip", "outer"), @"C:\a.zip\b.zip", "inner");
            Check(passwords.For(@"C:\A.zip") == "outer" && passwords.For(@"C:\a.zip\b.zip") == "inner" &&
                passwords.For(@"C:\a.zip\b.zip\c.zip") == "inner",
                "A path through two encrypted archives lost the password of one of them.");

            var zip = Path.Join(root.FullName, "photos.zip");
            using (var archive = ZipFile.Open(zip, ZipArchiveMode.Create))
            {
                Write(archive, "readme.txt", "top");
                Write(archive, "docs/inside.txt", "inside");
            }

            await tab.NavigateAsync(root.FullName).WaitAsync(deadline.Token);
            await tab.OpenAsync(tab.Rows.Single(row => row.Name == "photos.zip")).WaitAsync(deadline.Token);
            Check(tab.Archive is not null && tab.Path == zip && Names(tab).SequenceEqual(["docs", "readme.txt"]) &&
                tab.Message?.Contains("Read-only", StringComparison.Ordinal) == true,
                "Enter on a ZIP did not show its entries as a read-only folder that says so.");

            tab.SetMarksAndFocus([], tab.Rows.Single(row => row.Name == "readme.txt"));
            Check(!CanRun(window, CommandId.Delete) && !CanRun(window, CommandId.Rename) && !CanRun(window, CommandId.Move) &&
                !CanRun(window, CommandId.NewFolder) && CanRun(window, CommandId.Copy),
                "Inside an archive a command that writes stayed on, or Copy out was off.");

            Check(tab.DropFolder is null && tab.DropInto(Path.Join(zip, "docs")) is null && tab.DropInto(root.FullName) == root.FullName,
                "A place inside the archive offered to take dropped files, or the folder that holds the archive refused them.");

            await tab.OpenAsync(tab.Rows.Single(row => row.Name == "docs")).WaitAsync(deadline.Token);
            Check(tab.Path == Path.Join(zip, "docs") && Names(tab).SequenceEqual(["inside.txt"]),
                "A folder inside the archive did not open.");
            await tab.UpAsync().WaitAsync(deadline.Token);
            Check(tab.Path == zip && tab.Archive is not null, "Going up inside the archive did not reach its root.");
            revealed = null;
            await tab.UpAsync().WaitAsync(deadline.Token);
            Check(tab.Path == root.FullName && tab.Archive is null && revealed == "photos.zip" && CanRun(window, CommandId.NewFolder),
                "Leaving the archive did not return to its folder with the cursor on the archive.");

            var other = commander.Right;
            await other.NavigateAsync(Path.Join(zip, "docs")).WaitAsync(deadline.Token);
            Check(other.Archive is not null && Names(other).SequenceEqual(["inside.txt"]),
                "A path inside an archive, as the folder history keeps it, did not open the archive.");

            // Left shows a folder and is active; right shows the archive.
            Check(commander.ActiveTab == tab && commander.DefaultDestination == root.FullName &&
                commander.ActiveDiskFolder?.Path == root.FullName,
                "With the archive in the other panel, the default destination was not the folder that holds the archive.");
            commander.SwitchSide();
            Check(commander.DefaultDestination == root.FullName && commander.ActiveDiskFolder is null,
                "After a switch of sides the default destination or the active folder did not follow the active panel.");
            commander.SwitchSide();

            Check(ArchiveNames.FolderName("photos.tar.gz") == "photos"&& ArchiveNames.Opens("Backup.TGZ") &&
                !ArchiveNames.Opens("notes.gz") && ArchiveNames.WithFormat("photos.zip", ArchiveFormat.SevenZip) == "photos.7z" &&
                ArchiveNames.ArchiveName("report.final.pdf", isFolder: false, ArchiveFormat.Zip) == "report.final.zip",
                "Unpack's folder names or Pack's archive names lost or kept the wrong extension.");
        }
        finally
        {
            commander.Close();
            root.Delete(recursive: true);
        }
    }

    private static void Write(ZipArchive archive, string name, string text)
    {
        using var writer = new StreamWriter(archive.CreateEntry(name).Open());
        writer.Write(text);
    }

    private static IEnumerable<string> Names(Tab tab) => tab.Rows.Select(static row => row.Name).Order(StringComparer.Ordinal);

    private static bool CanRun(MainViewModel window, CommandId id) =>
        window.Commands.All.Single(command => command.Id == id).CanExecute(null);

    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
