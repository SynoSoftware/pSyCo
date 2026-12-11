using System.Reflection;
using Kit.Controls;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Syno.Files;
using Syno.Index;

namespace Syno.SyCo.Views;

internal sealed partial class Dialogs
{
    // The index query syntax that Syno.Index's parser accepts, in the words of gozler-ui's Help > Search syntax.
    private static readonly (string Heading, (string Term, string Meaning)[] Entries)[] SearchSyntax =
    [
        ("Search terms",
        [
            ("report", "Name contains report."),
            ("*.cs", "Whole name matches a wildcard, * or ?."),
            ("\"two words\"", "Name contains the phrase."),
            ("!draft", "Name does not contain draft."),
            ("a|b", "Either term. a|b c finds names with a or b that also contain c."),
            ("<a b>|<c d>", "Both a and b, or both c and d. !<a b> leaves out a group."),
            (@"C:\repo\", "Everything below that folder."),
            (@"docs\agents", @"Full path contains docs\agents. / works as \ too."),
            (@"C:\repo\*.cs", ".cs files below that folder."),
        ]),
        ("Search functions",
        [
            ("ext:cs;txt", "Extension is one in the list. ext: alone finds files without one."),
            ("file: folder:", "Files only, or folders only. file:report finds the files that also match report."),
            ("size:>1mb", "Size of a file, or of the files below a folder. Also <, <=, >=, =, ranges such as " +
                "1mb..10mb, and empty, tiny, small, medium, large, huge or gigantic."),
            ("dm:today", "Date modified: today, yesterday, 2026-05-01, 2026-05, 2026, 7days, lastweek, " +
                "ranges such as 2026-01-01..2026-03-31. dc: is the date created, rc: the date recently changed."),
            ("path:text", "Full path contains text. With * or ?, the whole full path must match."),
            ("name:text", "Name contains text, also when other terms test the full path."),
            (@"parent:C:\repo", "Only the files and folders directly in this folder."),
            (@"ancestor:C:\repo", "The files and folders at any depth below this folder."),
            ("wfn:readme.txt", "Whole name matches, with * and ? as wildcards."),
            (@"regex:^test\d+\.cs$", "Name matches a regular expression."),
            ("attrib:hs", "Has every attribute in the value: r read-only, h hidden, s system, d folder, a archive, " +
                "c compressed, e encrypted, l link. !attrib:h leaves out hidden items."),
            ("empty:", "Folders with nothing directly in them."),
            ("image: video:", "Files of a type by their extension; also audio:, doc:, exe: and zip:. " +
                "image:beach finds the images that also match beach."),
            ("case:", "Match case for the whole query."),
            ("path:\"C:\\Program Files\"", "Quotes keep the spaces in a function's value."),
        ]),
    ];

    internal async Task ShowSearchSyntaxAsync()
    {
        var lines = Lines();
        foreach (var (heading, entries) in SearchSyntax)
        {
            var title = new TextBlock { Text = heading, Style = TextStyle("GroupTitleTextStyle") };
            AutomationProperties.SetHeadingLevel(title, AutomationHeadingLevel.Level2);
            lines.Children.Add(title);
            foreach (var (term, meaning) in entries)
                lines.Children.Add(SyntaxEntry(term, meaning));
        }
        var dialog = InformationDialog("Search syntax", Segoe.CircleQuestionMark, lines);
        AutomationProperties.SetAutomationId(dialog, "SearchSyntaxDialog");
        await ShowAsync(dialog);
    }

    /// <summary>Names pSyCo and the versions of its parts, so a report of a problem can name the build.</summary>
    internal async Task ShowAboutAsync()
    {
        var dialog = InformationDialog("About pSyCo", Segoe.Info, Lines(
            Sentence("A two-panel file manager for Windows."),
            Fact($"pSyCo {VersionOf(typeof(Dialogs).Assembly)}"),
            Fact($"File engine (Syno.Files) {VersionOf(typeof(FileSearch).Assembly)}"),
            Fact($"Index client (Syno.Index) {VersionOf(typeof(IndexClient).Assembly)}"),
            Fact($".NET {Environment.Version}")));
        AutomationProperties.SetAutomationId(dialog, "AboutDialog");
        await ShowAsync(dialog);
    }

    // A dialog that tells and asks nothing: its one button is Close, which Enter and Escape both run.
    private static Dialog InformationDialog(string title, string glyph, UIElement content) => new()
    {
        Title = title,
        Glyph = glyph,
        Content = content,
        CloseButtonText = "Close",
        CloseToolTip = null,
        Unasked = true,
    };

    private static Grid SyntaxEntry(string term, string meaning)
    {
        var entry = new Grid { ColumnSpacing = 12 };
        entry.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(176) });
        entry.ColumnDefinitions.Add(new ColumnDefinition());
        var usage = new TextBlock { Text = term, Style = TextStyle("IdentifierTextStyle"), VerticalAlignment = VerticalAlignment.Top };
        Trimming.SetShowsToolTip(usage, true);
        var text = new TextBlock { Text = meaning, Style = TextStyle("DescriptionTextStyle") };
        Grid.SetColumn(text, 1);
        entry.Children.Add(usage);
        entry.Children.Add(text);
        return entry;
    }

    private static string VersionOf(Assembly assembly)
    {
        var version = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?? assembly.GetName().Version?.ToString() ?? "version unknown";
        // The build adds the source commit after a plus sign; seven of its characters name it.
        return version.Split('+') is [var number, { Length: > 7 } commit] ? $"{number} ({commit[..7]})" : version;
    }
}
