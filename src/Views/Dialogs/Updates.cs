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
            dialog.Title = "Check for updates";
            text.Text = "Asking github.com for the latest release of pSyCo…";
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
                    dialog.Title = $"pSyCo {available.Latest} is available";
                    text.Text = $"You have {running}.";
                    SetPrimary("Download", Segoe.Download,
                        "Open the release’s page on GitHub in the browser, where you download its setup");
                    dialog.CloseButtonText = "Close";
                    break;
                case UpdateOutcome.Current current:
                    dialog.Title = "pSyCo is up to date";
                    text.Text = running.IsNewerThan(current.Latest)
                        ? $"You have {running}, which is newer than the latest release, {current.Latest}."
                        : $"You have the latest version, {running}.";
                    dialog.PrimaryButtonText = string.Empty;
                    dialog.Unasked = true;
                    dialog.CloseButtonText = "Close";
                    break;
                case UpdateOutcome.Failed failed:
                    dialog.Title = "Couldn’t check for updates";
                    text.Text = failed.Reason;
                    SetPrimary("Retry", Segoe.RotateCw, "Ask github.com again");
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
}
