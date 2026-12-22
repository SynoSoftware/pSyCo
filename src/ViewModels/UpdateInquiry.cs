using Syno.SyCo.Models;

namespace Syno.SyCo.ViewModels;

/// <summary>One check for updates that the person asked for, with Retry after a failure. Closing it cancels the check.</summary>
internal sealed class UpdateInquiry(UpdateCheck check)
{
    // Not disposed: a check that ends after the close still reads its token.
    private readonly CancellationTokenSource _closing = new();

    internal ReleaseVersion Running => check.Running;
    internal bool IsChecking { get; private set; }

    /// <summary>What the last check found; it stays while a Retry runs, and is null before the first answer.</summary>
    internal UpdateOutcome? Outcome { get; private set; }

    /// <summary>The page of a newer release, which Download opens; null when there is none.</summary>
    internal Uri? Page => (Outcome as UpdateOutcome.Available)?.Page;

    internal event Action? Changed;

    /// <summary>Checks, unless a check runs or a newer release is already found.</summary>
    internal async Task CheckAsync()
    {
        if (IsChecking || Page is not null || _closing.IsCancellationRequested)
            return;
        IsChecking = true;
        Changed?.Invoke();
        UpdateOutcome outcome;
        try
        {
            outcome = await check.CheckAsync(_closing.Token);
        }
        catch (OperationCanceledException) when (_closing.IsCancellationRequested)
        {
            return;
        }
        finally
        {
            IsChecking = false;
        }
        if (_closing.IsCancellationRequested)
            return;
        Outcome = outcome;
        Changed?.Invoke();
    }

    internal void Close() => _closing.Cancel();
}
