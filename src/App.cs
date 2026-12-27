using System.Diagnostics;
using Microsoft.UI.Xaml;
using Syno.Files;
using Syno.Index;
using Syno.SyCo.Models;
using Syno.SyCo.Services;
using Syno.SyCo.Services.Desktop;
using Syno.SyCo.Services.Storage;
using Syno.SyCo.Views;

namespace Syno.SyCo;

public sealed partial class App : Application
{
    private MainWindow? _window;
    private RunningInstance? _instance;

    public App()
    {
        InitializeComponent();
        // The process ends after either of these two events, so the entry must be in the file before they return.
        UnhandledException += (_, args) =>
        {
            Trace.TraceError("pSyCo stopped. {0}{1}{2}", args.Message, Environment.NewLine, args.Exception);
            Trace.Flush();
        };
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            Trace.TraceError("pSyCo stopped. {0}", args.ExceptionObject);
            Trace.Flush();
        };
        TaskScheduler.UnobservedTaskException += (_, args) => Trace.TraceError("{0}", args.Exception);
        AppDomain.CurrentDomain.ProcessExit += (_, _) => Trace.Flush();
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args) => _ = Work.ObserveAsync(LaunchAsync());

    /// <summary>Ends a process without a window with the result of its work, also when that fails: nobody could close it.</summary>
    private static async Task ExitWithAsync(Task<int> work)
    {
        var code = 1;
        try
        {
            code = await work;
        }
        finally
        {
            Environment.Exit(code);
        }
    }

    private async Task LaunchAsync()
    {
        var arguments = Environment.GetCommandLineArgs()[1..];
        var currentDirectory = Environment.CurrentDirectory;
        var request = StartRequest.Parse(arguments, currentDirectory);
        if (request.Action is StartAction.Unlock unlock)
            await ExitWithAsync(HolderRelease.RunSavedAsync(unlock.File, unlock.Key));
        if (request.Action is StartAction.Retry retry)
            await ExitWithAsync(Administrator.RunAsync(retry.Key));
        // Git's difftool deletes its temporary files when the tool's process ends, so --compare runs in a
        // process of its own that holds no data folder and ends when its one window closes.
        if (request.Action is StartAction.Compare compare)
        {
            // This process shows text too, so it takes the saved language; it only reads the settings file.
            var data = request.DataFolder ?? await Task.Run(() => Path.Combine(
                KnownFolder(Environment.SpecialFolder.LocalApplicationData), "SynapseCommander"));
            Trace.Listeners.Add(new ErrorLog(data));
            Strings.Apply((await PreferencesFile.OpenAsync(data)).Current.Language);
            // It reads the view state for the Compare choices and never writes it: the main process owns that file.
            ViewModels.CompareDocument.Choices = (await new ViewStateFile(data).LoadAsync()).State.Compare;
            CompareWindow.OpenAlone(new(compare.Left, compare.Right),
                request.Problems.IsEmpty ? null : MainWindow.ProblemNotice(request.Problems));
            return;
        }
        // Keep the original data directory for saved tabs and window placement.
        var directories = await Task.Run(() => (
            Data: request.DataFolder ?? Path.Combine(KnownFolder(Environment.SpecialFolder.LocalApplicationData),
                "SynapseCommander"),
            Home: KnownFolder(Environment.SpecialFolder.UserProfile)));
        Trace.Listeners.Add(new ErrorLog(directories.Data));

        // One process holds a data folder; a later start that names the same folder hands its command line to it.
        switch (await RunningInstance.ClaimAsync(directories.Data, currentDirectory, arguments))
        {
            case InstanceClaim.HandedOff:
                Exit();
                return;
            case InstanceClaim.Unanswered unanswered:
                // Nobody waits for a start at sign-in, so it ends without a message.
                if (!request.IsSignIn)
                {
                    await RunningInstance.ShowWarningAsync(unanswered.Connected
                        ? Strings.Format("start", "unanswered_connected", directories.Data)
                        : Strings.Format("start", "unanswered_starting", directories.Data));
                }
                Exit();
                return;
            case InstanceClaim.Claimed claimed:
                _instance = claimed.Instance;
                break;
            case InstanceClaim.Unlocked unlocked:
                request = request with
                {
                    Problems = request.Problems.Add(new StartProblem.DataFolderUnlocked(directories.Data, unlocked.Detail))
                };
                break;
        }

        // Files of archives written for the Viewer and for their programs. This process now holds the data folder, so
        // no program of this session reads the previous session's copies.
        var viewFolder = Path.Combine(directories.Data, "View");
        await Task.Run(() => EmptyViewFolder(viewFolder));
        var readingPreferences = PreferencesFile.OpenAsync(directories.Data);
        var readingSignIn = SignInStart.ReadAsync(request.DataFolder);
        var store = new ViewStateFile(directories.Data);
        var loaded = await store.LoadAsync();
        if (loaded.Error is { } error)
            Trace.TraceWarning("Unable to read the saved window state: {0}", error);
        var preferences = await readingPreferences;
        if (preferences.LoadError is { } settingsError)
            Trace.TraceWarning("Unable to read the settings: {0}", settingsError);

        var state = loaded.State with
        {
            Left = WithHome(loaded.State.Left, directories.Home),
            Right = WithHome(loaded.State.Right, directories.Home)
        };
        // One index connection serves the folder panels, Search and the operations' size totals.
        var index = new IndexClient();
        var operations = FileOperations.OpenAsync(Path.Combine(directories.Data, "Operations"), index);
        _window = new MainWindow(store, state, preferences, index, operations, viewFolder, await readingSignIn,
            new RenameRulesFile(directories.Data));
        _window.Accept(request);
        if (_instance is { } instance)
        {
            instance.Listen(_window.Accept);
            _window.Closed += (_, _) => instance.StopListening();
        }
    }

    private static string KnownFolder(Environment.SpecialFolder folder) =>
        Environment.GetFolderPath(folder, Environment.SpecialFolderOption.DoNotVerify);

    /// <summary>A side with no saved tab opens at the user's home folder, which only App knows.</summary>
    private static SavedSide WithHome(SavedSide side, string home) =>
        side.Tabs.Tabs.IsEmpty ? side with { Tabs = new SideTabs([new SavedTab(home, null, null)], 0) } : side;

    private static void EmptyViewFolder(string folder)
    {
        try
        {
            Directory.Delete(folder, recursive: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // A copy that a program of the last session still holds stays until a later start.
        }
    }
}
