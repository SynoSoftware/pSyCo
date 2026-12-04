namespace Syno.SynapseCommander.Shared;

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
}
