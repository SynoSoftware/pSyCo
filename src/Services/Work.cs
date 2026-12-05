using System.Diagnostics;

namespace Syno.SynapseCommander.Services;

internal sealed class Work
{
    private Task _lastWrite = Task.CompletedTask;

    // The window submits accepted saves in order from its owning thread.
    public Task WriteAsync(Action write) => _lastWrite = WriteAfterAsync(_lastWrite, write);

    private static async Task WriteAfterAsync(Task previous, Action write)
    {
        await previous.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        await Task.Run(write).ConfigureAwait(false);
    }

    internal static async Task ObserveAsync(Task task)
    {
        try
        {
            await task.ConfigureAwait(false);
        }
        catch (Exception error)
        {
            Trace.TraceError("{0}", error);
        }
    }
}

internal sealed class ReadCancellation : IAsyncDisposable
{
    private readonly CancellationTokenSource _source = new();
    private Task? _canceling;

    internal CancellationToken Token => _source.Token;
    internal void Cancel() => _canceling ??= _source.CancelAsync();

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (_canceling is { } pending)
                await pending.ConfigureAwait(false);
        }
        finally
        {
            _source.Dispose();
        }
    }
}
