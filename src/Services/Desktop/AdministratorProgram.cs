using System.Diagnostics;

namespace Syno.SyCo.Services.Desktop;

/// <summary>
/// Starts pSyCo a second time as administrator, without a window, so Windows asks for permission and this process keeps the
/// person's own rights.
/// </summary>
internal static class AdministratorProgram
{
    /// <returns>The process, once the person has allowed it.</returns>
    /// <exception cref="System.ComponentModel.Win32Exception">The person refused, or Windows could not start it.</exception>
    internal static Process? Start(params string[] arguments)
    {
        var start = new ProcessStartInfo(Environment.ProcessPath!)
        {
            UseShellExecute = true,
            Verb = "runas",
            WorkingDirectory = Environment.SystemDirectory
        };
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);
        return Process.Start(start);
    }
}
