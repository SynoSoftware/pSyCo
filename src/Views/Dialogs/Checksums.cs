using Kit.Controls;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Syno.Files;
using Syno.SyCo.ViewModels;

namespace Syno.SyCo.Views;

internal sealed partial class Dialogs
{
    // The last answers stay for the next question, as Total Commander keeps them.
    private ChecksumChoices _checksumChoices = new();

    /// <summary>
    /// Asks for the method, whether one checksum file holds every file or each file or folder gets its own,
    /// and where the file goes. A checksum file that exists is replaced only when the person sees Replace,
    /// or checks the box that allows it for the layouts that write many files.
    /// </summary>
    internal async Task<ChecksumCreation?> EditChecksumsAsync(ChecksumPrompt prompt)
    {
        var draft = new ChecksumDraft(prompt, _checksumChoices);
        var methods = new RadioButtons
        {
            Header = Strings.Get("checksums", "method"), AccessKey = Strings.Get("checksums", "method_key"), MaxColumns = 3,
        };
        foreach (var kind in ChecksumDraft.Kinds)
            methods.Items.Add(KindName(kind));
        methods.SelectedIndex = ChecksumDraft.Kinds.IndexOf(draft.Kind);
        AutomationProperties.SetAutomationId(methods, "ChecksumMethod");
        var layouts = new RadioButtons
        {
            Header = Strings.Get("checksums", "write"), AccessKey = Strings.Get("checksums", "write_key"),
            // In the order of ChecksumFiles.
            Items =
            {
                Strings.Get("checksums", "one_file"), Strings.Get("checksums", "each_file"), Strings.Get("checksums", "each_folder"),
            },
            SelectedIndex = (int)draft.Files,
        };
        AutomationProperties.SetAutomationId(layouts, "ChecksumLayout");
        var target = new TextBox { Text = draft.Target, AccessKey = Strings.Get("checksums", "target_key"), IsSpellCheckEnabled = false };
        AutomationProperties.SetAutomationId(target, "ChecksumTarget");
        // Show gives the box its words, which name the chosen method's extension.
        var keepExtension = new CheckBox { AccessKey = Strings.Get("checksums", "keep_extension_key"), IsChecked = draft.KeepsExtension };
        var replace = new CheckBox { Content = Strings.Get("checksums", "replace"), AccessKey = Strings.Get("checksums", "replace_key") };
        ToolTipService.SetToolTip(replace, Strings.Get("checksums", "replace_tip"));
        var utf8 = new CheckBox
        {
            Content = Strings.Get("checksums", "utf8"), AccessKey = Strings.Get("checksums", "utf8_key"), IsChecked = draft.AlwaysUtf8,
        };
        ToolTipService.SetToolTip(utf8, Strings.Get("checksums", "utf8_tip"));
        var unix = new CheckBox
        {
            Content = Strings.Get("checksums", "unix"), AccessKey = Strings.Get("checksums", "unix_key"), IsChecked = draft.UnixFormat,
        };
        ToolTipService.SetToolTip(unix, Strings.Get("checksums", "unix_tip"));

        var lines = Lines(prompt.Sources.Length > 1
            ? Fact(Strings.Format("operations", "from_folders", prompt.Sources.Length)) : PathFact(prompt.Folder.Path));
        if (prompt.Entries.Any(static item => item.IsDirectory))
            lines.Children.Add(Sentence(Strings.Get("checksums", "folders_read")));
        foreach (var child in new UIElement[] { methods, layouts, target, keepExtension, replace, utf8, unix })
            lines.Children.Add(child);
        var dialog = new Dialog
        {
            Title = prompt.Entries is [var entry]
                ? Strings.Format("checksums", "title_named", entry.Name) : Strings.Format("checksums", "title_many", prompt.Entries.Length),
            Glyph = Segoe.Hash,
            Content = lines,
        };
        AutomationProperties.SetAutomationId(dialog, "CreateChecksumsDialog");

        // Only these two change the name for the person. An answer from the disk must not write to the box, because the
        // person can have typed on.
        methods.SelectionChanged += (_, _) =>
        {
            draft.Kind = ChecksumDraft.Kinds[Math.Max(methods.SelectedIndex, 0)];
            target.Text = draft.Target;
        };
        layouts.SelectionChanged += (_, _) =>
        {
            draft.Files = (ChecksumFiles)Math.Max(layouts.SelectedIndex, 0);
            target.Text = draft.Target;
        };
        target.TextChanged += (_, _) => draft.Target = target.Text;
        ChecksumCreation? creation = null;
        // The request is made at the press: an answer from the disk while the dialog closes must not turn Create into Replace.
        dialog.PrimaryButtonClick += (_, args) =>
        {
            // TextChanged comes later than the key, so the button can be faster than the last character.
            draft.Target = target.Text;
            draft.KeepsExtension = keepExtension.IsChecked == true;
            draft.AlwaysUtf8 = utf8.IsChecked == true;
            draft.UnixFormat = unix.IsChecked == true;
            draft.ReplacesMany = replace.IsChecked == true;
            creation = draft.ToCreation();
            args.Cancel = creation is null;
        };
        draft.Changed += Show;
        Show();
        if (await ShowAsync(dialog) != ContentDialogResult.Primary)
            return null;
        _checksumChoices = draft.Choices;
        return creation;

        void Show()
        {
            var isOneFile = draft.Files == ChecksumFiles.OneFile;
            target.Header = isOneFile ? Strings.Get("checksums", "target_file") : Strings.Get("checksums", "target_folder");
            target.Visibility = draft.NeedsTarget ? Visibility.Visible : Visibility.Collapsed;
            keepExtension.Visibility = draft.Files == ChecksumFiles.EachFile ? Visibility.Visible : Visibility.Collapsed;
            keepExtension.Content = Strings.Format("checksums", "keep_extension", draft.Kind.Extension());
            replace.Visibility = isOneFile ? Visibility.Collapsed : Visibility.Visible;

            var replaces = draft.Replaces;
            dialog.IsPrimaryButtonEnabled = draft.CanCreate;
            dialog.PrimaryButtonText = replaces ? Strings.Get("buttons", "replace") : Strings.Get("buttons", "create");
            dialog.PrimaryGlyph = replaces ? Segoe.ArrowLeftRight : Segoe.Hash;
            dialog.PrimaryToolTip = replaces ? Strings.Get("checksums", "replace_file_tip") : Strings.Get("checksums", "create_tip");
            dialog.Destructive = replaces;
            dialog.Footer = replaces ? new DialogFooter.Detail(Strings.Format("checksums", "file_exists", draft.ExistingName))
                : draft.CanCreate ? null
                : new DialogFooter.Detail(isOneFile ? Strings.Get("checksums", "enter_file") : Strings.Get("checksums", "enter_folder"));
        }
    }

    // A CRC32 checksum file is an .sfv file, which the person may know only by that name.
    private static string KindName(ChecksumKind kind) =>
        kind == ChecksumKind.Crc32 ? "CRC32 (SFV)" : ChecksumRow.KindName(kind);
}
