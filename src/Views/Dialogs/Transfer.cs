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

    /// <summary>Reads whether the question first shows Verify on.</summary>
    internal Func<bool> DefaultVerify { get; init; } = () => new Preferences().VerifyCopies;

    /// <summary>The choices for existing files, in the order the lists show them, with their words in the current language.</summary>
    internal static (ExistingFiles Policy, string Name, string Effect)[] Policies =>
    [
        (ExistingFiles.UpdateChanged, Strings.Get("transfer", "update_changed"), Strings.Get("transfer", "update_changed_effect")),
        (ExistingFiles.UpdateNewer, Strings.Get("transfer", "update_newer"), Strings.Get("transfer", "update_newer_effect")),
        (ExistingFiles.KeepBoth, Strings.Get("transfer", "keep_both"), Strings.Get("transfer", "keep_both_effect")),
        (ExistingFiles.Skip, Strings.Get("transfer", "skip"), Strings.Get("transfer", "skip_effect")),
        (ExistingFiles.Ask, Strings.Get("transfer", "ask"), Strings.Get("transfer", "ask_effect")),
    ];

    /// <summary>
    /// Asks where the captured selection goes and what happens to files already there. It reads no disk, so it
    /// opens and closes at once; it stays open only for a destination that is not valid as text.
    /// </summary>
    internal async Task<TransferOptions?> ConfirmTransferAsync(TransferPrompt prompt)
    {
        var copying = prompt.Kind == FileOperationKind.Copy;
        var verb = Strings.Caption(copying ? CommandId.Copy : CommandId.Move);
        var glyph = CommandIcons.For(prompt.Kind);
        FolderEntry? single = prompt.Entries is [var only] ? only : null;

        var destination = new TextBox
        {
            Header = Strings.Get("transfer", "to"),
            AccessKey = Strings.Get("transfer", "to_key"),
            Text = prompt.InitialDestination,
            IsSpellCheckEnabled = false,
        };
        AutomationProperties.SetAutomationId(destination, "TransferDestination");
        var issue = new FieldIssue();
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
        AutomationProperties.SetAutomationId(policy, "TransferPolicy");
        var effect = Fact(policies[initialPolicy].Effect);
        AutomationProperties.SetLiveSetting(effect, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);

        var lines = Lines(prompt.Folders > 1 ? Fact(prompt.From) : PathFact(prompt.Folder.Path, prompt.From), destination, issue.Line);
        RadioButtons? methods = null;
        if (prompt.SynchronizationSource is not null)
        {
            methods = new RadioButtons
            {
                Header = Strings.Get("transfer", "method"),
                AccessKey = Strings.Get("transfer", "method_key"),
                MaxColumns = 3,
                ItemsSource = new[] { Strings.Caption(CommandId.Copy), Strings.Get("transfer", "sync"), Strings.Get("transfer", "mirror") },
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
            Header = Strings.Get("transfer", "filter"),
            AccessKey = Strings.Get("transfer", "filter_key"),
            PlaceholderText = _transferFilter.Length == 0
                ? Strings.Get("transfer", "filter_placeholder") : Strings.Format("transfer", "filter_placeholder_last", _transferFilter),
            IsSpellCheckEnabled = false,
        };
        ToolTipService.SetToolTip(filter, Strings.Get("transfer", "filter_tip"));
        AutomationProperties.SetAutomationId(filter, "TransferFilter");
        lines.Children.Add(filter);

        // Off by default, as in Total Commander: entries from several folders otherwise land side by side.
        var keepFolders = new CheckBox
        {
            Content = Strings.Get("transfer", "keep_folders"),
            AccessKey = Strings.Get("transfer", "keep_folders_key"),
            Visibility = prompt.OffersKeepFolders ? Visibility.Visible : Visibility.Collapsed,
        };
        ToolTipService.SetToolTip(keepFolders, Strings.Format("transfer", "keep_folders_tip", prompt.RelativeBase));
        AutomationProperties.SetAutomationId(keepFolders, "TransferKeepFolders");
        lines.Children.Add(keepFolders);
        var verify = new CheckBox
        {
            Content = Strings.Get("transfer", "verify"),
            AccessKey = Strings.Get("transfer", "verify_key"),
            IsChecked = DefaultVerify(),
        };
        ToolTipService.SetToolTip(verify, Strings.Get("transfer", "verify_tip"));
        AutomationProperties.SetAutomationId(verify, "TransferVerify");
        lines.Children.Add(verify);

        var dialog = new Dialog
        {
            Title = single is { } one
                ? copying ? Strings.Format("transfer", "copy_named", one.Name) : Strings.Format("transfer", "move_named", one.Name)
                : copying ? Strings.Format("transfer", "copy_many", prompt.Entries.Length)
                : Strings.Format("transfer", "move_many", prompt.Entries.Length),
            Glyph = glyph,
            Content = lines,
            PrimaryButtonText = verb,
            PrimaryGlyph = glyph,
            PrimaryToolTip = copying ? Strings.Get("transfer", "copy_tip") : Strings.Get("transfer", "move_tip"),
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
            issue.Show(Strings.Get("dialogs", "invalid_path"));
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
            _ => new TransferOptions.Items(destination.Text, policies[Math.Max(policy.SelectedIndex, 0)].Policy)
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
            dialog.Footer = empty ? new DialogFooter.Detail(Strings.Get("transfer", "enter_destination"))
                : invalidFilter ? new DialogFooter.Detail(Strings.Get("transfer", "enter_filter"))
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
                TransferMethod.Sync => Strings.Get("transfer", "sync_effect"),
                TransferMethod.Mirror => Strings.Get("transfer", "mirror_effect"),
                _ => policies[Math.Max(policy.SelectedIndex, 0)].Effect
            };
            dialog.PrimaryButtonText = method switch
            {
                TransferMethod.Sync => Strings.Get("transfer", "sync"),
                TransferMethod.Mirror => Strings.Get("transfer", "mirror"),
                _ => verb
            };
            dialog.PrimaryGlyph = method == TransferMethod.Items ? glyph : CommandIcons.Sync;
            ShowBlocker();
        }
    }

    /// <summary>Asks before several existing files are overwritten. <paramref name="folder"/> is null when they are in several places.</summary>
    internal async Task<bool> ConfirmReplaceAsync(int count, string? folder)
    {
        var dialog = new Dialog
        {
            Title = Strings.Format("problems", "replace_title", count),
            Glyph = Segoe.ArrowLeftRight,
            Content = Sentence(folder is null ? Strings.Get("problems", "replace_text_folders")
                : Strings.Format("problems", "replace_text", folder)),
            PrimaryButtonText = Strings.Get("operations", "replace"),
            PrimaryGlyph = Segoe.ArrowLeftRight,
            Destructive = true,
            // Enter must not overwrite many files, so Cancel is the default.
            Unasked = true,
        };
        AutomationProperties.SetAutomationId(dialog, "ReplaceDialog");
        return await ShowAsync(dialog) == ContentDialogResult.Primary;
    }
}
