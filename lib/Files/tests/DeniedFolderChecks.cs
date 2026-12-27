using System.Collections.Immutable;
using System.Diagnostics;
using System.Security.AccessControl;
using System.Security.Principal;
using Syno.Files;

/// <summary>A folder that Windows refuses, or that is away, does not end the operation with an error only: what it holds is listed
/// and can be tried again, as administrator too.</summary>
/// <remarks>This process takes the place of the second one, so the rights change before that one starts.</remarks>
internal static class DeniedFolderChecks
{
    internal static async Task RunAsync()
    {
        var root = Directory.CreateTempSubdirectory("pSyCo-Denied-");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        try
        {
            CheckLetters(root.CreateSubdirectory("letters").FullName);
            await CheckMissingAsync(root.CreateSubdirectory("missing").FullName, deadline.Token);
            await CheckSyncFilesAsync(root.CreateSubdirectory("files").FullName, deadline.Token);
            CheckRealFolders(root.CreateSubdirectory("real").FullName);
            // Only an administrator can open the pipe.
            if (Environment.IsPrivilegedProcess)
            {
                await CheckSourceAsync(root.CreateSubdirectory("source").FullName, deadline.Token);
                await CheckDestinationAsync(root.CreateSubdirectory("destination").FullName, deadline.Token);
                await CheckSyncAsync(root.CreateSubdirectory("sync").FullName, deadline.Token);
                await CheckLinkedSyncAsync(root.CreateSubdirectory("linked").FullName, deadline.Token);
                await CheckDeleteAsync(root.CreateSubdirectory("delete").FullName, deadline.Token);
            }
            else
                Console.WriteLine("SKIPPED: a denied folder as administrator needs a run as administrator.");
        }
        finally
        {
            root.Delete(recursive: true);
        }
        Console.WriteLine("PASS: what a refused or missing folder holds is listed, and a retry does it.");
    }

    private static void CheckLetters(string root)
    {
        var free = FreeLetter();
        ImmutableArray<SessionLetter> letters;
        using (SessionLetter.Define([new(free, root)], out var refused))
        {
            letters = SessionLetter.Of([Path.Join(free, "a.txt"), root, @"\\server\share\b.txt"]);
            Check(refused is null && Directory.Exists(free + @"\") && letters is [var only] && only.Letter == free && only.Target == root &&
                  Administrator.Reaches(free + @"\a.txt"), "The letter of a folder was not found, or a drive's own letter was.");
            // Another process gives the letter to itself and takes it away again.
            SessionLetter.Define(letters, out refused).Dispose();
            Check(refused is null && Directory.Exists(free + @"\"), "The letter that another process uses was taken away.");
            SessionLetter.Define([new(free, Path.GetTempPath())], out refused).Dispose();
            Check(refused is { WindowsError: 85 } && refused.Path == free && Directory.Exists(free + @"\") && SessionLetter.ReadFolder(free) == root,
                "A letter that is another folder here was used.");
        }
        Check(SessionLetter.ReadDevice(free) is null && !Administrator.Reaches(@"\\server\share\b.txt"), "A letter stayed after the work.");
    }

    // The administrator process must not need a junction, because Windows refuses it one that an ordinary program made.
    private static void CheckRealFolders(string root)
    {
        AllowOnly(root, WindowsIdentity.GetCurrent().User!);
        var work = Directory.CreateDirectory(Path.Join(root, "work")).FullName;
        var link = Path.Join(root, "link");
        LinkChecks.CreateJunction(link, work);
        var folders = RealFolder.Of([Path.Join(link, "new", "deeper"), link, Path.Join(work, "plain")]);
        Check(folders is [var only] && only.Path == link && RealFolder.Follow(link, out var isLedByOthers) == work && !isLedByOthers &&
              RealFolder.Follow(work, out _) == work,
            "A junction was not followed, or something else was.");
        var away = Path.Join(FreeLetter(), "away", "folder");
        Check(RealFolder.Follow(away, out isLedByOthers) == away && !isLedByOthers, "The folder of a missing drive was taken for a link.");
        CheckLetterOfLink(link, work);
        // Whoever may write to a folder can make a link of it, and the folder keeps its owner.
        CheckIsOfOthers("shared", shared => AllowOnly(shared, WindowsIdentity.GetCurrent().User!, new(WellKnownSidType.AuthenticatedUserSid, null)));
        if (Environment.IsPrivilegedProcess)
            CheckIsOfOthers("foreign", static foreign => ChangeRights(foreign, "/setowner", "*S-1-5-32-546"));
        Directory.Delete(link);
        using (RealFolder.Use(folders))
        {
            Check(Opens(link), "A folder behind a junction was not opened where it is.");
            Directory.CreateDirectory(Path.Join(work, "new"));
            Check(Opens(Path.Join(link, "new")), "A folder below a junction was not opened where it is.");
        }
        Check(!Opens(link), "A process went on to use the folders of its orders.");

        void CheckIsOfOthers(string name, Action<string> giveAway)
        {
            var other = Path.Join(root, name);
            var hub = Directory.CreateDirectory(Path.Join(root, name + "-hub")).FullName;
            var inner = Path.Join(hub, "inner");
            LinkChecks.CreateJunction(inner, work);
            LinkChecks.CreateJunction(other, hub);
            giveAway(other);
            // The link inside is the person's own, but the path to it is not.
            foreach (var (path, real) in new[] { (other, hub), (Path.Join(other, "inner"), work) })
                Check(RealFolder.Of([path]).IsEmpty && RealFolder.Follow(path, out var isOfOthers) == real && isOfOthers,
                    $"A junction that another user can have made leads the administrator process: {path}.");
            Directory.Delete(other);
            Directory.Delete(inner);
        }

        static bool Opens(string folder)
        {
            using var entry = (EntryHandle.OpenParent(folder) as EntryOpen.Opened)?.Entry;
            return entry is not null;
        }
    }

    // The administrator process must not go through the link that a letter's folder stands behind.
    private static void CheckLetterOfLink(string link, string work)
    {
        var free = FreeLetter();
        using (SessionLetter.Define([new(free, link)], out _))
            Check(RealFolder.Of([Path.Join(free, "new")]).FirstOrDefault(folder => folder.Path == free + @"\")?.Real == work,
                "The folder of a letter was not followed through its link.");
    }

    private static string FreeLetter() => Enumerable.Range('D', 'Z' - 'D' + 1).Select(static letter => $"{(char)letter}:")
        .Last(static letter => SessionLetter.ReadDevice(letter) is null);

    /// <summary>Gives a folder, or a link itself, to these accounts only.</summary>
    private static void AllowOnly(string folder, params SecurityIdentifier[] accounts) =>
        ChangeRights(folder, ["/inheritance:r", "/grant:r", .. accounts.Select(static account => $"*{account.Value}:(OI)(CI)F")]);

    private static void ChangeRights(string folder, params string[] change)
    {
        var start = new ProcessStartInfo("icacls.exe") { CreateNoWindow = true, RedirectStandardOutput = true };
        foreach (var argument in (string[])[folder, .. change, "/L"])
            start.ArgumentList.Add(argument);
        using var changing = Process.Start(start)!;
        changing.StandardOutput.ReadToEnd();
        changing.WaitForExit();
        Check(changing.ExitCode == 0, "The fixture could not change who may write to a folder.");
    }

    private static async Task CheckLinkedSyncAsync(string root, CancellationToken token)
    {
        AllowOnly(root, WindowsIdentity.GetCurrent().User!);
        var work = Directory.CreateDirectory(Path.Join(root, "work")).FullName;
        var link = Path.Join(root, "link");
        var to = Path.Join(root, "to");
        File.WriteAllText(Path.Join(work, "a.txt"), "a");
        LinkChecks.CreateJunction(link, work);
        var allow = Deny(work, FileSystemRights.FullControl);
        try
        {
            var operations = new FileOperations();
            var sync = operations.StartSync(link, to, token);
            await sync.Completion.WaitAsync(token);
            var failures = sync.ReadProgress().Progress.Failures;
            Check(sync.CanRetry && failures is [{ IsDenied: true } folder] && folder.Item.Source == work,
                "A Sync of a link did not list the folder that Windows refused.");
            await operations.Retry(sync, [failures[0].Item], token, asAdministrator: Serve(allow)).Completion.WaitAsync(token);
            Check(File.ReadAllText(Path.Join(to, "a.txt")) == "a" && new DirectoryInfo(to).LinkTarget is null, "A retry copied a link in place of its files.");
        }
        finally
        {
            allow();
            // .NET cannot delete a tree that holds a junction.
            Directory.Delete(link);
        }
    }

    private static async Task CheckMissingAsync(string root, CancellationToken token)
    {
        var from = Path.Join(root, "away");
        var to = Path.Join(root, "to", "new");
        var operations = new FileOperations();
        var copy = operations.StartCopy(new(from, to, [Entry("a.txt"), Entry("b.txt")], ExistingFiles.Ask), token);
        var report = await copy.Completion.WaitAsync(token);
        var failures = copy.ReadProgress().Progress.Failures;
        Check(report.PreparationFailure is null && copy.CanRetry && failures is [{ Reason: TransferFailureReason.NotFound, CanRetry: true }, _] &&
              !Directory.Exists(to), "The files of a missing folder were not listed for a retry.");
        Directory.CreateDirectory(from);
        File.WriteAllText(Path.Join(from, "a.txt"), "a");
        File.WriteAllText(Path.Join(from, "b.txt"), "b");
        var retry = operations.Retry(copy, [failures[0].Item], token);
        await retry.Completion.WaitAsync(token);
        Check(File.ReadAllText(Path.Join(to, "a.txt")) == "a" && !File.Exists(Path.Join(to, "b.txt")) &&
              retry.ReadProgress().Progress.Handled is [var done] && done == Path.Join(from, "a.txt"),
            "A retry did not copy its file into the new folder once the source was back.");
    }

    // The files are open in another program. One stands in the folder itself and one deeper.
    private static async Task CheckSyncFilesAsync(string root, CancellationToken token)
    {
        var from = Directory.CreateDirectory(Path.Join(root, "from")).FullName;
        var to = Directory.CreateDirectory(Path.Join(root, "to")).FullName;
        var deep = Directory.CreateDirectory(Path.Join(from, "folder", "deep")).FullName;
        File.WriteAllText(Path.Join(from, "top.txt"), "top");
        File.WriteAllText(Path.Join(deep, "low.txt"), "low");
        File.WriteAllText(Path.Join(deep, "done.txt"), "done");
        var session = await FileOperations.OpenAsync(Path.Join(root, "recovery"), cancellationToken: token);
        TransferRun sync;
        using (Hold(from, "top.txt"))
        using (Hold(deep, "low.txt"))
        {
            sync = session.Operations.StartSync(from, to, token);
            await sync.Completion.WaitAsync(token);
        }
        var failures = sync.ReadProgress().Progress.Failures;
        Check(sync.CanRetry && failures.Count == 2, "A Sync did not list the two files that were open.");
        // Only the files that were left run again.
        File.WriteAllText(Path.Join(to, "folder", "deep", "done.txt"), "changed since");
        var report = await session.Operations.Retry(sync, [.. failures.Select(static failure => failure.Item)], token).Completion.WaitAsync(token);
        Check(report is { Stopped: false, CanRetireRecovery: true } && File.ReadAllText(Path.Join(to, "top.txt")) == "top" &&
              File.ReadAllText(Path.Join(to, "folder", "deep", "low.txt")) == "low" &&
              File.ReadAllText(Path.Join(to, "folder", "deep", "done.txt")) == "changed since",
            "A retry of a Sync did not copy exactly the files that were left to their places.");
        Check((await session.Operations.ReadInterruptedOperationsAsync(token)).Operations.IsEmpty, "A Sync without anything left was offered again.");
        await session.Operations.ShutdownAsync();
    }

    private static async Task CheckSourceAsync(string root, CancellationToken token)
    {
        var from = Directory.CreateDirectory(Path.Join(root, "from")).FullName;
        var to = Directory.CreateDirectory(Path.Join(root, "to")).FullName;
        File.WriteAllText(Path.Join(from, "a.txt"), "a");
        File.WriteAllText(Path.Join(from, "b.txt"), "b");
        var allow = Deny(from, FileSystemRights.FullControl);
        try
        {
            var operations = new FileOperations();
            var move = operations.StartMove(new(from, to, [Entry("a.txt"), Entry("b.txt")], ExistingFiles.Ask), token);
            await move.Completion.WaitAsync(token);
            var failures = move.ReadProgress().Progress.Failures;
            Check(move.CanRetry && failures.Count == 2 && failures.All(static failure => failure is { IsDenied: true, CanRetry: true }),
                "The files of a denied folder were not listed as denied.");
            // The window holds the drive for the second process, and it still has no rights itself.
            Check(FolderPlace.Find(from) is { ResolvedPath: not null }, "The drive of a denied folder was not found.");
            var retry = operations.Retry(move, [.. failures.Select(static failure => failure.Item)], token, asAdministrator: Serve(allow));
            var report = await retry.Completion.WaitAsync(token);
            Check(report is { PreparationFailure: null, Counts.Completed: 2 } && File.ReadAllText(Path.Join(to, "a.txt")) == "a" &&
                  !Directory.EnumerateFileSystemEntries(from).Any() && retry.ReadProgress().Progress.Handled.Count == 2,
                "A Move as administrator did not take the files out of a denied folder.");
        }
        finally
        {
            allow();
        }
    }

    private static async Task CheckDestinationAsync(string root, CancellationToken token)
    {
        var from = Directory.CreateDirectory(Path.Join(root, "from")).FullName;
        var held = Directory.CreateDirectory(Path.Join(root, "protected")).FullName;
        var to = Path.Join(held, "new", "deeper");
        File.WriteAllText(Path.Join(from, "a.txt"), "a");
        var allow = Deny(held, FileSystemRights.CreateDirectories);
        try
        {
            var operations = new FileOperations();
            var copy = operations.StartCopy(new(from, to, [Entry("a.txt")], ExistingFiles.Ask), token);
            await copy.Completion.WaitAsync(token);
            Check(copy.CanRetry && copy.ReadProgress().Progress.Failures is [{ IsDenied: true, CanRetry: true }] && !Directory.Exists(to),
                "A destination that Windows refused to create did not list the file.");
            var items = copy.ReadProgress().Progress.Failures.Select(static failure => failure.Item).ToArray();

            // An ordinary retry is refused again and lists the same file.
            var refused = operations.Retry(copy, items, token);
            await refused.Completion.WaitAsync(token);
            Check(refused.CanRetry && refused.ReadProgress().Progress.Failures is [{ IsDenied: true } again] && again.Item.Source == Path.Join(from, "a.txt"),
                "A retry that was refused again lost its file.");
            var report = await operations.Retry(refused, items, token, asAdministrator: Serve(allow)).Completion.WaitAsync(token);
            Check(report is { PreparationFailure: null, Counts.Completed: 1 } && File.ReadAllText(Path.Join(to, "a.txt")) == "a",
                "A Copy as administrator did not create the folder that Windows refused.");
        }
        finally
        {
            allow();
        }
    }

    private static async Task CheckSyncAsync(string root, CancellationToken token)
    {
        var from = Directory.CreateDirectory(Path.Join(root, "from")).FullName;
        var held = Directory.CreateDirectory(Path.Join(root, "protected")).FullName;
        File.WriteAllText(Path.Join(Directory.CreateDirectory(Path.Join(from, "folder")).FullName, "a.txt"), "a");
        await CheckAsync("other name", operations => operations.StartSync(from, Path.Join(held, "other name"), token));
        await CheckAsync("mirror", operations => operations.StartMirror(from, Path.Join(held, "mirror"), token));

        async Task CheckAsync(string name, Func<FileOperations, TransferRun> start)
        {
            var to = Path.Join(held, name);
            var allow = Deny(held, FileSystemRights.CreateDirectories);
            try
            {
                var operations = new FileOperations();
                var sync = start(operations);
                await sync.Completion.WaitAsync(token);
                Check(sync.CanRetry && sync.ReadProgress().Progress.Failures is [{ IsDenied: true } folder] && folder.Item.Source == from,
                    "A Sync that Windows refused did not list its folder.");
                var report = await operations.Retry(sync, [sync.ReadProgress().Progress.Failures[0].Item], token, asAdministrator: Serve(allow))
                    .Completion.WaitAsync(token);
                Check(report.PreparationFailure is null && File.ReadAllText(Path.Join(to, "folder", "a.txt")) == "a" &&
                      !Directory.Exists(Path.Join(to, "from")), "A Sync or Mirror as administrator did not fill its destination.");
            }
            finally
            {
                allow();
            }
        }
    }

    private static async Task CheckDeleteAsync(string root, CancellationToken token)
    {
        var folder = Directory.CreateDirectory(Path.Join(root, "folder")).FullName;
        File.WriteAllText(Path.Join(folder, "a.txt"), "a");
        File.WriteAllText(Path.Join(folder, "b.txt"), "b");
        var allow = Deny(folder, FileSystemRights.FullControl);
        try
        {
            var operations = new FileOperations();
            var report = await operations.StartDelete(folder, [Entry("a.txt")], token).Completion.WaitAsync(token);
            Check(report.Blocked is [{ IsInUse: false } denied] && denied.Path == Path.Join(folder, "a.txt"), "The file of a denied folder was not listed as denied.");
            report = await operations.FinishDelete(report, report.Blocked, token, Serve(allow)).Completion.WaitAsync(token);
            Check(report is { Failure: null, Issues.Count: 0 } && !File.Exists(Path.Join(folder, "a.txt")) && File.Exists(Path.Join(folder, "b.txt")),
                "A Delete as administrator did not delete only its file from a denied folder.");
        }
        finally
        {
            allow();
        }
    }

    /// <returns>Takes the rule away again.</returns>
    private static Action Deny(string path, FileSystemRights rights)
    {
        var folder = new DirectoryInfo(path);
        using var person = WindowsIdentity.GetCurrent();
        var rule = new FileSystemAccessRule(person.User!, rights, AccessControlType.Deny);
        var security = folder.GetAccessControl(AccessControlSections.Access);
        security.AddAccessRule(rule);
        folder.SetAccessControl(security);
        return () =>
        {
            security.RemoveAccessRule(rule);
            folder.SetAccessControl(security);
        };
    }

    private static StartAsAdministrator Serve(Action allow) => key =>
    {
        allow();
        _ = Administrator.ServeAsync(key);
        return Process.GetCurrentProcess();
    };

    private static FileStream Hold(string folder, string name) => new(Path.Join(folder, name), FileMode.Open, FileAccess.Read, FileShare.None);

    private static FolderEntry Entry(string name) => new(name, FileAttributes.Normal, null, null);

    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
