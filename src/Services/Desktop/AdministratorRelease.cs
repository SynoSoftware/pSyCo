using System.Collections.Immutable;
using System.ComponentModel;
using System.Diagnostics;
using Syno.Files;
using Syno.SyCo.Models;

namespace Syno.SyCo.Services.Desktop;

/// <summary>
/// Releases items from programs that only an administrator may change. A second pSyCo process carries out the saved
/// orders as administrator, so Windows asks for permission once and this process keeps the person's own rights.
/// </summary>
internal static class AdministratorRelease
{
    private const int ErrorCancelled = 1223;

    /// <returns>The outcome of each order, in their order.</returns>
    internal static Task<ImmutableArray<ReleaseOutcome>> RunAsync(ImmutableArray<ReleaseOrder> orders, CancellationToken token) =>
        Task.Run<ImmutableArray<ReleaseOutcome>>(async () =>
    {
        var file = Path.Combine(Path.GetTempPath(), $"pSyCo-unlock-{Environment.ProcessId}-{Guid.NewGuid():N}.json");
        try
        {
            var start = new ProcessStartInfo(Environment.ProcessPath!)
            {
                UseShellExecute = true,
                Verb = "runas",
                WorkingDirectory = Environment.SystemDirectory,
                ArgumentList = { StartRequest.UnlockArgument, file, await HolderRelease.SaveAsync(file, orders, token).ConfigureAwait(false) }
            };
            using var process = Process.Start(start);
            if (process is null)
                return ForAll(new ReleaseOutcome.Declined());
            // The other process stops when its orders are gone.
            await using var cancelling = token.Register(() => Delete(file)).ConfigureAwait(false);
            await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            return HolderRelease.ReadExitCode(process.ExitCode, orders.Length);
        }
        catch (Win32Exception error)
        {
            return ForAll(error.NativeErrorCode == ErrorCancelled ? new ReleaseOutcome.Declined()
                : new ReleaseOutcome.Failed(error.NativeErrorCode));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return ForAll(new ReleaseOutcome.Failed(error.HResult & 0xFFFF));
        }
        finally
        {
            Delete(file);
        }

        ImmutableArray<ReleaseOutcome> ForAll(ReleaseOutcome outcome) => [.. Enumerable.Repeat(outcome, orders.Length)];
    }, token);

    private static void Delete(string file)
    {
        try
        {
            File.Delete(file);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Trace.TraceWarning("Unable to delete the unlock orders: {0}", error);
        }
    }
}
