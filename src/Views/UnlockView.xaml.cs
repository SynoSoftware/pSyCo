using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Syno.SyCo.ViewModels;
using Syno.TableView;
using Windows.Foundation;
using Windows.System;

namespace Syno.SyCo.Views;

/// <summary>The programs that use items, with the person's choice for each, inside the Unlock dialog.</summary>
public sealed partial class UnlockView : UserControl
{
    internal UnlockView(UnlockPlan plan)
    {
        Plan = plan;
        InitializeComponent();
        Programs.Strings = Strings.Table;
        CheckColumn.DisplayName = Strings.Get("unlock", "column_check");
        ProgramColumn.DisplayName = Strings.Get("unlock", "column_program");
        ItemsColumn.DisplayName = Strings.Get("unlock", "column_items");
        HappensColumn.DisplayName = Strings.Get("unlock", "column_happens");
        HappensColumn.Header = HappensColumn.DisplayName;
        Programs.Schema<UnlockRow>().Key(static row => row.Key).Hierarchy(ProgramColumn, static row => row.Children,
            static row => row.IsExpanded, static (row, expanded) => row.IsExpanded = expanded);
        Programs.Placeholder = Placeholder.Loading;
        Programs.PreviewKeyDown += OnKey;
        Programs.ItemContextRequested += (_, request) => ShowChoices((UnlockRow)request.Item, request.Target, request.Position);
        plan.PropertyChanged += (_, change) =>
        {
            if (change.PropertyName == nameof(UnlockPlan.ShowsList))
                ShowList();
        };
        ShowList();
    }

    internal UnlockPlan Plan { get; }

    /// <summary>Raised before the list goes while it has the focus.</summary>
    internal event Action? LosesFocus;

    /// <summary>The root of the XAML's text bindings.</summary>
    internal Catalogue Catalogue => Catalogue.Shared;

    public static string ChooseTip => Strings.Get("unlock", "choose_tip");

    public static string WarningGlyph(bool isWarning) => isWarning ? Segoe.TriangleAlert : string.Empty;

    /// <summary>Moves the focus to the list, with the focus visual that the focus has now.</summary>
    /// <returns>False when there is no row to take it.</returns>
    internal bool FocusRows() => Plan.Rows.Count != 0 &&
        FocusManager.GetFocusedElement(XamlRoot) is Control { FocusState: not FocusState.Unfocused and var state } && Programs.FocusRows(state);

    // Not a binding: the focus must leave the list before the list goes.
    private void ShowList()
    {
        if (!Plan.ShowsList && XamlRoot is { } root && VisualTree.IsWithin(FocusManager.GetFocusedElement(root) as DependencyObject, Programs))
            LosesFocus?.Invoke();
        List.Visibility = Plan.ShowsList ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnChoose(object sender, RoutedEventArgs args)
    {
        var button = (Button)sender;
        ShowChoices((UnlockRow)button.Tag, button, position: null);
    }

    private void OnKey(object sender, KeyRoutedEventArgs args)
    {
        // The column headers have a Space of their own.
        if (args.Key != VirtualKey.Space || VisualTree.Ancestor<ListViewItem>(args.OriginalSource as DependencyObject, Programs) is null ||
            Programs.Selection.Current is not UnlockRow { CanChoose: true, CanChange: true } row)
            return;
        args.Handled = true;
        row.IsChecked = !row.IsChecked;
        // The focus stays on the row, so Narrator hears of the check box only here.
        FrameworkElementAutomationPeer.FromElement(Programs)?.RaiseNotificationEvent(AutomationNotificationKind.ActionCompleted,
            AutomationNotificationProcessing.MostRecent, row.ChoiceText, "UnlockChoice");
    }

    private static void ShowChoices(UnlockRow row, FrameworkElement target, Point? position)
    {
        if (!row.HasChoices || !row.CanChange)
            return;
        var menu = new MenuFlyout();
        foreach (var way in row.Ways)
        {
            var item = new RadioMenuFlyoutItem { Text = row.WordWay(way), GroupName = "Way", IsChecked = row.Way == way };
            item.Click += (_, _) => row.Way = way;
            menu.Items.Add(item);
        }
        if (position is { } point)
            menu.ShowAt(target, point);
        else
            menu.ShowAt(target, new FlyoutShowOptions { Placement = FlyoutPlacementMode.BottomEdgeAlignedRight });
    }
}
