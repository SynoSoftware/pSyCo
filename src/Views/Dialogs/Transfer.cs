using Kit.Controls;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Syno.Files;
using Syno.SyCo.Models;
using Syno.SyCo.Services;
using Syno.SyCo.ViewModels;
using Windows.System;

namespace Syno.SyCo.Views;

internal sealed partial class Dialogs
{
    private string _transferFilter = string.Empty;

    /// <summary>Reads the choice for existing files that the question first shows.</summary>
    internal Func<ExistingFiles> DefaultPolicy { get; init; } = () => new Preferences().ExistingFiles;

    /// <summary>Reads whether the question first shows Verify on.</summary>
    internal Func<bool> DefaultVerify { get; init; } = () => new Preferences().VerifyCopies;

    /// <summary>The choices for existing files, in the order the lists show them, with their words in the current language.</summary>
    internal static (ExistingFiles Policy, string Name, string Effect)[] Policies =>
    [
        .. new[] { ExistingFiles.UpdateNewer, ExistingFiles.UpdateChanged, ExistingFiles.KeepBoth, ExistingFiles.Skip, ExistingFiles.Ask }
            .Select(static rule => (rule, TransferText.Rule(rule), TransferText.Effect(rule)))
    ];

    /// <summary>
    /// Asks where the captured selection goes and what happens to files already there. What the transfer costs is asked in
    /// the background, so the dialog opens and closes at once; it stays open only for a destination that is not valid as text.
    /// </summary>
    internal async Task<TransferOptions?> ConfirmTransferAsync(TransferPrompt prompt)
    {
        var plan = new TransferPlan(prompt, DefaultPolicy(), DefaultVerify());
        var isEdit = prompt.Edited is not null;
        var copying = prompt.Kind == FileOperationKind.Copy;
        FolderEntry? single = prompt.Entries is [var only] ? only : null;
        var form = new Form();

        FrameworkElement source = prompt.Sources.Length > 1
            ? new TextBlock { Text = Strings.Format("transfer", "folders", prompt.Sources.Length), Style = TextStyle("BodyTextStyle") }
            : new PathText { Path = prompt.Folder.Path, TextStyle = TextStyle("BodyTextStyle") };
        form.Add(Strings.Get("operations", "from"), source);
        if (single is null)
            form.AddWide(new TransferItemsView(plan));

        var destination = new TextBox
        {
            AccessKey = Strings.Get("transfer", "to_key"), Text = plan.Destination, IsSpellCheckEnabled = false,
        };
        AutomationProperties.SetAutomationId(destination, "TransferDestination");
        form.Add(Strings.Get("transfer", "to"), destination);
        var issue = new FieldIssue();
        form.AddWide(issue.Line);

        RadioButtons? methods = null;
        if (prompt.SynchronizationSource is not null && !isEdit)
        {
            methods = new RadioButtons
            {
                AccessKey = Strings.Get("transfer", "method_key"),
                MaxColumns = 3,
                Items =
                {
                    new RadioButton { Content = Strings.Caption(CommandId.Copy) },
                    WithTip(new RadioButton { Content = Strings.Get("transfer", "sync") }, Strings.Get("transfer", "sync_effect")),
                    WithTip(new RadioButton { Content = Strings.Get("transfer", "mirror") }, Strings.Get("transfer", "mirror_effect")),
                },
                SelectedIndex = 0,
            };
            AutomationProperties.SetAutomationId(methods, "TransferMethod");
            form.Add(Strings.Get("transfer", "method"), methods);
        }

        var policies = Policies;
        var policy = new ComboBox
        {
            AccessKey = Strings.Get("transfer", "existing_files_key"),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            ItemsSource = policies.Select(static item => item.Name).ToArray(),
        };
        AutomationProperties.SetAutomationId(policy, "TransferPolicy");
        // The tooltip stands on the area, because a disabled box shows none.
        var policyArea = new Grid { Background = new SolidColorBrush(Colors.Transparent), Children = { policy } };
        form.Add(Strings.Get("transfer", "existing_files"), policyArea, policy);

        var replaces = new ValueLine("TransferReplaces");
        form.Add(Strings.Get("transfer", "replaces"), replaces.Line);
        ValueLine? notMoved = null;
        if (!copying)
        {
            notMoved = new ValueLine("TransferNotMoved");
            form.Add(Strings.Get("transfer", "not_moved"), notMoved.Line);
        }
        var uses = new ValueLine("TransferUses");
        form.Add(Strings.Get("transfer", "uses"), uses.Line);

        ValueLine? waitsFor = null;
        CheckBox? runNow = null;
        if (prompt.HasOthers)
        {
            waitsFor = new ValueLine("TransferWaitsFor");
            runNow = WithTip(new CheckBox { Content = Strings.Get("operations", "run_now"), AccessKey = Strings.Get("transfer", "run_now_key") },
                Strings.Get("transfer", "run_now_tip"));
            AutomationProperties.SetAutomationId(runNow, "TransferRunNow");
            Grid.SetColumn(runNow, 1);
            form.Add(Strings.Get("transfer", "waits_for"), new Grid
            {
                ColumnSpacing = 12,
                ColumnDefinitions = { new() { Width = new GridLength(1, GridUnitType.Star) }, new() { Width = GridLength.Auto } },
                Children = { waitsFor.Line, runNow },
            });
        }

        // Last, below the fields of a routine copy. It starts empty and Down brings back the last mask,
        // because a mask applied unseen would leave files behind.
        var filter = WithTip(new TextBox
        {
            AccessKey = Strings.Get("transfer", "filter_key"),
            Text = plan.Filter,
            PlaceholderText = _transferFilter.Length == 0
                ? Strings.Get("transfer", "filter_placeholder") : Strings.Format("transfer", "filter_placeholder_last", _transferFilter),
            IsSpellCheckEnabled = false,
        }, Strings.Get("transfer", "filter_tip"));
        AutomationProperties.SetAutomationId(filter, "TransferFilter");
        form.Add(Strings.Get("transfer", "filter"), filter);

        var verify = WithTip(new CheckBox
        {
            Content = Strings.Get("transfer", "verify"), AccessKey = Strings.Get("transfer", "verify_key"), IsChecked = plan.Verify,
        }, Strings.Get("transfer", "verify_tip"));
        AutomationProperties.SetAutomationId(verify, "TransferVerify");
        var checks = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 32, Children = { verify } };
        CheckBox? keepFolders = null;
        if (prompt.OffersKeepFolders)
        {
            // Off by default, as in Total Commander: entries from several folders otherwise land side by side.
            keepFolders = WithTip(new CheckBox
            {
                Content = Strings.Get("transfer", "keep_folders"), AccessKey = Strings.Get("transfer", "keep_folders_key"),
                IsChecked = plan.KeepFolders,
            }, Strings.Format("transfer", "keep_folders_tip", prompt.RelativeBase));
            AutomationProperties.SetAutomationId(keepFolders, "TransferKeepFolders");
            checks.Children.Add(keepFolders);
        }
        form.Add(label: null, checks);

        var dialog = new Dialog
        {
            Content = form.Root,
            PrimaryToolTip = isEdit ? Strings.Get("transfer", "edit_tip")
                : copying ? Strings.Get("transfer", "copy_tip") : Strings.Get("transfer", "move_tip"),
        };
        AutomationProperties.SetAutomationId(dialog, isEdit ? "EditTransferDialog" : copying ? "CopyDialog" : "MoveDialog");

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
        // Said once Copy is pressed, because a path that is being typed is seldom valid.
        string? invalidPath = null;
        destination.TextChanged += (_, _) =>
        {
            invalidPath = null;
            plan.SetDestination(destination.Text);
        };
        filter.TextChanged += (_, _) => plan.SetFilter(filter.Text);
        filter.PreviewKeyDown += (_, args) =>
        {
            if (args.Key != VirtualKey.Down || filter.Text.Length != 0 || _transferFilter.Length == 0)
                return;
            filter.Text = _transferFilter;
            filter.SelectAll();
            args.Handled = true;
        };
        verify.Click += (_, _) => plan.Verify = verify.IsChecked == true;
        if (keepFolders is not null)
            keepFolders.Click += (_, _) => plan.SetKeepFolders(keepFolders.IsChecked == true);
        if (runNow is not null)
            runNow.Click += (_, _) => plan.SetRunNow(runNow.IsChecked == true);
        // What the dialog said when the person pressed the button; an answer that comes while it closes changes nothing.
        TransferOptions? options = null;
        dialog.PrimaryButtonClick += (_, args) =>
        {
            if (plan.IsDestinationValid)
            {
                options = plan.ToOptions();
                return;
            }
            args.Cancel = true;
            invalidPath = Strings.Get("dialogs", "invalid_path");
            Show();
        };
        Show();
        policy.SelectionChanged += (_, _) =>
        {
            // Sync and Mirror show the rule that they follow; the person's choice comes back with Copy.
            if (plan.Method == TransferMethod.Items && policy.SelectedIndex >= 0)
                plan.SetRule(policies[policy.SelectedIndex].Policy);
        };
        if (methods is not null)
        {
            methods.SelectionChanged += (_, _) => plan.SetMethod(methods.SelectedIndex switch
            {
                1 => TransferMethod.Sync,
                2 => TransferMethod.Mirror,
                _ => TransferMethod.Items
            });
        }
        plan.Changed += Show;
        _ = Work.ObserveAsync(plan.OpenAsync());
        try
        {
            if (await ShowAsync(dialog) != ContentDialogResult.Primary)
                return null;
            if (options is TransferOptions.Items { Filter: { } mask })
                _transferFilter = mask.Text.Trim();
            return options;
        }
        finally
        {
            plan.Changed -= Show;
            plan.Close();
        }

        void Show()
        {
            var glyph = CommandIcons.For(plan.Kind);
            // A title that is set again is drawn again.
            if (dialog.Title as string != plan.Title)
                dialog.Title = plan.Title;
            dialog.Glyph = glyph;
            dialog.PrimaryButtonText = isEdit ? Strings.Get("buttons", "save") : OperationText.Name(plan.Kind);
            dialog.PrimaryGlyph = isEdit ? Segoe.Check : glyph;
            dialog.IsPrimaryButtonEnabled = plan.CanStart;
            dialog.Footer = plan.Blocker is { } blocker ? new DialogFooter.Detail(blocker) : null;
            issue.Show(invalidPath ?? plan.DestinationIssue);

            var isItems = plan.Method == TransferMethod.Items;
            policy.SelectedIndex = Array.FindIndex(policies, item => item.Policy == plan.FollowedRule);
            policy.IsEnabled = filter.IsEnabled = verify.IsEnabled = isItems;
            ToolTipService.SetToolTip(policyArea, plan.Method switch
            {
                TransferMethod.Sync => Strings.Get("transfer", "sync_effect"),
                TransferMethod.Mirror => Strings.Get("transfer", "mirror_effect"),
                _ => TransferText.Effect(plan.Rule)
            });
            replaces.Show(TransferText.Replaces(plan.Kind, plan.Cost), TransferText.ReplacesNewer(plan.Cost));
            notMoved?.Show(TransferText.NotMoved(plan.Cost));
            uses.Show(TransferText.Uses(plan.Cost));
            waitsFor?.Show(plan.WaitsFor);
            if (runNow is not null)
                runNow.IsEnabled = plan.CanRunNow;
        }
    }

    private static T WithTip<T>(T control, string tip) where T : DependencyObject
    {
        ToolTipService.SetToolTip(control, tip);
        return control;
    }

    /// <summary>Rows with their labels at the left and every field on one edge.</summary>
    private sealed class Form
    {
        internal Grid Root { get; } = new()
        {
            ColumnSpacing = 12,
            RowSpacing = 8,
            ColumnDefinitions = { new() { Width = GridLength.Auto, MinWidth = 152 }, new() { Width = new GridLength(1, GridUnitType.Star) } }
        };

        /// <param name="field">The label, a control, or an area whose one control is <paramref name="labeled"/>.</param>
        internal void Add(string? label, FrameworkElement field, Control? labeled = null)
        {
            AddWide(field);
            Grid.SetColumnSpan(field, 1);
            Grid.SetColumn(field, 1);
            if (label is null)
                return;
            var name = new TextBlock { Text = label, Style = TextStyle("SecondaryTextStyle") };
            Grid.SetRow(name, Root.RowDefinitions.Count - 1);
            Root.Children.Add(name);
            if ((labeled ?? field as Control) is { } control)
                AutomationProperties.SetLabeledBy(control, name);
        }

        internal void AddWide(FrameworkElement element)
        {
            Root.RowDefinitions.Add(new() { Height = GridLength.Auto });
            Grid.SetRow(element, Root.RowDefinitions.Count - 1);
            Grid.SetColumnSpan(element, 2);
            Root.Children.Add(element);
        }
    }

    /// <summary>One fact, with a warning icon while it needs attention. The line keeps its height, so nothing moves.</summary>
    private sealed class ValueLine
    {
        private readonly StatusIcon _icon = new() { Tone = Tone.Caution, Margin = new(0, 0, 8, 0) };
        private readonly TextBlock _text = new() { Style = TextStyle("BodyTextStyle") };

        internal ValueLine(string automation)
        {
            Trimming.SetShowsToolTip(_text, true);
            AutomationProperties.SetAutomationId(_text, automation);
            AutomationProperties.SetAccessibilityView(_icon, AccessibilityView.Raw);
            Grid.SetColumn(_text, 1);
            Line = new Grid
            {
                MinHeight = 20,
                ColumnDefinitions = { new() { Width = GridLength.Auto }, new() { Width = new GridLength(1, GridUnitType.Star) } },
                Children = { _icon, _text }
            };
        }

        internal Grid Line { get; }

        internal void Show(string value, bool isWarning = false)
        {
            _icon.Glyph = isWarning ? Segoe.TriangleAlert : string.Empty;
            _text.Text = value;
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
