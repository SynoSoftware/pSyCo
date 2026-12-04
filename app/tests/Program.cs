using System.Text.Json.Nodes;
using Syno.SynapseCommander.Panels;
using Syno.SynapseCommander.Shared.Storage;
using Syno.SynapseCommander.Shell;

var exits = 0;
var window = new MainViewModel(() => exits++, Side.Right);
var home = window.Commands.All.Single(command => command.Id == CommandId.ShowCommander);
var search = window.Commands.All.Single(command => command.Id == CommandId.ShowSearch);
var back = window.Commands.All.Single(command => command.Id == CommandId.Back);
var searchKey = new Shortcut(ConsoleKey.F7, ConsoleModifiers.Alt);
var backKey = new Shortcut(ConsoleKey.LeftArrow, ConsoleModifiers.Alt);

Check(window.Page == PageId.Commander && !window.CanGoBack && !back.CanExecute(null),
    "Startup offered Back on the Commander page.");
Check(window.Commander.ActiveSide == Side.Right, "Startup lost the restored active side.");
Check(window.Commands.Resolve(backKey, editingText: false) is null, "The shell took the panel's Back key.");

var backChanged = 0;
back.CanExecuteChanged += (_, _) => backChanged++;
window.Commander.SwitchSide();
Check(window.Commander.ActiveSide == Side.Left, "Switching panels did not activate the other side.");

Check(ReferenceEquals(window.Commands.Resolve(searchKey, editingText: true), search),
    "The Search accelerator did not resolve to the menu's command while editing text.");
search.Execute(null);
search.Execute(null);
Check(window.Page == PageId.Search && window.CanGoBack && back.CanExecute(null) && backChanged == 1,
    "Showing Search twice duplicated its history entry or published stale command availability.");
Check(ReferenceEquals(window.Commands.Resolve(backKey, editingText: false), back),
    "The Back accelerator did not resolve to the caption's command.");
Check(ReferenceEquals(window.Commands.Resolve(backKey, editingText: true), back),
    "The Back accelerator was unavailable from the Search editor.");
Check(window.Commands.Resolve(new(ConsoleKey.LeftArrow, 0), editingText: true) is null,
    "The shell took the editor's plain Left key.");
back.Execute(null);
Check(window.Page == PageId.Commander && !window.CanGoBack && backChanged == 2,
    "Back did not restore the Commander page in one step.");
Check(window.Commander.ActiveSide == Side.Left, "Returning from Search changed the active side.");

search.Execute(null);
home.Execute(null);
Check(window.Page == PageId.Commander && !window.CanGoBack, "Showing Commander left Search in page history.");
window.Commands.All.Single(command => command.Id == CommandId.Exit).Execute(null);
Check(exits == 1, "Exit did not reach the host once.");

Console.WriteLine("PASS: page history, active side, and shell commands.");
await CheckViewStateAsync();
Console.WriteLine("PASS: view state, save ordering, and partial recovery.");

static async Task CheckViewStateAsync()
{
    var directory = Directory.CreateTempSubdirectory("SynapseCommander-");
    try
    {
        var file = new ViewStateFile(directory.FullName);
        var missing = await file.LoadAsync();
        Check(missing == new ViewStateLoad(new ViewState()), "A missing view-state file did not use defaults.");

        var saved = new ViewState
        {
            Placement = new WindowPlacement { X = -1200, Y = 50, Width = 900, Height = 600, Maximized = true },
            ActiveSide = Side.Right,
            LeftFolder = @"C:\files",
            RightFolder = @"D:\files\" + '\uD800',
            Splitter = 0.7
        };
        var earlier = file.SaveAsync(saved with { ActiveSide = Side.Left, Splitter = 0.3 });
        var latest = file.SaveAsync(saved);
        await Task.WhenAll(earlier, latest);
        var loaded = await file.LoadAsync();
        Check(loaded == new ViewStateLoad(saved), "The latest view state did not round-trip exactly.");
        var restored = new MainViewModel(() => { }, loaded.State.ActiveSide);
        Check(restored.Page == PageId.Commander && restored.Commander.ActiveSide == Side.Right,
            "Startup did not restore the side on the Commander page.");

        try
        {
            await file.SaveAsync(saved with { Splitter = double.NaN });
            throw new InvalidOperationException("An invalid splitter should make the save fail.");
        }
        catch (ArgumentException)
        {
        }
        Check(await file.LoadAsync() == loaded, "A failed save replaced the last good state.");
        await file.SaveAsync(saved with { Splitter = 0.4 });
        Check((await file.LoadAsync()).State.Splitter == 0.4, "A failed save blocked the next save.");

        var path = Path.Combine(directory.FullName, "view-state.json");
        var json = JsonNode.Parse(await File.ReadAllTextAsync(path))!.AsObject();
        json["leftFolder"] = "!";
        await File.WriteAllTextAsync(path, json.ToJsonString());
        var recovered = await file.LoadAsync();
        Check(recovered.State == saved with { LeftFolder = null, Splitter = 0.4 },
            "One unreadable field discarded other saved values.");

        await File.WriteAllTextAsync(path, "{");
        var invalid = await file.LoadAsync();
        Check(invalid.State == new ViewState() && invalid.Error is not null,
            "An unreadable document did not report the failure or use defaults.");
    }
    finally
    {
        directory.Delete(recursive: true);
    }
}

static void Check(bool condition, string message)
{
    if (!condition)
        throw new InvalidOperationException(message);
}
