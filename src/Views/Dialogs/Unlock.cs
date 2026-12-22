using Kit.Controls;
using Microsoft.UI.Xaml.Automation;
using Syno.SyCo.ViewModels;

namespace Syno.SyCo.Views;

internal sealed partial class Dialogs
{
    /// <summary>Shows the programs that use items. The act runs while the dialog is open, because a program can ask the person
    /// to save; the dialog closes once every chosen program let go. Closing the dialog stops the act.</summary>
    internal async Task ShowUnlockAsync(UnlockPlan plan)
    {
        var view = new UnlockView(plan);
        var dialog = new Dialog
        {
            Title = plan.Title,
            Glyph = CommandIcons.For(CommandId.Unlock),
            Content = view
        };
        AutomationProperties.SetAutomationId(dialog, "UnlockDialog");
        view.LosesFocus += dialog.FocusClose;
        dialog.PrimaryButtonClick += (_, args) =>
        {
            args.Cancel = true;
            // The act disables the button, and Windows drops the focus of a control that it disables.
            if (!view.FocusRows())
                dialog.FocusClose();
            plan.Start();
        };
        plan.PropertyChanged += (_, _) => Show();
        plan.Finished += dialog.Hide;
        Show();
        await ShowAsync(dialog);
        await plan.StopAsync();

        void Show()
        {
            if (plan.HasAct)
            {
                dialog.PrimaryButtonText = plan.Act;
                // Windows' own mark for an act that asks for an administrator's permission.
                dialog.PrimaryGlyph = plan.NeedsAdministrator ? Segoe.Shield : plan.Purpose switch
                {
                    UnlockPurpose.Delete => CommandIcons.For(CommandId.Delete),
                    UnlockPurpose.Move => CommandIcons.For(CommandId.Move),
                    _ => CommandIcons.For(CommandId.Unlock)
                };
                dialog.PrimaryToolTip = plan.ActTip;
                dialog.IsPrimaryButtonEnabled = plan.CanAct;
                dialog.CloseToolTip = Strings.Get("unlock", "cancel_tip");
            }
            else
            {
                dialog.PrimaryButtonText = string.Empty;
                dialog.CloseButtonText = Strings.Get("buttons", "close");
                dialog.CloseToolTip = null;
            }
            dialog.Footer = plan.Stays is { Length: > 0 } stays ? new DialogFooter.Detail(stays) : null;
        }
    }
}
