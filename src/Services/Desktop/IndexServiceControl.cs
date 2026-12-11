using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using Syno.Index;

namespace Syno.SyCo.Services.Desktop;

/// <summary>How a command that ran as administrator ended.</summary>
internal abstract record ElevatedRun
{
    private ElevatedRun() { }

    internal sealed record Done : ElevatedRun;

    /// <summary>The person said no to Windows' permission prompt.</summary>
    internal sealed record Refused : ElevatedRun;

    /// <summary>Windows' words for the failure.</summary>
    internal sealed record Failed(string Reason) : ElevatedRun;

    /// <summary>Windows did not start the commands and gave no reason.</summary>
    internal sealed record NotStarted : ElevatedRun;

    /// <summary>The commands failed with <paramref name="Code"/> and wrote no reason.</summary>
    internal sealed record Ended(int Code) : ElevatedRun;
}

/// <summary>
/// Starts the gozler service with the commands that gozler prints for its state, run as administrator in one
/// <c>cmd /c</c>, so Windows asks for permission once and a failed command stops the ones after it.
/// </summary>
internal static class IndexServiceControl
{
    private const int ErrorCancelled = 1223;

    /// <summary>Starts a stopped service.</summary>
    internal static Task<ElevatedRun> StartAsync() => RunAsync($"net start {IndexService.Name}");

    /// <summary>Lets a disabled service start with Windows again and starts it.</summary>
    internal static Task<ElevatedRun> TurnOnAsync() =>
        RunAsync($"sc.exe config {IndexService.Name} start= auto && net start {IndexService.Name}");

    // The commands run hidden, and net ends with 2 for any failure, so each writes its output to a file whose last
    // line that says something is Windows' reason.
    private static Task<ElevatedRun> RunAsync(string commands) => Task.Run<ElevatedRun>(async () =>
    {
        var log = Path.Combine(Path.GetTempPath(), $"pSyCo-service-{Environment.ProcessId}-{Guid.NewGuid():N}.txt");
        var redirected = string.Join(" && ", commands.Split(" && ").Select(command => $"{command} >>\"{log}\" 2>&1"));
        var start = new ProcessStartInfo(Path.Join(Environment.SystemDirectory, "cmd.exe"), $"/d /c \"{redirected}\"")
        {
            UseShellExecute = true,
            Verb = "runas",
            WindowStyle = ProcessWindowStyle.Hidden,
            WorkingDirectory = Environment.SystemDirectory
        };
        try
        {
            using var process = Process.Start(start);
            if (process is null)
                return new ElevatedRun.NotStarted();
            await process.WaitForExitAsync().ConfigureAwait(false);
            if (process.ExitCode == 0)
                return new ElevatedRun.Done();
            return LastLine(log) is { } reason ? new ElevatedRun.Failed(reason) : new ElevatedRun.Ended(process.ExitCode);
        }
        catch (Win32Exception error) when (error.NativeErrorCode == ErrorCancelled)
        {
            return new ElevatedRun.Refused();
        }
        catch (Win32Exception error)
        {
            return new ElevatedRun.Failed(error.Message);
        }
        finally
        {
            try
            {
                File.Delete(log);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                // A file still held by a command that outlived the wait stays in the temporary folder.
            }
        }
    });

    private static string? LastLine(string log)
    {
        byte[] bytes;
        try
        {
            bytes = File.ReadAllBytes(log);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return null;
        }
        // net writes in the console's code page; sc.exe and newer tools may write UTF-8.
        string text;
        try
        {
            text = new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            text = Encoding.GetEncoding(CultureInfo.CurrentCulture.TextInfo.OEMCodePage).GetString(bytes);
        }
        // net's closing pointer to NET HELPMSG says nothing itself.
        return text.Split('\n').Select(line => line.Trim())
            .LastOrDefault(line => line.Length > 0 && !line.Contains("NET HELPMSG", StringComparison.OrdinalIgnoreCase));
    }
}
