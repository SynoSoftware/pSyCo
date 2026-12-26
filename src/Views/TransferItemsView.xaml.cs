using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Syno.SyCo.ViewModels;
using Windows.System;

namespace Syno.SyCo.Views;

/// <summary>The list of the entries that a Copy or Move can take, inside its dialog.</summary>
public sealed partial class TransferItemsView : UserControl
{
    // The heading and two rows, and what still leaves the dialog shorter than its largest size.
    private const double LeastHeight = 116, MostHeight = 236;

    // The rest of the dialog, with the margin around it.
    private const double AroundHeight = 515;

    private readonly TransferPlan _plan;

    internal TransferItemsView(TransferPlan plan)
    {
        _plan = plan;
        InitializeComponent();
        Items.Strings = Strings.Table;
        IncludeColumn.DisplayName = Strings.Get("transfer", "column_include");
        NameColumn.DisplayName = Strings.Get("operations", "name");
        SizeColumn.DisplayName = Strings.Get("search", "size");
        ExistingColumn.DisplayName = Strings.Get("transfer", "column_existing");
        Items.Schema<TransferRow>().Key(static row => row.Place).CanInteract(static row => row.CanGo)
            .SortKey(NameColumn, static row => row.Name, StringComparer.CurrentCultureIgnoreCase)
            .SortKey(SizeColumn, static row => row.SizeKey, emptyLast: true);
        Items.ItemsSource = plan.Rows.ToArray();
        Items.PreviewKeyDown += OnKey;
        plan.RowsChanged += rows => Items.RefreshView(rows);
        Loaded += (_, _) =>
        {
            XamlRoot.Changed += OnRootChanged;
            FitHeight();
        };
        Unloaded += (_, _) =>
        {
            if (XamlRoot is { } root)
                root.Changed -= OnRootChanged;
        };
    }

    /// <summary>The root of the XAML's text bindings.</summary>
    internal Catalogue Catalogue => Catalogue.Shared;

    public static string WarningGlyph(bool isRefused) => isRefused ? Segoe.TriangleAlert : string.Empty;

    // The reason of an entry that cannot go is read first, so it is not quiet.
    public static Style ExistingStyle(bool isRefused) =>
        (Style)Application.Current.Resources[isRefused ? "BodyTextStyle" : "SecondaryTextStyle"];

    private void OnRootChanged(XamlRoot sender, XamlRootChangedEventArgs args) => FitHeight();

    // The list takes the height that the window leaves, so Verify and the buttons stay in sight.
    private void FitHeight() => Height = Math.Clamp(XamlRoot.Size.Height - AroundHeight, LeastHeight, MostHeight);

    private void OnKey(object sender, KeyRoutedEventArgs args)
    {
        // The column headers have a Space of their own.
        if (args.Key != VirtualKey.Space || VisualTree.Ancestor<ListViewItem>(args.OriginalSource as DependencyObject, Items) is null ||
            Items.Selection.Current is not TransferRow { CanGo: true } current)
            return;
        args.Handled = true;
        TransferRow[] rows = [.. Items.Selection.Items.OfType<TransferRow>()];
        _plan.Include(rows.Contains(current) ? rows : [current], !current.IsWanted);
        // The focus stays on the row, so Narrator hears of the check box only here.
        FrameworkElementAutomationPeer.FromElement(Items)?.RaiseNotificationEvent(AutomationNotificationKind.ActionCompleted,
            AutomationNotificationProcessing.MostRecent, current.ChoiceText, "TransferChoice");
    }
}
