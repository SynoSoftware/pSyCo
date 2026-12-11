using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.Windows.Storage.Pickers;
using Syno.Files;
using Syno.Settings;
using Syno.SyCo.Models;
using Syno.SyCo.Services.Desktop;
using Syno.SyCo.Services.Storage;
using Syno.SyCo.ViewModels;

namespace Syno.SyCo.Views;

/// <summary>
/// The pages of Settings and the setting each line edits. Each value saves to the settings file when it
/// changes; the window applies the saved settings to their owners.
/// </summary>
internal sealed class SettingsCatalog
{
    private const string KeyboardTask = "shortcuts";
    private const string GlobalShortcutsTask = "globalShortcuts";
    private const string IndexServiceTask = "indexService";

    /// <param name="window">The window that owns the file picker of Browse.</param>
    internal SettingsCatalog(PreferencesFile file, ShortcutEditor shortcuts, SignInStart signIn,
        GlobalShortcutEditor globalShortcuts, IndexHealth index, WindowId window)
    {
        async Task<string?> PickProgramAsync()
        {
            var picker = new FileOpenPicker(window);
            foreach (var extension in new[] { ".exe", ".cmd", ".bat" })
                picker.FileTypeFilter.Add(extension);
            return (await picker.PickSingleFileAsync())?.Path;
        }

        Value<T> Bind<T>(string key, Func<Preferences, T> read, Func<Preferences, T, Preferences> replace,
            Func<T, string?>? validate = null) =>
            new(key, read(file.Current), async value => read(await file.UpdateAsync(current => replace(current, value))), validate);

        static string? ProgramPath(string path) =>
            path.Length == 0 || Path.IsPathFullyQualified(path) ? null : "Enter the full path of a program.";
        static string? PerDevice(int count) => count is >= 1 and <= FileOperations.MaximumPerDevice
            ? null : $"Enter a number from 1 to {FileOperations.MaximumPerDevice}.";

        Theme = Bind("theme", static current => current.Theme, static (current, choice) => current with { Theme = choice });
        // The choice that applies, so a saved tag the window does not ship shows as Windows default.
        Language = Bind("language", static current => Strings.Match(current.Language),
            static (current, language) => current with { Language = language });
        var editor = Bind("editor", static current => current.Editor,
            static (current, path) => current with { Editor = path.Trim() }, path => ProgramPath(path.Trim()));
        var viewer = Bind("viewer", static current => current.Viewer,
            static (current, path) => current with { Viewer = path.Trim() }, path => ProgramPath(path.Trim()));
        var comparison = Bind("comparisonTool", static current => current.Comparison,
            static (current, tool) => current with { Comparison = tool with { Program = tool.Program.Trim() } },
            tool => ProgramPath(tool.Program.Trim()));
        var existingFiles = Bind("existingFiles", static current => current.ExistingFiles,
            static (current, policy) => current with { ExistingFiles = policy });
        var transfers = Bind("transfersPerDevice", static current => current.TransfersPerDevice,
            static (current, count) => current with { TransfersPerDevice = count }, PerDevice);
        var deletes = Bind("deletesPerDevice", static current => current.DeletesPerDevice,
            static (current, count) => current with { DeletesPerDevice = count }, PerDevice);
        var keepRunning = Bind("keepRunning", static current => current.KeepRunning,
            static (current, keep) => current with { KeepRunning = keep });
        var checkForUpdates = Bind("checkForUpdates", static current => current.CheckForUpdates,
            static (current, check) => current with { CheckForUpdates = check });
        var sizeFormat = Bind("sizeFormat", static current => current.SizeFormat,
            static (current, format) => current with { SizeFormat = format });
        var dateFormat = Bind("dateFormat", static current => current.DateFormat,
            static (current, format) => current with { DateFormat = format });
        KeyBar = Bind("showKeyBar", static current => current.ShowKeyBar,
            static (current, shown) => current with { ShowKeyBar = shown });
        var showIcons = Bind("showIcons", static current => current.ShowIcons,
            static (current, shown) => current with { ShowIcons = shown });
        // Windows keeps the sign-in entry, so this value reads and writes the entry, not the settings file.
        var startAtSignIn = new Value<bool>("startAtSignIn", signIn.IsOn, signIn.SetAsync) { Disabled = () => signIn.ReadError };

        // Built again for each language, so the page reads its labels in the language it shows; the values stay.
        _build = () => new([
            new Category("general", "General", Segoe.Settings, "ms-appx:///Assets/Settings/general.png", [],
            [
                new Card("general.language", Segoe.Languages, new Choice<string?>(Language, Strings.Get("languages", "title"),
                [
                    new(Strings.Get("languages", "windows_default"), null),
                    .. Strings.Languages.Select(static tag => new Option<string?>(Strings.LanguageName(tag), tag)),
                ])),
                new Card("general.theme", Segoe.Palette, new Choice<Theme>(Theme, "Theme",
                    [new("Windows default", SyCo.Theme.System), new("Light", SyCo.Theme.Light), new("Dark", SyCo.Theme.Dark)])),
                new Group("general.formats", "Formats",
                [
                    new Choice<SizeFormat>(sizeFormat, "Size column",
                        [new("Bytes", SizeFormat.Bytes), new("KB", SizeFormat.Kilobytes), new("MB", SizeFormat.Megabytes)]),
                    new Choice<DateFormat>(dateFormat, "Date columns",
                    [
                        new("Windows short date and time", DateFormat.ShortDateTime),
                        new("Windows short date", DateFormat.ShortDate),
                        new("ISO (2026-12-11 17:44)", DateFormat.Iso),
                    ]),
                ]),
                new Card("general.keyBar", Segoe.PanelBottom, new Toggle(KeyBar, "Function key bar")
                {
                    Description = "When it is hidden, the function keys still work.",
                }),
                new Card("general.showIcons", Segoe.FileImage, new Toggle(showIcons, "File icons")
                {
                    Description = "The panels and Search show each entry's icon before its name.",
                }),
                new Group("general.startAndClose", "Starting and closing",
                [
                    new Toggle(keepRunning, "Keep running in the notification area")
                    {
                        Description = "Closing the window hides it, and operations go on. Exit in the File menu ends pSyCo."
                    },
                    new Toggle(startAtSignIn, "Start at sign-in")
                    {
                        Description = "With Keep running on, pSyCo starts in the notification area without a window."
                    },
                ]),
                new Workflow("general.globalShortcuts", "Shortcuts from any program", Segoe.KeyRound, GlobalShortcutsTask),
                new Card("general.checkForUpdates", Segoe.Download, new Toggle(checkForUpdates, "Check for updates automatically")
                {
                    Description = "Once a day, at start, pSyCo asks GitHub for a newer release and shows one in the status bar.",
                }),
            ]),
            new Category("contextMenu", "Context menu", Segoe.AppWindow, "ms-appx:///Assets/Settings/appearance.png", [],
            [
                new Card("contextMenu.editor", Segoe.Pencil, new FilePath(editor, "Editor", PickProgramAsync)),
                new Card("contextMenu.viewer", Segoe.Eye, new FilePath(viewer, "Viewer", PickProgramAsync)
                {
                    Description = "View with external viewer opens the file in this program.",
                }),
                new Transaction<ComparisonProgram>("contextMenu.comparison", "Comparison tool", Segoe.Columns2, comparison,
                    static tool => tool.Program.Length == 0 ? "Built-in"
                        : tool.Arguments.Length == 0 ? tool.Program : $"{tool.Program} {tool.Arguments}",
                    new Form<ComparisonProgram>("Comparison tool", draft =>
                    [
                        new FilePath(draft.Field("comparisonTool.program", static tool => tool.Program,
                            static (tool, program) => tool with { Program = program }, static program => ProgramPath(program.Trim())),
                            "Program", PickProgramAsync),
                        new Syno.Settings.Text(draft.Field("comparisonTool.arguments", static tool => tool.Arguments,
                            static (tool, arguments) => tool with { Arguments = arguments },
                            disabled: () => draft.Current.Program.Trim().Length == 0 ? "Enter a program first." : null), "Arguments"),
                    ])),
            ]),
            new Category("keyboard", "Keyboard", Segoe.KeyRound, "ms-appx:///Assets/Settings/general.png", [],
            [
                new Workflow("keyboard.shortcuts", "Shortcuts", Segoe.KeyRound, KeyboardTask),
            ]),
            new Category("fileOperations", "File operations", Segoe.Files, "ms-appx:///Assets/Settings/transfers.png", [],
            [
                new Card("fileOperations.existingFiles", Segoe.Copy, new Choice<ExistingFiles>(existingFiles, "Existing files",
                    [.. Dialogs.Policies.Select(static item => new Option<ExistingFiles>(item.Name, item.Policy))])),
                new Group("fileOperations.perDevice", "At the same time",
                [
                    new Number(transfers, "Transfers per device"),
                    new Number(deletes, "Deletes per device"),
                ]),
            ]),
            new Category("drivesAndService", "Drives and service", Segoe.HardDrive, "ms-appx:///Assets/Settings/general.png", [],
            [
                new Workflow("drivesAndService.service", "Index service", Segoe.Database, IndexServiceTask),
            ]),
        ]);
        Tasks = new Dictionary<string, Func<FrameworkElement>>
        {
            [KeyboardTask] = () => new ShortcutEditorView(shortcuts),
            [GlobalShortcutsTask] = () => new GlobalShortcutsView(globalShortcuts),
            [IndexServiceTask] = () => new IndexServiceView(index),
        };
    }

    /// <summary>The theme, which the title bar's theme button also changes.</summary>
    internal Value<Theme> Theme { get; }

    /// <summary>The language, which the View menu's Language items also change.</summary>
    internal Value<string?> Language { get; }

    /// <summary>Whether the Commander page shows the key bar, which the View menu also changes.</summary>
    internal Value<bool> KeyBar { get; }

    private readonly Func<Catalog> _build;

    /// <summary>The pages with their labels in the current language.</summary>
    internal Catalog Build() => _build();
    internal IReadOnlyDictionary<string, Func<FrameworkElement>> Tasks { get; }
}
