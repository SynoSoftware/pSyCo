using Kit.Controls;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Syno.Files;
using Syno.SyCo.Models;
using Syno.SyCo.ViewModels;
using Windows.System;

namespace Syno.SyCo.Views;

internal sealed partial class Dialogs
{
    private enum TransferMethod { Items, Sync, Mirror }

    private string _transferFilter = string.Empty;

    /// <summary>Reads the choice for existing files that the question first shows.</summary>
    internal Func<ExistingFiles> DefaultPolicy { get; init; } = () => new Preferences().ExistingFiles;

    internal static readonly (ExistingFiles Policy, string Name, string Effect)[] Policies =
    [
        (ExistingFiles.UpdateChanged, "Update changed files", "Replaces files that differ in size or date, also newer ones."),
        (ExistingFiles.UpdateNewer, "Update newer files", "Replaces only files that are older."),
        (ExistingFiles.KeepBoth, "Keep both", "Keeps both. The new file gets a number in its name."),
        (ExistingFiles.Skip, "Skip existing files", "Keeps the files that are already there."),
        (ExistingFiles.Ask, "Ask for each file", "Asks in File operations. Other files continue meanwhile."),
    ];

    /// <summary>
    /// Asks where the captured selection goes and what happens to files already there. It reads no disk, so it
    /// opens and closes at once; it stays open only for a destination that is not valid as text.
    /// </summary>
    internal async Task<TransferOptions?> ConfirmTransferAsync(TransferPrompt prompt)
    {
        var copying = prompt.Kind == FileOperationKind.Copy;
        var verb = copying ? "Copy" : "Move";
        var glyph = CommandIcons.For(prompt.Kind);
        FolderEntry? single = prompt.Entries is [var only] ? only : null;

        var destination = new TextBox
        {
            Header = "To",
            AccessKey = "T",
            Text = prompt.InitialDestination,
            IsSpellCheckEnabled = false,
        };
        AutomationProperties.SetAutomationId(destination, "TransferDestination");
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
        AutomationProperties.SetAutomationId(policy, "TransferPolicy");
        var effect = Fact(Policies[initialPolicy].Effect);
        AutomationProperties.SetLiveSetting(effect, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);

        var lines = Lines(Fact(prompt.From), destination, issue.Line);
        RadioButtons? methods = null;
        if (prompt.SynchronizationSource is not null)
        {
            methods = new RadioButtons
            {
                Header = "Method",
                AccessKey = "H",
                MaxColumns = 3,
                ItemsSource = new[] { "Copy", "Sync", "Mirror" },
                SelectedIndex = 0,
            };
            AutomationProperties.SetAutomationId(methods, "TransferMethod");
            lines.Children.Add(methods);
        }
        lines.Children.Add(policy);
        lines.Children.Add(effect);

        // Last, below the fields of a routine copy. It starts empty and Down brings back the last mask,
        // because a mask applied unseen would leave files behind.
        var filter = new TextBox
        {
            Header = "Only files of this type",
            AccessKey = "O",
            PlaceholderText = _transferFilter.Length == 0 ? "All files" : $"All files · Down: {_transferFilter}",
            IsSpellCheckEnabled = false,
        };
        ToolTipService.SetToolTip(filter,
            "Separate names with a semicolon. Names after | are left out, and a name ending in \\ is a folder: *.*|*.bak;obj\\");
        AutomationProperties.SetAutomationId(filter, "TransferFilter");
        lines.Children.Add(filter);

        // Off by default, as in Total Commander: entries from several folders otherwise land side by side.
        var keepFolders = new CheckBox
        {
            Content = "Keep folders",
            AccessKey = "K",
            Visibility = prompt.OffersKeepFolders ? Visibility.Visible : Visibility.Collapsed,
        };
        ToolTipService.SetToolTip(keepFolders, $"Rebuild each item’s folders below {prompt.RelativeBase} at the destination, " +
            "instead of putting every item in one folder.");
        AutomationProperties.SetAutomationId(keepFolders, "TransferKeepFolders");
        lines.Children.Add(keepFolders);
        var verify = new CheckBox { Content = "Verify", AccessKey = "V" };
        ToolTipService.SetToolTip(verify,
            "Read each copy back from the disk and compare it with the source. The work takes about twice as long.");
        AutomationProperties.SetAutomationId(verify, "TransferVerify");
        lines.Children.Add(verify);

        var dialog = new Dialog
        {
            Title = single is { } one ? $"{verb} “{one.Name}”" : $"{verb} {prompt.Entries.Length:N0} items",
            Glyph = glyph,
            Content = lines,
            PrimaryButtonText = verb,
            PrimaryGlyph = glyph,
            PrimaryToolTip = copying ? "Start copying" : "Start moving",
        };
        AutomationProperties.SetAutomationId(dialog, copying ? "CopyDialog" : "MoveDialog");

        destination.Loaded += (_, _) =>
        {
            // A Move of one entry, or its copy into its own folder, offers its name for editing, without the extension,
            // as Total Commander does.
            if ((!copying || prompt.IsSameFolder) && single is { } moved && destination.Text.EndsWith(moved.Name, StringComparison.Ordinal))
            {
                var dot = moved.IsDirectory ? -1 : moved.Name.LastIndexOf('.');
                destination.Select(destination.Text.Length - moved.Name.Length, dot > 0 ? dot : moved.Name.Length);
            }
            else
                destination.SelectAll();
        };
        destination.TextChanged += (_, _) =>
        {
            issue.Show(null);
            ShowBlocker();
        };
        filter.TextChanged += (_, _) => ShowBlocker();
        filter.PreviewKeyDown += (_, args) =>
        {
            if (args.Key != VirtualKey.Down || filter.Text.Length != 0 || _transferFilter.Length == 0)
                return;
            filter.Text = _transferFilter;
            filter.SelectAll();
            args.Handled = true;
        };
        policy.SelectionChanged += (_, _) => ShowEffect();
        if (methods is not null)
            methods.SelectionChanged += (_, _) => ShowEffect();
        dialog.PrimaryButtonClick += (_, args) =>
        {
            if (prompt.ReadDestination(destination.Text) is TransferDestination.Input.Accepted)
                return;
            args.Cancel = true;
            issue.Show("This path isn’t valid. A name can’t contain * ? \" < > |");
        };
        ShowBlocker();

        if (await ShowAsync(dialog) != ContentDialogResult.Primary)
            return null;
        var mask = ReadFilter();
        if (mask is not null)
            _transferFilter = mask.Text.Trim();
        return Method() switch
        {
            TransferMethod.Sync => new TransferOptions.Sync(destination.Text),
            TransferMethod.Mirror => new TransferOptions.Mirror(destination.Text),
            _ => new TransferOptions.Items(destination.Text, Policies[Math.Max(policy.SelectedIndex, 0)].Policy)
            {
                Filter = mask,
                KeepFolders = prompt.OffersKeepFolders && keepFolders.IsChecked == true,
                Verify = verify.IsChecked == true
            }
        };

        // Sync and Mirror keep their whole-tree meaning, so they take no filter.
        NameMask? ReadFilter() => Method() == TransferMethod.Items ? NameMask.Parse(filter.Text) : null;

        TransferMethod Method() => methods?.SelectedIndex switch
        {
            1 => TransferMethod.Sync,
            2 => TransferMethod.Mirror,
            _ => TransferMethod.Items
        };

        void ShowBlocker()
        {
            var empty = string.IsNullOrWhiteSpace(destination.Text);
            var invalidFilter = filter.IsEnabled && !string.IsNullOrWhiteSpace(filter.Text) && ReadFilter() is null;
            dialog.IsPrimaryButtonEnabled = !empty && !invalidFilter;
            dialog.Footer = empty ? new DialogFooter.Detail("Enter a destination.")
                : invalidFilter ? new DialogFooter.Detail("Enter wildcards such as *.jpg. A folder name ending in \\ goes after |.")
                : null;
        }

        void ShowEffect()
        {
            var method = Method();
            policy.IsEnabled = method == TransferMethod.Items;
            filter.IsEnabled = method == TransferMethod.Items;
            verify.IsEnabled = method == TransferMethod.Items;
            effect.Text = method switch
            {
                TransferMethod.Sync => "Copies new and changed files. Keeps the destination’s other files.",
                TransferMethod.Mirror => "Copies new and changed files, then asks before it deletes the rest.",
                _ => Policies[Math.Max(policy.SelectedIndex, 0)].Effect
            };
            dialog.PrimaryButtonText = method == TransferMethod.Items ? verb : method.ToString();
            dialog.PrimaryGlyph = method == TransferMethod.Items ? glyph : CommandIcons.Sync;
            ShowBlocker();
        }
    }
}
