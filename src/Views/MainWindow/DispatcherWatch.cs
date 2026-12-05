#if DEBUG
using System.Diagnostics;
using Microsoft.UI.Dispatching;

namespace Syno.SynapseCommander.Views;

public sealed partial class MainWindow
{
    private static readonly TimeSpan DispatcherDeadline = TimeSpan.FromMilliseconds(200);
    private readonly CancellationTokenSource _dispatcherWatch = new();

    private void StartDispatcherWatch()
    {
        var dispatcher = DispatcherQueue;
        var page = _model.Page;
        var cancellation = _dispatcherWatch.Token;
        _ = Task.Run(() => WatchDispatcherAsync(dispatcher, page, cancellation));
    }

    private async Task WatchDispatcherAsync(DispatcherQueue dispatcher, PageId page, CancellationToken cancellation)
    {
        try
        {
            while (true)
            {
                await Task.Delay(DispatcherDeadline, cancellation).ConfigureAwait(false);
                var reply = new TaskCompletionSource<PageId>(TaskCreationOptions.RunContinuationsAsynchronously);
                if (!dispatcher.TryEnqueue(() => reply.SetResult(_model.Page)))
                    return;

                try
                {
                    page = await reply.Task.WaitAsync(DispatcherDeadline, cancellation).ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                    Trace.TraceWarning("The UI dispatcher did not answer within 200 ms. Last responsive page: {0}.", page);
                    page = await reply.Task.WaitAsync(cancellation).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
        }
    }
}
#endif
