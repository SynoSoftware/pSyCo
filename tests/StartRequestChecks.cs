using System.Text;
using Syno.Index;
using Syno.SyCo.Models;
using Syno.SyCo.Services.Desktop;

/// <summary>
/// The command line and the handoff between two starts: every usable argument applies, every
/// unusable one is named, and the running process receives the command line as it was split.
/// </summary>
static class StartRequestChecks
{
    private const string StartFolder = @"C:\StartFolder";

    internal static void Check()
    {
        CheckParse();
        CheckHandoffMessage();
        CheckPipeName();
    }

    private static void CheckParse()
    {
        var search = Parse("--search", "two words");
        Check(search.Action == new StartAction.Search("two words") && search.Problems.IsEmpty && search.DataFolder is null,
            "--search lost its text or reported a problem.");
        Check(Parse("--new-window", "--search", "").Action == new StartAction.Search("") && Parse("--new-window").Problems.IsEmpty,
            "--new-window or an empty search was refused.");
        Check(Parse("--reveal", @"docs\a b.txt").Action == new StartAction.Reveal(@"C:\StartFolder\docs\a b.txt"),
            "--reveal did not resolve a relative path against the start's folder.");
        Check(Parse(@"D:\Data").Action == new StartAction.Open(@"D:\Data") && Parse("--open", "..").Action == new StartAction.Open(@"C:\"),
            "A bare folder or --open did not open the folder.");
        Check(Parse("--compare", "a.txt", @"D:\b.txt").Action == new StartAction.Compare(@"C:\StartFolder\a.txt", @"D:\b.txt"),
            "--compare lost one of its files.");
        var data = Parse("--data-dir", "state", "--open", @"E:\");
        Check(data.DataFolder == @"C:\StartFolder\state" && data.Action == new StartAction.Open(@"E:\") && data.Problems.IsEmpty,
            "--data-dir and an action did not apply together.");

        var shaped = Parse("--sort", "size", "--search", "x", "--location", "docs", "--match-mode", "whole-words",
            "--match-case", "on", "--sort-direction", "descending");
        Check(shaped.Action == new StartAction.Search("x", @"C:\StartFolder\docs", QueryMatch.WholeWords, MatchCase: true,
                  SortKey: SearchSortKey.Size, Descending: true) && shaped.Problems.IsEmpty,
            "A --search option was lost, or an option before --search did not apply.");
        Check(Parse("--location", @"D:\Work").Action == new StartAction.Search(null, @"D:\Work"),
            "--location alone did not show Search in that folder.");
        var unmatched = Parse("--search", "x", "--match-mode", "fuzzy");
        Check(unmatched.Action == new StartAction.Search("x") &&
            unmatched.Problems is [StartProblem.UnknownChoice { Option: "--match-mode", Value: "fuzzy" }],
            "An unknown match mode was used, or it hid the search.");
        var alone = Parse("--sort", "size", @"E:\");
        Check(alone.Action == new StartAction.Open(@"E:\") && alone.Problems is [StartProblem.NeedsSearch { Option: "--sort" }],
            "A sort without --search was not named, or it hid the folder.");

        var missing = Parse("--open", @"E:\", "--search");
        Check(missing.Action == new StartAction.Open(@"E:\") && missing.Problems is [StartProblem.MissingValues { Option: "--search" }],
            "An option without its value hid the usable arguments or was not named.");
        var unknown = Parse("--bogus", @"E:\");
        Check(unknown.Action == new StartAction.Open(@"E:\") && unknown.Problems is [StartProblem.UnknownOption { Option: "--bogus" }],
            "An unknown option was not named, or it hid the usable folder.");
        var second = Parse(@"E:\", "--search", "x");
        Check(second.Action == new StartAction.Open(@"E:\") && second.Problems is [StartProblem.SecondAction { Option: "--search" }],
            "A second action replaced the first or was not named.");
        // cmd turns "C:\my dir\" into C:\my dir" because \" escapes the quote.
        var quoted = Parse("--open", "C:\\my dir\"", "--data-dir", "D:\\state\" --search x");
        Check(quoted.Action is null && quoted.DataFolder is null && quoted.Problems.Length == 2,
            "A path that holds a quote was used, or its problem was not named.");
        var twice = Parse("--data-dir", "a", "--data-dir", "b", "--compare", "a.txt");
        Check(twice.DataFolder == @"C:\StartFolder\a" && twice.Action is null && twice.Problems.Length == 2,
            "A second data folder or an incomplete --compare was used.");
    }

    private static void CheckHandoffMessage()
    {
        string[] arguments = ["--search", "\"quoted\" and spaced", "", "日本語 ✓", @"C:\path with spaces\"];
        var message = RunningInstance.Encode(@"C:\Start here", arguments);
        Check(RunningInstance.BodyLength(message) == message.Length - 4 &&
            RunningInstance.DecodeBody(message.AsSpan(4)) is { } line && line.CurrentDirectory == @"C:\Start here" &&
            line.Arguments.SequenceEqual(arguments),
            "A handoff changed the arguments' text, count or order.");
        Check(RunningInstance.DecodeBody(RunningInstance.Encode(StartFolder, []).AsSpan(4))?.Arguments.Length == 0,
            "A start without arguments did not hand over an empty command line.");

        Check(RunningInstance.BodyLength(BitConverter.GetBytes(RunningInstance.MessageLimit + 1)) is null &&
            RunningInstance.BodyLength(BitConverter.GetBytes(-1)) is null,
            "A handoff length past the limit would be allocated.");
        Check(RunningInstance.DecodeBody([0x41, 0xFF, 0x00, 0x42]) is null, "A handoff that is not UTF-8 was accepted.");
        try
        {
            _ = RunningInstance.Encode(StartFolder, [new string('x', RunningInstance.MessageLimit)]);
            throw new InvalidOperationException("A handoff past the limit was encoded.");
        }
        catch (ArgumentException)
        {
        }
        Check(Encoding.UTF8.GetString(RunningInstance.Encode(StartFolder, ["a"]).AsSpan(4)) == "C:\\StartFolder\0a",
            "The handoff format changed: a running pSyCo of the earlier build could not read it.");
    }

    private static void CheckPipeName()
    {
        const string user = "S-1-5-21-1-2-3-1001";
        var name = RunningInstance.PipeName(user, @"C:\Users\Ann\AppData\Local\SynapseCommander");
        Check(name == RunningInstance.PipeName(user, @"c:\users\ann\appdata\local\synapsecommander\"),
            "The same data folder, typed in another case or with a last separator, named another instance.");
        Check(name != RunningInstance.PipeName(user, @"C:\Temp\pSyCo-test") &&
            name != RunningInstance.PipeName("S-1-5-21-1-2-3-1002", @"C:\Users\Ann\AppData\Local\SynapseCommander"),
            "Two data folders or two users shared one instance.");
    }

    private static StartRequest Parse(params string[] arguments) => StartRequest.Parse(arguments, StartFolder);

    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
