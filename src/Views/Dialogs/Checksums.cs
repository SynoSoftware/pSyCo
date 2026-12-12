using Kit.Controls;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Syno.Files;
using Syno.SyCo.Services;
using Syno.SyCo.ViewModels;

namespace Syno.SyCo.Views;

internal sealed partial class Dialogs
{
    // The last answers stay for the next question, as Total Commander keeps them.
    private ChecksumKind _checksumKind = ChecksumKind.Sha256;
    private int _checksumLayout;
    private bool _checksumKeepsExtension;
    private bool _checksumAlwaysUtf8;
    private bool _checksumUnixFormat;

    /// <summary>
    /// Asks for the method, whether one checksum file holds every file or each file or folder gets its own,
    /// and where the file goes. A checksum file that exists is replaced only when the person sees Replace,
    /// or checks the box that allows it for the layouts that write many files.
    /// </summary>
    internal async Task<ChecksumCreation?> EditChecksumsAsync(ChecksumPrompt prompt)
    {
        const int OneFile = 0, EachFile = 1, EachFolder = 2;
        var kinds = Enum.GetValues<ChecksumKind>().Where(static kind => kind.IsSupported()).ToArray();
        if (!kinds.Contains(_checksumKind))
            _checksumKind = ChecksumKind.Sha256;

        var methods = new RadioButtons
        {
            Header = Strings.Get("checksums", "method"), AccessKey = Strings.Get("checksums", "method_key"), MaxColumns = 3,
        };
        foreach (var kind in kinds)
            methods.Items.Add(KindName(kind));
        methods.SelectedIndex = Array.IndexOf(kinds, _checksumKind);
        AutomationProperties.SetAutomationId(methods, "ChecksumMethod");
        var layouts = new RadioButtons
        {
            Header = Strings.Get("checksums", "write"), AccessKey = Strings.Get("checksums", "write_key"),
            Items =
            {
                Strings.Get("checksums", "one_file"), Strings.Get("checksums", "each_file"), Strings.Get("checksums", "each_folder"),
            },
            SelectedIndex = _checksumLayout,
        };
        AutomationProperties.SetAutomationId(layouts, "ChecksumLayout");
        var target = new TextBox { AccessKey = Strings.Get("checksums", "target_key"), IsSpellCheckEnabled = false };
        AutomationProperties.SetAutomationId(target, "ChecksumTarget");
        // ShowLayout gives the box its words, which name the chosen method's extension.
        var keepExtension = new CheckBox { AccessKey = Strings.Get("checksums", "keep_extension_key"), IsChecked = _checksumKeepsExtension };
        var replace = new CheckBox { Content = Strings.Get("checksums", "replace"), AccessKey = Strings.Get("checksums", "replace_key") };
        ToolTipService.SetToolTip(replace, Strings.Get("checksums", "replace_tip"));
        var utf8 = new CheckBox
        {
            Content = Strings.Get("checksums", "utf8"), AccessKey = Strings.Get("checksums", "utf8_key"), IsChecked = _checksumAlwaysUtf8,
        };
        ToolTipService.SetToolTip(utf8, Strings.Get("checksums", "utf8_tip"));
        var unix = new CheckBox
        {
            Content = Strings.Get("checksums", "unix"), AccessKey = Strings.Get("checksums", "unix_key"), IsChecked = _checksumUnixFormat,
        };
        ToolTipService.SetToolTip(unix, Strings.Get("checksums", "unix_tip"));

        var lines = Lines(Fact(prompt.Sources.Length > 1
            ? Strings.Format("operations", "from_folders", prompt.Sources.Length) : prompt.Folder.Path));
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

        var kindShown = _checksumKind;
        var singleText = prompt.SinglePath(kindShown);
        var folderText = prompt.Folder.Path;
        var probe = 0;
        var targetExists = false;
        methods.SelectionChanged += (_, _) =>
        {
            var kind = Kind();
            // A name that still ends with the last method's extension takes the new one.
            if (singleText.EndsWith(kindShown.Extension(), StringComparison.OrdinalIgnoreCase))
                singleText = singleText[..^kindShown.Extension().Length] + kind.Extension();
            kindShown = kind;
            ShowLayout();
        };
        layouts.SelectionChanged += (_, _) => ShowLayout();
        target.TextChanged += (_, _) =>
        {
            if (layouts.SelectedIndex == OneFile)
                singleText = target.Text;
            else if (layouts.SelectedIndex == EachFile)
                folderText = target.Text;
            Check();
        };
        ShowLayout();
        if (await ShowAsync(dialog) != ContentDialogResult.Primary)
            return null;
        var chosen = Resolve(target.Text);
        if (chosen is null && layouts.SelectedIndex != EachFolder)
            return null;

        _checksumKind = Kind();
        _checksumLayout = layouts.SelectedIndex;
        _checksumKeepsExtension = keepExtension.IsChecked == true;
        _checksumAlwaysUtf8 = utf8.IsChecked == true;
        _checksumUnixFormat = unix.IsChecked == true;
        ChecksumLayout written = _checksumLayout switch
        {
            OneFile => new ChecksumLayout.Single(chosen!),
            EachFile => new ChecksumLayout.EachFile(chosen!, _checksumKeepsExtension),
            _ => new ChecksumLayout.EachFolder()
        };
        return new ChecksumCreation(prompt.Sources, _checksumKind, written)
        {
            AlwaysUtf8 = _checksumAlwaysUtf8,
            UnixFormat = _checksumUnixFormat,
            ReplaceExisting = _checksumLayout == OneFile ? targetExists : replace.IsChecked == true,
        };

        ChecksumKind Kind() => kinds[Math.Max(methods.SelectedIndex, 0)];

        void ShowLayout()
        {
            var layout = layouts.SelectedIndex;
            target.Header = layout == OneFile ? Strings.Get("checksums", "target_file") : Strings.Get("checksums", "target_folder");
            target.Visibility = layout == EachFolder ? Visibility.Collapsed : Visibility.Visible;
            keepExtension.Visibility = layout == EachFile ? Visibility.Visible : Visibility.Collapsed;
            keepExtension.Content = Strings.Format("checksums", "keep_extension", Kind().Extension());
            replace.Visibility = layout == OneFile ? Visibility.Collapsed : Visibility.Visible;
            var text = layout == OneFile ? singleText : folderText;
            if (target.Text != text)
                target.Text = text;
            Check();
        }

        // A name in the box, resolved against the selection's folder; null when it is not a valid path.
        string? Resolve(string text)
        {
            text = text.Trim().Trim('"');
            if (text.Length == 0)
                return null;
            try
            {
                var full = Path.GetFullPath(text, prompt.Folder.Path);
                var name = Path.GetFileName(full);
                if (layouts.SelectedIndex == OneFile && (name.Length == 0 || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0))
                    return null;
                return full;
            }
            catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
            {
                return null;
            }
        }

        void Check()
        {
            var layout = layouts.SelectedIndex;
            var path = layout == EachFolder ? null : Resolve(target.Text);
            dialog.IsPrimaryButtonEnabled = layout == EachFolder || path is not null;
            probe++;
            if (layout == OneFile && path is not null)
            {
                if (!targetExists)
                    dialog.Footer = null;
                _ = Work.ObserveAsync(ProbeAsync(path, probe));
            }
            else
                ShowTarget(exists: false);
            if (layout != EachFolder && path is null)
                dialog.Footer = new DialogFooter.Detail(layout == OneFile
                    ? Strings.Get("checksums", "enter_file") : Strings.Get("checksums", "enter_folder"));
        }

        // The disk is read off the UI thread; an answer for a name the box no longer holds is dropped.
        async Task ProbeAsync(string path, int asked)
        {
            var exists = await Task.Run(() => File.Exists(path));
            if (asked == probe)
                ShowTarget(exists);
        }

        void ShowTarget(bool exists)
        {
            targetExists = exists;
            dialog.PrimaryButtonText = exists ? Strings.Get("buttons", "replace") : Strings.Get("buttons", "create");
            dialog.PrimaryGlyph = exists ? Segoe.RefreshCw : Segoe.Hash;
            dialog.PrimaryToolTip = exists ? Strings.Get("checksums", "replace_file_tip") : Strings.Get("checksums", "create_tip");
            dialog.Destructive = exists;
            dialog.Footer = exists
                ? new DialogFooter.Detail(Strings.Format("checksums", "file_exists", Path.GetFileName(Resolve(target.Text))))
                : null;
        }
    }

    // A CRC32 checksum file is an .sfv file, which the person may know only by that name.
    private static string KindName(ChecksumKind kind) =>
        kind == ChecksumKind.Crc32 ? "CRC32 (SFV)" : ChecksumRow.KindName(kind);
}
