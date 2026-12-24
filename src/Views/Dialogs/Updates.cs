using Kit.Controls;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Syno.SyCo.Services;
using Syno.SyCo.ViewModels;

namespace Syno.SyCo.Views;

internal sealed partial class Dialogs
{
    /// <summary>
    /// Checks for a newer release while the dialog shows, then states what the check found in the same dialog. Closing
    /// the dialog cancels the check. A failure offers Retry.
    /// </summary>
    /// <returns>The release's page when the person chose Download; otherwise null.</returns>
    internal async Task<Uri?> CheckForUpdatesAsync(UpdateInquiry inquiry)
    {
        var text = Sentence(string.Empty);
        AutomationProperties.SetLiveSetting(text, AutomationLiveSetting.Polite);
        var dialog = new Dialog { Glyph = Segoe.Download, Content = Lines(text) };
        AutomationProperties.SetAutomationId(dialog, "UpdateDialog");
        dialog.Opened += (_, _) => _ = Work.ObserveAsync(inquiry.CheckAsync());
        dialog.PrimaryButtonClick += (sender, args) =>
        {
            if (inquiry.Page is not null)
                return;
            // Retry checks again in this dialog.
            args.Cancel = true;
            _ = Work.ObserveAsync(inquiry.CheckAsync());
        };
        dialog.Closed += (_, _) => inquiry.Close();
        inquiry.Changed += Show;
        Show();
        var result = await ShowAsync(dialog);
        inquiry.Close();
        return result == ContentDialogResult.Primary ? inquiry.Page : null;

        void Show()
        {
            var running = inquiry.Running;
            // Retry stays in its place, disabled, while the check runs again, so the buttons do not move.
            switch (inquiry.Outcome)
            {
                case UpdateOutcome.Available:
                    SetPrimary(Strings.Get("buttons", "download"), Segoe.Download, Strings.Get("updates", "download_tip"));
                    break;
                case UpdateOutcome.Failed:
                    SetPrimary(Strings.Get("buttons", "retry"), Segoe.RotateCw, Strings.Get("updates", "retry_tip"));
                    break;
                default:
                    dialog.IsPrimaryButtonEnabled = false;
                    dialog.Unasked = true;
                    break;
            }
            if (inquiry.IsChecking || inquiry.Outcome is null)
            {
                dialog.Title = Strings.Caption(CommandId.CheckForUpdates);
                text.Text = Strings.Get("updates", "checking");
                return;
            }
            switch (inquiry.Outcome)
            {
                case UpdateOutcome.Available available:
                    dialog.Title = Strings.Format("updates", "available", available.Latest);
                    text.Text = Strings.Format("updates", "running", running);
                    dialog.CloseButtonText = Strings.Get("buttons", "close");
                    break;
                case UpdateOutcome.Current current:
                    // A check before this one can have shown Retry.
                    dialog.PrimaryButtonText = string.Empty;
                    dialog.Title = Strings.Get("updates", "up_to_date");
                    text.Text = running.IsNewerThan(current.Latest)
                        ? Strings.Format("updates", "running_newer", running, current.Latest)
                        : Strings.Format("updates", "running_latest", running);
                    dialog.CloseButtonText = Strings.Get("buttons", "close");
                    break;
                case UpdateOutcome.Failed failed:
                    dialog.Title = Strings.Get("updates", "failed");
                    text.Text = Describe(failed.Reason);
                    break;
            }
        }

        void SetPrimary(string word, string glyph, string tip)
        {
            dialog.PrimaryButtonText = word;
            dialog.PrimaryGlyph = glyph;
            dialog.PrimaryToolTip = tip;
            dialog.IsPrimaryButtonEnabled = !inquiry.IsChecking;
            dialog.Unasked = false;
        }
    }

    private static string Describe(UpdateFailure failure) => failure switch
    {
        UpdateFailure.TimedOut timedOut => Strings.Format("updates", "timed_out", timedOut.Seconds),
        UpdateFailure.Unreachable unreachable => Strings.Format("updates", "unreachable", WholeSentence(unreachable.Detail)),
        UpdateFailure.ConnectionBroke broke => Strings.Format("updates", "connection_broke", WholeSentence(broke.Detail)),
        UpdateFailure.NoRelease => Strings.Get("updates", "no_release"),
        UpdateFailure.RateLimited => Strings.Get("updates", "rate_limited"),
        UpdateFailure.ErrorStatus error => Strings.Format("updates", "error_status", error.Status),
        UpdateFailure.TooLarge => Strings.Get("updates", "too_large"),
        UpdateFailure.PreRelease preRelease => Strings.Format("updates", "pre_release", preRelease.Tag),
        UpdateFailure.NoVersion noVersion => Strings.Format("updates", "no_version", noVersion.Tag),
        UpdateFailure.ForeignPage => Strings.Get("updates", "foreign_page"),
        _ => Strings.Get("updates", "unreadable")
    };

    // Windows' own words, as one sentence that ends with a full stop.
    private static string WholeSentence(string message)
    {
        var text = message.Trim();
        return text.EndsWith('.') ? text : text + ".";
    }
}
