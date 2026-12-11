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

        var methods = new RadioButtons { Header = "Method", AccessKey = "M", MaxColumns = 3 };
        foreach (var kind in kinds)
            methods.Items.Add(KindName(kind));
        methods.SelectedIndex = Array.IndexOf(kinds, _checksumKind);
        AutomationProperties.SetAutomationId(methods, "ChecksumMethod");
        var layouts = new RadioButtons
        {
            Header = "Write", AccessKey = "W",
            Items = { "One checksum file for all files", "One checksum file for each file", "One checksum file in each folder" },
            SelectedIndex = _checksumLayout,
        };
        AutomationProperties.SetAutomationId(layouts, "ChecksumLayout");
        var target = new TextBox { AccessKey = "S", IsSpellCheckEnabled = false };
        AutomationProperties.SetAutomationId(target, "ChecksumTarget");
        var keepExtension = new CheckBox { Content = "Keep the file's extension in the name", AccessKey = "K", IsChecked = _checksumKeepsExtension };
        var replace = new CheckBox { Content = "Replace checksum files that exist", AccessKey = "R" };
        ToolTipService.SetToolTip(replace, "Without it, a checksum file that exists is kept and listed in the report.");
        var utf8 = new CheckBox { Content = "Always UTF-8", AccessKey = "U", IsChecked = _checksumAlwaysUtf8 };
        ToolTipService.SetToolTip(utf8, "Write UTF-8 even when every name fits the Windows code page.");
        var unix = new CheckBox { Content = "Unix format", AccessKey = "X", IsChecked = _checksumUnixFormat };
        ToolTipService.SetToolTip(unix, "LF line ends and / in paths, as Linux tools write them.");

        var lines = Lines(Fact(prompt.Folder.Path));
        if (prompt.Entries.Any(static item => item.IsDirectory))
            lines.Children.Add(Sentence("Folders are read with all their files."));
        foreach (var child in new UIElement[] { methods, layouts, target, keepExtension, replace, utf8, unix })
            lines.Children.Add(child);
        var dialog = new Dialog
        {
            Title = prompt.Entries is [var entry] ? $"Create checksums of “{entry.Name}”" : $"Create checksums of {prompt.Entries.Length:N0} items",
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
        return new ChecksumCreation(prompt.Folder, prompt.Entries, _checksumKind, written)
        {
            AlwaysUtf8 = _checksumAlwaysUtf8,
            UnixFormat = _checksumUnixFormat,
            ReplaceExisting = _checksumLayout == OneFile ? targetExists : replace.IsChecked == true,
        };

        ChecksumKind Kind() => kinds[Math.Max(methods.SelectedIndex, 0)];

        void ShowLayout()
        {
            var layout = layouts.SelectedIndex;
            target.Header = layout == OneFile ? "Checksum file" : "Folder of the checksum files";
            target.Visibility = layout == EachFolder ? Visibility.Collapsed : Visibility.Visible;
            keepExtension.Visibility = layout == EachFile ? Visibility.Visible : Visibility.Collapsed;
            keepExtension.Content = $"Keep the file's extension in the name (photo.jpg{Kind().Extension()})";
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
                dialog.Footer = new DialogFooter.Detail(layout == OneFile ? "Enter a valid file name." : "Enter a valid folder.");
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
            dialog.PrimaryButtonText = exists ? "Replace" : "Create";
            dialog.PrimaryGlyph = exists ? Segoe.RefreshCw : Segoe.Hash;
            dialog.PrimaryToolTip = exists
                ? "Read the files and write a new checksum file in place of the one that exists"
                : "Read the files and write their checksums";
            dialog.Destructive = exists;
            dialog.Footer = exists
                ? new DialogFooter.Detail($"{Path.GetFileName(Resolve(target.Text))} exists. Replace writes a new one in its place when the files are read.")
                : null;
        }
    }

    private static string KindName(ChecksumKind kind) => kind switch
    {
        ChecksumKind.Crc32 => "CRC32 (SFV)",
        ChecksumKind.Md5 => "MD5",
        ChecksumKind.Sha1 => "SHA1",
        ChecksumKind.Sha256 => "SHA256",
        ChecksumKind.Sha384 => "SHA384",
        ChecksumKind.Sha512 => "SHA512",
        ChecksumKind.Sha3_256 => "SHA3-256",
        ChecksumKind.Sha3_384 => "SHA3-384",
        ChecksumKind.Sha3_512 => "SHA3-512",
        _ => "BLAKE3"
    };
}
