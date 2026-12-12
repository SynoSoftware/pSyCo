using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;

namespace Syno.SyCo.Views;

internal sealed partial class Dialogs
{
    // The syntax of Multi-Rename's Search for and Replace with while Regular expression is on, as gozler-ui's `?` gives
    // it. The terms are syntax and stay as they are; their meanings follow the language.
    private static readonly (Func<string> Heading, (string Term, Func<string> Meaning)[] Entries)[] RenameExpressions =
    [
        (static () => Strings.Get("rename", "search"),
        [
            (".", static () => Strings.Get("rename", "regex_any_character")),
            ("*", static () => Strings.Get("rename", "regex_any_times")),
            ("+", static () => Strings.Get("rename", "regex_once_or_more")),
            ("?", static () => Strings.Get("rename", "regex_optional")),
            ("[abc]  [a-z]", static () => Strings.Get("rename", "regex_set")),
            (@"\d  \s  \w", static () => Strings.Get("rename", "regex_classes")),
            ("^  $", static () => Strings.Get("rename", "regex_anchors")),
            ("a|b", static () => Strings.Get("rename", "regex_either")),
            ("(…)", static () => Strings.Get("rename", "regex_group")),
            ("(?<name>…)", static () => Strings.Get("rename", "regex_named_group")),
        ]),
        (static () => Strings.Get("rename", "replace"),
        [
            ("$1 … $9", static () => Strings.Get("rename", "regex_group_text")),
            ("${name}", static () => Strings.Get("rename", "regex_named_group_text")),
            (@"\U  \L  \F", static () => Strings.Get("rename", "regex_case")),
            (@"\n", static () => Strings.Get("rename", "regex_case_unchanged")),
            ("$$", static () => Strings.Get("rename", "regex_dollar")),
        ]),
    ];

    internal async Task ShowRenameExpressionsAsync()
    {
        var lines = Lines();
        foreach (var (heading, entries) in RenameExpressions)
        {
            var title = new TextBlock { Text = heading(), Style = TextStyle("GroupTitleTextStyle") };
            AutomationProperties.SetHeadingLevel(title, AutomationHeadingLevel.Level2);
            lines.Children.Add(title);
            foreach (var (term, meaning) in entries)
                lines.Children.Add(SyntaxEntry(term, meaning()));
        }
        lines.Children.Add(Sentence(Strings.Get("rename", "regex_unsupported")));
        var dialog = InformationDialog(Strings.Get("rename", "regex_title"), Segoe.CircleQuestionMark, lines);
        AutomationProperties.SetAutomationId(dialog, "RenameExpressionsDialog");
        await ShowAsync(dialog);
    }
}
