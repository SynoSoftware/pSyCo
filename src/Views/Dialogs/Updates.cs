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
    internal async Task<Uri?> CheckForUpdatesAsync(UpdateCheck check)
    {
        var text = Sentence(string.Empty);
        AutomationProperties.SetLiveSetting(text, AutomationLiveSetting.Polite);
        var dialog = new Dialog { Glyph = Segoe.Download, Content = Lines(text) };
        AutomationProperties.SetAutomationId(dialog, "UpdateDialog");
        // Not disposed: a check that ends after the dialog closes still reads its token.
        var closing = new CancellationTokenSource();
        Uri? page = null;
        var isChecking = false;
        dialog.Opened += (_, _) =>
        {
            if (!isChecking && page is null)
                _ = Work.ObserveAsync(RunAsync());
        };
        dialog.PrimaryButtonClick += (sender, args) =>
        {
            if (page is not null)
                return;
            // Retry checks again in this dialog.
            args.Cancel = true;
            if (!isChecking)
                _ = Work.ObserveAsync(RunAsync());
        };
        dialog.Closed += (_, _) => closing.Cancel();
        ShowChecking();
        var result = await ShowAsync(dialog);
        closing.Cancel();
        return result == ContentDialogResult.Primary ? page : null;

        async Task RunAsync()
        {
            isChecking = true;
            ShowChecking();
            UpdateOutcome outcome;
            try
            {
                outcome = await check.CheckAsync(closing.Token);
            }
            catch (OperationCanceledException) when (closing.IsCancellationRequested)
            {
                return;
            }
            finally
            {
                isChecking = false;
            }
            if (closing.IsCancellationRequested)
                return;
            Show(outcome);
        }

        // Retry stays in its place, disabled, while the check runs again, so the buttons do not move.
        void ShowChecking()
        {
            dialog.Title = Strings.Caption(CommandId.CheckForUpdates);
            text.Text = Strings.Get("updates", "checking");
            dialog.IsPrimaryButtonEnabled = false;
            if (dialog.PrimaryButtonText.Length == 0)
                dialog.Unasked = true;
        }

        void Show(UpdateOutcome outcome)
        {
            var running = check.Running;
            switch (outcome)
            {
                case UpdateOutcome.Available available:
                    page = available.Page;
                    dialog.Title = Strings.Format("updates", "available", available.Latest);
                    text.Text = Strings.Format("updates", "running", running);
                    SetPrimary(Strings.Get("buttons", "download"), Segoe.Download, Strings.Get("updates", "download_tip"));
                    dialog.CloseButtonText = Strings.Get("buttons", "close");
                    break;
                case UpdateOutcome.Current current:
                    dialog.Title = Strings.Get("updates", "up_to_date");
                    text.Text = running.IsNewerThan(current.Latest)
                        ? Strings.Format("updates", "running_newer", running, current.Latest)
                        : Strings.Format("updates", "running_latest", running);
                    dialog.PrimaryButtonText = string.Empty;
                    dialog.Unasked = true;
                    dialog.CloseButtonText = Strings.Get("buttons", "close");
                    break;
                case UpdateOutcome.Failed failed:
                    dialog.Title = Strings.Get("updates", "failed");
                    text.Text = Describe(failed.Reason);
                    SetPrimary(Strings.Get("buttons", "retry"), Segoe.RotateCw, Strings.Get("updates", "retry_tip"));
                    break;
            }
        }

        void SetPrimary(string word, string glyph, string tip)
        {
            dialog.PrimaryButtonText = word;
            dialog.PrimaryGlyph = glyph;
            dialog.PrimaryToolTip = tip;
            dialog.IsPrimaryButtonEnabled = true;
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
