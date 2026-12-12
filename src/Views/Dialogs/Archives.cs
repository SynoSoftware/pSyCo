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
            Header = Strings.Get("transfer", "to"),
            AccessKey = Strings.Get("transfer", "to_key"),
            Text = prompt.Destination.Length == 0 || Path.EndsInDirectorySeparator(prompt.Destination)
                ? prompt.Destination : prompt.Destination + Path.DirectorySeparatorChar,
            PlaceholderText = Strings.Get("archives", "next_to_archive"),
            IsSpellCheckEnabled = false,
        };
        ToolTipService.SetToolTip(destination, Strings.Get("archives", "destination_tip"));
        AutomationProperties.SetAutomationId(destination, "UnpackDestination");
        var issue = new FieldIssue();
        var mask = new TextBox
        {
            Header = Strings.Get("archives", "files_to_unpack"),
            AccessKey = Strings.Get("archives", "files_to_unpack_key"),
            Text = EveryFile,
            IsSpellCheckEnabled = false,
        };
        ToolTipService.SetToolTip(mask, Strings.Get("archives", "files_to_unpack_tip"));
        AutomationProperties.SetAutomationId(mask, "UnpackMask");
        var policies = Policies;
        var initialPolicy = Math.Max(Array.FindIndex(policies, item => item.Policy == DefaultPolicy()), 0);
        var policy = new ComboBox
        {
            Header = Strings.Get("transfer", "existing_files"),
            AccessKey = Strings.Get("transfer", "existing_files_key"),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            ItemsSource = policies.Select(static item => item.Name).ToArray(),
            SelectedIndex = initialPolicy,
        };
        AutomationProperties.SetAutomationId(policy, "UnpackPolicy");
        var effect = Fact(policies[initialPolicy].Effect);
        var ownFolders = new CheckBox
        {
            Content = Strings.Get("archives", "own_folders"),
            AccessKey = Strings.Get("archives", "own_folders_key"),
            IsChecked = true,
            Visibility = prompt.OffersOwnFolders ? Visibility.Visible : Visibility.Collapsed,
        };
        ToolTipService.SetToolTip(ownFolders, Strings.Get("archives", "own_folders_tip"));
        AutomationProperties.SetAutomationId(ownFolders, "UnpackOwnFolders");

        var source = prompt.Archives is [var archive]
            ? Strings.Format("archives", "from", archive) : Strings.Format("archives", "from_archives", prompt.Archives.Length);
        var dialog = new Dialog
        {
            Title = prompt.Entries is [var entry] ? Strings.Format("archives", "unpack_named", entry)
                : !prompt.Entries.IsEmpty ? Strings.Format("archives", "unpack_items", prompt.Entries.Length)
                : prompt.Archives is [var only] ? Strings.Format("archives", "unpack_named", Path.GetFileName(only))
                : Strings.Format("archives", "unpack_archives", prompt.Archives.Length),
            Glyph = glyph,
            Content = Lines(Fact(source), destination, issue.Line, mask, policy, effect, ownFolders),
            PrimaryButtonText = Strings.Caption(CommandId.Unpack),
            PrimaryGlyph = glyph,
            PrimaryToolTip = Strings.Get("archives", "unpack_tip"),
        };
        AutomationProperties.SetAutomationId(dialog, "UnpackDialog");
        destination.Loaded += (_, _) => destination.SelectAll();
        destination.TextChanged += (_, _) => issue.Show(null);
        mask.TextChanged += (_, _) =>
        {
            var invalid = !TakesEveryFile() && NameMask.Parse(mask.Text) is null;
            dialog.IsPrimaryButtonEnabled = !invalid;
            dialog.Footer = invalid ? new DialogFooter.Detail(Strings.Get("transfer", "enter_filter")) : null;
        };
        policy.SelectionChanged += (_, _) => effect.Text = policies[Math.Max(policy.SelectedIndex, 0)].Effect;
        dialog.PrimaryButtonClick += (_, args) =>
        {
            if (Operations.UnpackDestination(destination.Text, prompt.Destination, prompt.Archives[0]) is not null)
                return;
            args.Cancel = true;
            issue.Show(Strings.Get("dialogs", "invalid_path"));
        };

        if (await ShowAsync(dialog) != ContentDialogResult.Primary)
            return null;
        return new UnpackOptions(destination.Text, policies[Math.Max(policy.SelectedIndex, 0)].Policy,
            prompt.OffersOwnFolders && ownFolders.IsChecked == true, TakesEveryFile() ? null : NameMask.Parse(mask.Text));

        // The default and an empty field unpack as without a mask: empty folders too, and with a recovery record.
        bool TakesEveryFile() => mask.Text.Trim() is "" or EveryFile;
    }

    /// <summary>Total Commander's default for Files to unpack.</summary>
    private const string EveryFile = "*.*";

    /// <summary>Asks for the new archive's path and format. Changing the format changes the name's extension.</summary>
    internal async Task<PackOptions?> ConfirmPackAsync(PackPrompt prompt)
    {
        var glyph = CommandIcons.For(CommandId.Pack);
        var target = new TextBox
        {
            Header = Strings.Get("archives", "archive"), AccessKey = Strings.Get("archives", "archive_key"), Text = prompt.Target,
            IsSpellCheckEnabled = false,
        };
        AutomationProperties.SetAutomationId(target, "PackTarget");
        var issue = new FieldIssue();
        var format = new ComboBox
        {
            Header = Strings.Get("archives", "format"),
            AccessKey = Strings.Get("archives", "format_key"),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            ItemsSource = ArchiveNames.Creatable.Select(ArchiveNames.Label).ToArray(),
            SelectedIndex = 0,
        };
        AutomationProperties.SetAutomationId(format, "PackFormat");
        var separate = new CheckBox
        {
            Content = Strings.Get("archives", "separate"),
            AccessKey = Strings.Get("archives", "separate_key"),
            Visibility = prompt.Entries.Length > 1 ? Visibility.Visible : Visibility.Collapsed,
        };
        ToolTipService.SetToolTip(separate, Strings.Get("archives", "separate_tip"));
        AutomationProperties.SetAutomationId(separate, "PackSeparate");

        var dialog = new Dialog
        {
            Title = prompt.Entries is [var entry]
                ? Strings.Format("archives", "pack_named", entry.Name) : Strings.Format("archives", "pack_items", prompt.Entries.Length),
            Glyph = glyph,
            Content = Lines(Fact(Strings.Format("archives", "from", prompt.Folder)), target, issue.Line, format, separate),
            PrimaryButtonText = Strings.Caption(CommandId.Pack),
            PrimaryGlyph = glyph,
            PrimaryToolTip = Strings.Get("archives", "pack_tip"),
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
            issue.Show(Strings.Get("dialogs", "invalid_path"));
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
            dialog.Footer = named ? null : new DialogFooter.Detail(Strings.Get("archives", "enter_name"));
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
        var password = new PasswordBox { Header = Strings.Get("archives", "password"), AccessKey = Strings.Get("archives", "password_key") };
        AutomationProperties.SetAutomationId(password, "ArchivePassword");
        var issue = new FieldIssue();
        if (prompt.WasWrong)
            issue.Show(Strings.Get("archives", "wrong_password"));
        var dialog = new Dialog
        {
            Title = Strings.Format("archives", "password_title", Path.GetFileName(prompt.Archive)),
            Glyph = Segoe.Lock,
            Content = Lines(Fact(prompt.Archive), Sentence(Strings.Get("archives", "encrypted")), password, issue.Line),
            PrimaryButtonText = Strings.Get("buttons", "open"),
            PrimaryGlyph = Segoe.Lock,
            PrimaryToolTip = Strings.Get("archives", "open_tip"),
        };
        AutomationProperties.SetAutomationId(dialog, "ArchivePasswordDialog");
        password.PasswordChanged += (_, _) => Check();
        Check();
        return await ShowAsync(dialog) == ContentDialogResult.Primary ? password.Password : null;

        void Check()
        {
            dialog.IsPrimaryButtonEnabled = password.Password.Length != 0;
            dialog.Footer = password.Password.Length != 0 ? null : new DialogFooter.Detail(Strings.Get("archives", "enter_password"));
        }
    }
}
