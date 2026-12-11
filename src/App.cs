using System.Diagnostics;
using Microsoft.UI.Xaml;
using Syno.Files;
using Syno.Index;
using Syno.SyCo.Services;
using Syno.SyCo.Services.Storage;
using Syno.SyCo.Views;

namespace Syno.SyCo;

public sealed partial class App : Application
{
    private MainWindow? _window;

    public App() => InitializeComponent();

    protected override void OnLaunched(LaunchActivatedEventArgs args) => _ = Work.ObserveAsync(LaunchAsync());

    private async Task LaunchAsync()
    {
        var arguments = Environment.GetCommandLineArgs();
        var option = Array.IndexOf(arguments, "--data-dir");
        var configuredDirectory = option >= 0 && option + 1 < arguments.Length ? arguments[option + 1] : null;
        // Keep the original data directory for saved tabs and window placement.
        var directories = await Task.Run(() => (
            Data: configuredDirectory ?? Path.Combine(KnownFolder(Environment.SpecialFolder.LocalApplicationData),
                "SynapseCommander"),
            Home: KnownFolder(Environment.SpecialFolder.UserProfile)));
        var store = new ViewStateFile(directories.Data);
        var loaded = await store.LoadAsync();
        if (loaded.Error is { } error)
            Trace.TraceWarning("Unable to read the saved window state: {0}", error);

        var state = loaded.State with
        {
            LeftFolder = loaded.State.LeftFolder ?? directories.Home,
            RightFolder = loaded.State.RightFolder ?? directories.Home
        };
        // One index connection serves the folder panels, Search and the operations' size totals.
        var index = new IndexClient();
        var operations = FileOperations.OpenAsync(Path.Combine(directories.Data, "Operations"), index);
        _window = new MainWindow(store, state, index, operations);
        _window.Activate();
    }

    private static string KnownFolder(Environment.SpecialFolder folder) =>
        Environment.GetFolderPath(folder, Environment.SpecialFolderOption.DoNotVerify);
}
