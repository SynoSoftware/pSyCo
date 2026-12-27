using System.Collections.Immutable;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Syno.Files;
using Syno.SyCo.Services;
using Syno.SyCo.ViewModels;

namespace Syno.SyCo.Views;

/// <summary>The menu that sets how many files a drive copies at once. The copies that run follow at once.</summary>
internal static class FilesAtOnceMenu
{
    /// <summary>Opens the menu below a drive's card, so its numbers stay in sight. A drive that no copy uses has no menu.</summary>
    internal static void ShowBelow(FrameworkElement view, DriveCard card)
    {
        if (card.AtOnce is not { } now)
            return;
        var menu = new MenuFlyout { Placement = FlyoutPlacementMode.BottomEdgeAlignedLeft };
        menu.Items.Add(new MenuFlyoutItem { Text = Strings.Get("drive_cards", "files_at_once"), IsEnabled = false });
        var chosen = AddChoices(menu.Items, card, now);
        menu.Opened += (_, _) => chosen.Focus(FocusState.Programmatic);
        menu.ShowAt(view);
    }

    /// <summary>Fills the item of an operation's menu with the choices of its drive, or with one menu for each of its drives.</summary>
    internal static void Fill(MenuFlyoutSubItem item, ImmutableArray<DriveCard> cards)
    {
        item.Items.Clear();
        foreach (var card in cards)
        {
            if (card.AtOnce is not { } now)
                continue;
            var items = item.Items;
            if (cards.Length > 1)
            {
                var drive = new MenuFlyoutSubItem { Text = card.Name };
                items.Add(drive);
                items = drive.Items;
            }
            AddChoices(items, card, now);
        }
        item.IsEnabled = item.Items.Count != 0;
    }

    /// <returns>The item of the number in use.</returns>
    private static RadioMenuFlyoutItem AddChoices(IList<MenuFlyoutItemBase> items, DriveCard card, AtOnce now)
    {
        RadioMenuFlyoutItem? current = null;
        foreach (var number in DriveCard.Choices(now))
        {
            var text = Strings.Format("drive_cards", "whole", (double)number);
            var item = new RadioMenuFlyoutItem
            {
                Text = number == now.Default ? Strings.Format("drive_cards", "default_number", text) : text,
                // One group for each drive, because an operation's menu holds several.
                GroupName = card.Device.Value,
                IsChecked = number == now.Number
            };
            item.Click += (_, _) => _ = Work.ObserveAsync(card.ChooseAsync(number));
            items.Add(item);
            if (number == now.Number)
                current = item;
        }
        items.Add(new MenuFlyoutSeparator());
        var detect = new MenuFlyoutItem { Text = Strings.Get("drive_cards", "detect"), IsEnabled = now.Origin != AtOnceOrigin.Detecting };
        detect.Click += (_, _) => _ = Work.ObserveAsync(card.ChooseAsync(null));
        items.Add(detect);
        return current!;
    }
}
