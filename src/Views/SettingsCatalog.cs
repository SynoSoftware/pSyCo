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
    private const string DriveHealthTask = "driveHealth";

    /// <param name="window">The window that owns the file picker of Browse.</param>
    internal SettingsCatalog(PreferencesFile file, ShortcutEditor shortcuts, SignInStart signIn,
        GlobalShortcutEditor globalShortcuts, IndexHealth index, DriveHealth drives, WindowId window)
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

        Value<Threshold> BindLimit(string key, int most, Func<WarningLimits, WarningLimit> read,
            Func<WarningLimits, WarningLimit, WarningLimits> replace) =>
            Bind(key, current => new Threshold(read(current.Warnings).IsOn, read(current.Warnings).Value),
                (current, limit) => current with { Warnings = replace(current.Warnings, new(limit.IsOn, limit.Number)) },
                limit => limit.Number >= 1 && limit.Number <= most ? null : Strings.Format("settings", "warning_limit", most));

        static string? ProgramPath(string path) =>
            path.Length == 0 || Path.IsPathFullyQualified(path) ? null : Strings.Get("settings", "program_path");
        static string? PerDevice(int count) => count is >= 1 and <= FileOperations.MaximumPerDevice
            ? null : Strings.Format("settings", "per_device", FileOperations.MaximumPerDevice);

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
        var verifyCopies = Bind("verifyCopies", static current => current.VerifyCopies,
            static (current, verify) => current with { VerifyCopies = verify });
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
        var searchAsYouType = Bind("searchAsYouType", static current => current.SearchAsYouType,
            static (current, on) => current with { SearchAsYouType = on });
        var showEverythingWhenEmpty = Bind("showEverythingWhenEmpty", static current => current.ShowEverythingWhenEmpty,
            static (current, on) => current with { ShowEverythingWhenEmpty = on });
        var selectQueryOnClick = Bind("selectQueryOnClick", static current => current.SelectQueryOnClick,
            static (current, on) => current with { SelectQueryOnClick = on });
        var selectQueryOnActivation = Bind("selectQueryOnActivation", static current => current.SelectQueryOnActivation,
            static (current, on) => current with { SelectQueryOnActivation = on });
        var maskSelectsFolders = Bind("maskSelectsFolders", static current => current.MaskSelectsFolders,
            static (current, on) => current with { MaskSelectsFolders = on });
        var driveWeeks = BindLimit("warnings.driveWeeks", WarningLimits.MostWeeks, static limits => limits.DriveWeeks,
            static (limits, limit) => limits with { DriveWeeks = limit });
        var fileWrites = BindLimit("warnings.fileWrites", WarningLimits.MostWrites, static limits => limits.FileWrites,
            static (limits, limit) => limits with { FileWrites = limit });
        var copiedIntoItself = Bind("warnings.copiedIntoItself", static current => current.Warnings.CopiedIntoItself,
            static (current, on) => current with { Warnings = current.Warnings with { CopiedIntoItself = on } });
        var programSize = BindLimit("warnings.programGibibytes", WarningLimits.MostGibibytes, static limits => limits.ProgramGibibytes,
            static (limits, limit) => limits with { ProgramGibibytes = limit });
        var folderSize = BindLimit("warnings.folderGibibytes", WarningLimits.MostGibibytes, static limits => limits.FolderGibibytes,
            static (limits, limit) => limits with { FolderGibibytes = limit });
        var fileSize = BindLimit("warnings.fileGibibytes", WarningLimits.MostGibibytes, static limits => limits.FileGibibytes,
            static (limits, limit) => limits with { FileGibibytes = limit });
        var searchMenu = Enum.GetValues<SearchMenuItem>().Select(item => (Item: item, Value: Bind("searchMenu." + item,
            current => current.SearchMenu.GetValueOrDefault(item),
            (current, visibility) => current with { SearchMenu = current.SearchMenu.SetItem(item, visibility) }))).ToArray();
        // The items that do not always show, so the closed group says what the person changed.
        string SearchMenuSummary()
        {
            var choices = file.Current.SearchMenu;
            string Names(MenuItemVisibility visibility) => string.Join(", ", Enum.GetValues<SearchMenuItem>()
                .Where(item => choices.GetValueOrDefault(item) == visibility).Select(SearchMenuLabel));
            var hidden = Names(MenuItemVisibility.Hidden);
            var withShift = Names(MenuItemVisibility.WithShift);
            return (hidden.Length, withShift.Length) switch
            {
                (0, 0) => Strings.Get("settings", "search_menu_all_shown"),
                (_, 0) => Strings.Format("settings", "search_menu_hidden", hidden),
                (0, _) => Strings.Format("settings", "search_menu_with_shift", withShift),
                _ => Strings.Format("settings", "search_menu_hidden_and_with_shift", hidden, withShift)
            };
        }
        // Windows keeps the sign-in entry, so this value reads and writes the entry, not the settings file.
        var startAtSignIn = new Value<bool>("startAtSignIn", signIn.IsOn, signIn.SetAsync)
        {
            Disabled = () => signIn.ReadError is { } error ? Strings.Format("settings", "sign_in_unreadable", error) : null
        };

        // Built again for each language, so the page reads its labels in the language it shows; the values stay.
        _build = () => new([
            new Category("general", Strings.Get("settings", "general"), Segoe.Settings, "ms-appx:///Assets/Settings/general.png", [],
            [
                new Card("general.language", Segoe.Languages, new Choice<string?>(Language, Strings.Get("languages", "title"),
                [
                    .. Strings.LanguageChoices.Select(static choice => new Option<string?>(Strings.LanguageName(choice), choice)),
                ])),
                new Card("general.theme", Segoe.Palette, new Choice<Theme>(Theme, Strings.Get("settings", "theme"),
                [
                    new(Strings.Get("settings", "theme_system"), SyCo.Theme.System),
                    new(Strings.Get("settings", "theme_light"), SyCo.Theme.Light),
                    new(Strings.Get("settings", "theme_dark"), SyCo.Theme.Dark),
                ])),
                new Group("general.formats", Strings.Get("settings", "formats"),
                [
                    new Choice<SizeFormat>(sizeFormat, Strings.Get("settings", "size_column"),
                    [
                        new(Strings.Get("settings", "size_bytes"), SizeFormat.Bytes),
                        new(Strings.Get("settings", "size_kilobytes"), SizeFormat.Kilobytes),
                        new(Strings.Get("settings", "size_megabytes"), SizeFormat.Megabytes),
                    ]),
                    new Choice<DateFormat>(dateFormat, Strings.Get("settings", "date_columns"),
                    [
                        new(Strings.Get("settings", "date_short_date_time"), DateFormat.ShortDateTime),
                        new(Strings.Get("settings", "date_short_date"), DateFormat.ShortDate),
                        new(Strings.Get("settings", "date_iso"), DateFormat.Iso),
                        new(Strings.Get("settings", "date_relative"), DateFormat.Relative),
                    ]),
                ]),
                new Card("general.keyBar", Segoe.PanelBottom, new Toggle(KeyBar, Strings.Get("menu", "key_bar"))
                {
                    Description = Strings.Get("settings", "key_bar_description"),
                }),
                new Card("general.showIcons", Segoe.FileImage, new Toggle(showIcons, Strings.Get("settings", "file_icons"))
                {
                    Description = Strings.Get("settings", "file_icons_description"),
                }),
                new Card("general.maskSelectsFolders", Segoe.ListChecks,
                    new Toggle(maskSelectsFolders, Strings.Get("settings", "mask_selects_folders"))
                    {
                        Description = Strings.Get("settings", "mask_selects_folders_description"),
                    }),
                new Group("general.startAndClose", Strings.Get("settings", "start_and_close"),
                [
                    new Toggle(keepRunning, Strings.Get("settings", "keep_running"))
                    {
                        Description = Strings.Get("settings", "keep_running_description")
                    },
                    new Toggle(startAtSignIn, Strings.Get("settings", "start_at_sign_in"))
                    {
                        Description = Strings.Get("settings", "start_at_sign_in_description")
                    },
                ]),
                new Workflow("general.globalShortcuts", Strings.Get("settings", "global_shortcuts"), Segoe.KeyRound,
                    GlobalShortcutsTask),
                new Card("general.checkForUpdates", Segoe.Download,
                    new Toggle(checkForUpdates, Strings.Get("settings", "check_for_updates"))
                    {
                        Description = Strings.Get("settings", "check_for_updates_description"),
                    }),
            ]),
            new Category("search", Strings.Get("settings", "search"), Segoe.Search, "ms-appx:///Assets/Settings/general.png", [],
            [
                new Group("search.box", Strings.Get("settings", "search_box"),
                [
                    new Toggle(searchAsYouType, Strings.Get("settings", "search_as_you_type"))
                    {
                        Description = Strings.Get("settings", "search_as_you_type_description"),
                    },
                    new Toggle(showEverythingWhenEmpty, Strings.Get("settings", "show_everything_when_empty")),
                    new Toggle(selectQueryOnClick, Strings.Get("settings", "select_query_on_click")),
                    new Toggle(selectQueryOnActivation, Strings.Get("settings", "select_query_on_activation")),
                ]),
                // Ten rows of one choice: closed, the group shows only what differs from the default.
                new Syno.Settings.Expander("search.menu", Strings.Get("settings", "search_menu"), Segoe.List,
                    new Detail.Summary(SearchMenuSummary),
                    [
                        .. searchMenu.Select(entry => new Choice<MenuItemVisibility>(entry.Value, SearchMenuLabel(entry.Item),
                            [
                                new(Strings.Get("settings", "search_menu_show"), MenuItemVisibility.Shown),
                                new(Strings.Get("settings", "search_menu_with_shift_choice"), MenuItemVisibility.WithShift),
                                new(Strings.Get("settings", "search_menu_hide"), MenuItemVisibility.Hidden),
                            ])),
                    ]),
            ]),
            new Category("contextMenu", Strings.Get("settings", "context_menu"), Segoe.AppWindow,
                "ms-appx:///Assets/Settings/appearance.png", [],
            [
                new Card("contextMenu.editor", Segoe.Pencil, new FilePath(editor, Strings.Get("settings", "editor"), PickProgramAsync)),
                new Card("contextMenu.viewer", Segoe.Eye, new FilePath(viewer, Strings.Get("settings", "viewer"), PickProgramAsync)
                {
                    Description = Strings.Get("settings", "viewer_description"),
                }),
                new Transaction<ComparisonProgram>("contextMenu.comparison", Strings.Get("settings", "comparison_tool"),
                    Segoe.Columns2, comparison,
                    static tool => tool.Program.Length == 0 ? Strings.Get("settings", "comparison_built_in")
                        : tool.Arguments.Length == 0 ? tool.Program : $"{tool.Program} {tool.Arguments}",
                    new Form<ComparisonProgram>(Strings.Get("settings", "comparison_tool"), draft =>
                    [
                        new FilePath(draft.Field("comparisonTool.program", static tool => tool.Program,
                            static (tool, program) => tool with { Program = program }, static program => ProgramPath(program.Trim())),
                            Strings.Get("settings", "program"), PickProgramAsync),
                        new Syno.Settings.Text(draft.Field("comparisonTool.arguments", static tool => tool.Arguments,
                            static (tool, arguments) => tool with { Arguments = arguments },
                            disabled: () => draft.Current.Program.Trim().Length == 0
                                ? Strings.Get("settings", "program_first") : null),
                            Strings.Get("settings", "arguments")),
                    ])),
            ]),
            new Category("keyboard", Strings.Get("settings", "keyboard"), Segoe.KeyRound, "ms-appx:///Assets/Settings/general.png", [],
            [
                new Workflow("keyboard.shortcuts", Strings.Get("settings", "shortcuts"), Segoe.KeyRound, KeyboardTask),
            ]),
            new Category("fileOperations", Strings.Get("settings", "file_operations"), Segoe.Files,
                "ms-appx:///Assets/Settings/transfers.png", [],
            [
                new Card("fileOperations.existingFiles", Segoe.Copy,
                    new Choice<ExistingFiles>(existingFiles, Strings.Get("settings", "existing_files"),
                        [.. Dialogs.Policies.Select(static item => new Option<ExistingFiles>(item.Name, item.Policy))])),
                new Card("fileOperations.verifyCopies", Segoe.CircleCheck,
                    new Toggle(verifyCopies, Strings.Get("settings", "verify_copies"))
                    {
                        Description = Strings.Get("settings", "verify_copies_description"),
                    }),
                new Group("fileOperations.perDevice", Strings.Get("settings", "at_the_same_time"),
                [
                    new Number(transfers, Strings.Get("settings", "transfers_per_device")),
                    new Number(deletes, Strings.Get("settings", "deletes_per_device")),
                ]),
            ]),
            new Category("drivesAndService", Strings.Get("settings", "drives_and_service"), Segoe.HardDrive,
                "ms-appx:///Assets/Settings/general.png", [],
            [
                new Workflow("drivesAndService.service", Strings.Get("settings", "index_service"), Segoe.Database, IndexServiceTask),
                new Workflow("drivesAndService.health", Strings.Get("drive_health", "title"), Segoe.HardDrive, DriveHealthTask),
                new Group("drivesAndService.warnings", Strings.Get("settings", "warn_when"),
                [
                    new Limit(driveWeeks, Strings.Get("settings", "warn_drive"), Strings.Get("settings", "normal_weeks"))
                    {
                        Tooltip = Strings.Get("settings", "warn_drive_tip"),
                    },
                    new Limit(fileWrites, Strings.Get("settings", "warn_file_writes"), Strings.Get("settings", "times_an_hour"))
                    {
                        Tooltip = Strings.Get("settings", "warn_file_writes_tip"),
                    },
                    new Toggle(copiedIntoItself, Strings.Get("settings", "warn_copied"))
                    {
                        Tooltip = Strings.Get("settings", "warn_copied_tip"),
                    },
                    new Limit(programSize, Strings.Get("settings", "warn_program"), Strings.Get("settings", "gibibytes_an_hour"))
                    {
                        Tooltip = Strings.Get("settings", "warn_program_tip"),
                    },
                    new Limit(folderSize, Strings.Get("settings", "warn_folder"), Strings.Get("settings", "gibibytes_an_hour"))
                    {
                        Tooltip = Strings.Get("settings", "warn_folder_tip"),
                    },
                    new Limit(fileSize, Strings.Get("settings", "warn_file"), Strings.Get("settings", "gibibytes_an_hour"))
                    {
                        Tooltip = Strings.Get("settings", "warn_file_tip"),
                    },
                ]),
            ]),
        ]);
        Tasks = new Dictionary<string, Func<FrameworkElement>>
        {
            [KeyboardTask] = () => new ShortcutEditorView(shortcuts),
            [GlobalShortcutsTask] = () => new GlobalShortcutsView(globalShortcuts),
            [IndexServiceTask] = () => new IndexServiceView(index),
            [DriveHealthTask] = () => new DriveHealthView(drives),
        };
    }

    /// <summary>The theme, which the title bar's theme button also changes.</summary>
    internal Value<Theme> Theme { get; }

    /// <summary>The language, which the title bar's language button also changes.</summary>
    internal Value<string?> Language { get; }

    /// <summary>Whether the Commander page shows the key bar, which the View menu also changes.</summary>
    internal Value<bool> KeyBar { get; }

    private readonly Func<Catalog> _build;

    /// <summary>An item of Search's row menu as the menu names it; Open is named for folders and for files.</summary>
    private static string SearchMenuLabel(SearchMenuItem item) => item switch
    {
        SearchMenuItem.OpenFolders => Strings.Get("settings", "search_menu_open_folders"),
        SearchMenuItem.OpenFiles => Strings.Get("settings", "search_menu_open_files"),
        SearchMenuItem.ShowInCommander => Strings.Get("search", "show_in_commander"),
        SearchMenuItem.OpenLocation => Strings.Get("search", "open_location"),
        SearchMenuItem.CopyPaths => Strings.Caption(CommandId.CopyPaths),
        SearchMenuItem.CopyNames => Strings.Caption(CommandId.CopyNames),
        SearchMenuItem.CopyToFolder => Strings.Get("search", "copy_to_folder"),
        SearchMenuItem.MoveToFolder => Strings.Get("search", "move_to_folder"),
        SearchMenuItem.Delete => Strings.Caption(CommandId.Delete),
        _ => Strings.Caption(CommandId.ShowProperties)
    };

    /// <summary>The pages with their labels in the current language.</summary>
    internal Catalog Build() => _build();
    internal IReadOnlyDictionary<string, Func<FrameworkElement>> Tasks { get; }
}
