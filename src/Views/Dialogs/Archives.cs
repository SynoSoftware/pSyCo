using Kit.Controls;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Syno.Files;
using Syno.SyCo.Models;
using Syno.SyCo.ViewModels;

namespace Syno.SyCo.Views;

internal sealed partial class Dialogs
{
    /// <summary>
    /// Asks where Unpack puts the entries and what happens to files already there: for F5 in an archive folder and for
    /// Alt+F9 on marked archives. An empty destination unpacks next to each archive, as Total Commander does.
    /// </summary>
    internal async Task<UnpackOptions?> ConfirmUnpackAsync(UnpackPrompt prompt)
    {
        var glyph = CommandIcons.For(CommandId.Unpack);
        var destination = new TextBox
        {
            Header = "To",
            AccessKey = "T",
            Text = prompt.Destination.Length == 0 || Path.EndsInDirectorySeparator(prompt.Destination)
                ? prompt.Destination : prompt.Destination + Path.DirectorySeparatorChar,
            PlaceholderText = "Next to the archive",
            IsSpellCheckEnabled = false,
        };
        ToolTipService.SetToolTip(destination, "Leave it empty to unpack next to the archive.");
        AutomationProperties.SetAutomationId(destination, "UnpackDestination");
        var issue = new FieldIssue();
        var initialPolicy = Math.Max(Array.FindIndex(Policies, item => item.Policy == DefaultPolicy()), 0);
        var policy = new ComboBox
        {
            Header = "Existing files",
            AccessKey = "E",
            HorizontalAlignment = HorizontalAlignment.Stretch,
            ItemsSource = Policies.Select(static item => item.Name).ToArray(),
            SelectedIndex = initialPolicy,
        };
        AutomationProperties.SetAutomationId(policy, "UnpackPolicy");
        var effect = Fact(Policies[initialPolicy].Effect);
        var ownFolders = new CheckBox
        {
            Content = "Each archive into its own folder",
            AccessKey = "A",
            IsChecked = prompt.OwnFoldersByDefault,
            Visibility = prompt.OffersOwnFolders ? Visibility.Visible : Visibility.Collapsed,
        };
        ToolTipService.SetToolTip(ownFolders, "Unpack each archive into a folder named after it, so the entries of several archives do not mix.");
        AutomationProperties.SetAutomationId(ownFolders, "UnpackOwnFolders");

        var source = prompt.Archives is [var archive] ? $"From {archive}" : $"From {prompt.Archives.Length:N0} archives";
        var dialog = new Dialog
        {
            Title = prompt.Entries is [var entry] ? $"Unpack “{entry}”"
                : !prompt.Entries.IsEmpty ? $"Unpack {prompt.Entries.Length:N0} items"
                : prompt.Archives is [var only] ? $"Unpack “{Path.GetFileName(only)}”"
                : $"Unpack {prompt.Archives.Length:N0} archives",
            Glyph = glyph,
            Content = Lines(Fact(source), destination, issue.Line, policy, effect, ownFolders),
            PrimaryButtonText = "Unpack",
            PrimaryGlyph = glyph,
            PrimaryToolTip = "Start unpacking. Stored names never leave the destination folder.",
        };
        AutomationProperties.SetAutomationId(dialog, "UnpackDialog");
        destination.Loaded += (_, _) => destination.SelectAll();
        destination.TextChanged += (_, _) => issue.Show(null);
        policy.SelectionChanged += (_, _) => effect.Text = Policies[Math.Max(policy.SelectedIndex, 0)].Effect;
        dialog.PrimaryButtonClick += (_, args) =>
        {
            if (Operations.UnpackDestination(destination.Text, prompt.Destination, prompt.Archives[0]) is not null)
                return;
            args.Cancel = true;
            issue.Show("This path isn’t valid. A name can’t contain * ? \" < > |");
        };

        if (await ShowAsync(dialog) != ContentDialogResult.Primary)
            return null;
        return new UnpackOptions(destination.Text, Policies[Math.Max(policy.SelectedIndex, 0)].Policy,
            prompt.OffersOwnFolders && ownFolders.IsChecked == true);
    }

    /// <summary>Asks for the new archive's path and format. Changing the format changes the name's extension.</summary>
    internal async Task<PackOptions?> ConfirmPackAsync(PackPrompt prompt)
    {
        var glyph = CommandIcons.For(CommandId.Pack);
        var target = new TextBox { Header = "Archive", AccessKey = "A", Text = prompt.Target, IsSpellCheckEnabled = false };
        AutomationProperties.SetAutomationId(target, "PackTarget");
        var issue = new FieldIssue();
        var format = new ComboBox
        {
            Header = "Format",
            AccessKey = "F",
            HorizontalAlignment = HorizontalAlignment.Stretch,
            ItemsSource = ArchiveNames.Creatable.Select(ArchiveNames.Label).ToArray(),
            SelectedIndex = 0,
        };
        AutomationProperties.SetAutomationId(format, "PackFormat");
        var separate = new CheckBox
        {
            Content = "Each item into its own archive",
            AccessKey = "E",
            Visibility = prompt.Entries.Length > 1 ? Visibility.Visible : Visibility.Collapsed,
        };
        ToolTipService.SetToolTip(separate, "Pack each marked item into an archive named after it, in the archive’s folder.");
        AutomationProperties.SetAutomationId(separate, "PackSeparate");

        var dialog = new Dialog
        {
            Title = prompt.Entries is [var entry] ? $"Pack “{entry.Name}”" : $"Pack {prompt.Entries.Length:N0} items",
            Glyph = glyph,
            Content = Lines(Fact($"From {prompt.Folder}"), target, issue.Line, format, separate),
            PrimaryButtonText = "Pack",
            PrimaryGlyph = glyph,
            PrimaryToolTip = "Write a new archive. An existing file is never replaced.",
        };
        AutomationProperties.SetAutomationId(dialog, "PackDialog");
        target.Loaded += (_, _) =>
        {
            // The name without its extension, as Rename and Total Commander's Pack select it.
            var name = Path.GetFileName(target.Text);
            var stem = ArchiveNames.WithFormat(name, Chosen()).Length - ArchiveNames.Extension(Chosen()).Length;
            target.Select(target.Text.Length - name.Length, Math.Clamp(stem, 0, name.Length));
        };
        target.TextChanged += (_, _) =>
        {
            issue.Show(null);
            Check();
        };
        format.SelectionChanged += (_, _) =>
        {
            var name = Path.GetFileName(target.Text);
            if (name.Length != 0)
                target.Text = target.Text[..^name.Length] + ArchiveNames.WithFormat(name, Chosen());
        };
        dialog.PrimaryButtonClick += (_, args) =>
        {
            if (IsValidPath(target.Text))
                return;
            args.Cancel = true;
            issue.Show("This path isn’t valid. A name can’t contain * ? \" < > |");
        };
        Check();

        if (await ShowAsync(dialog) != ContentDialogResult.Primary)
            return null;
        return new PackOptions(target.Text, Chosen(), separate.IsChecked == true && prompt.Entries.Length > 1);

        ArchiveFormat Chosen() => ArchiveNames.Creatable[Math.Max(format.SelectedIndex, 0)];

        void Check()
        {
            var named = Path.GetFileName(target.Text.Trim()).Length != 0;
            dialog.IsPrimaryButtonEnabled = named;
            dialog.Footer = named ? null : new DialogFooter.Detail("Enter the archive’s name.");
        }

        bool IsValidPath(string text)
        {
            try
            {
                Path.GetFullPath(text.Trim(), Path.GetDirectoryName(prompt.Target)!);
                return text.IndexOfAny(['*', '?', '"', '<', '>', '|']) < 0;
            }
            catch (Exception error) when (error is ArgumentException or NotSupportedException or IOException)
            {
                return false;
            }
        }
    }

    /// <summary>Asks for an archive's password. It lives only in memory with the opened archive and is never saved.</summary>
    internal async Task<string?> RequestPasswordAsync(PasswordPrompt prompt)
    {
        var password = new PasswordBox { Header = "Password", AccessKey = "P" };
        AutomationProperties.SetAutomationId(password, "ArchivePassword");
        var issue = new FieldIssue();
        if (prompt.WasWrong)
            issue.Show("This password doesn’t open the archive. Try again.");
        var dialog = new Dialog
        {
            Title = $"Password for “{Path.GetFileName(prompt.Archive)}”",
            Glyph = Segoe.Lock,
            Content = Lines(Fact(prompt.Archive), Sentence("The archive is encrypted. pSyCo keeps the password only while the archive is open."),
                password, issue.Line),
            PrimaryButtonText = "Open",
            PrimaryGlyph = Segoe.Lock,
            PrimaryToolTip = "Open the archive with this password",
        };
        AutomationProperties.SetAutomationId(dialog, "ArchivePasswordDialog");
        password.PasswordChanged += (_, _) => Check();
        Check();
        return await ShowAsync(dialog) == ContentDialogResult.Primary ? password.Password : null;

        void Check()
        {
            dialog.IsPrimaryButtonEnabled = password.Password.Length != 0;
            dialog.Footer = password.Password.Length != 0 ? null : new DialogFooter.Detail("Enter the password.");
        }
    }
}
