using System.ComponentModel;
using System.Diagnostics;

namespace Syno.SynapseCommander.Services.Desktop;

internal sealed record PromptRequest(string Folder, string? Command);

internal abstract record PromptLaunch
{
    private PromptLaunch() { }

    internal sealed record Started : PromptLaunch;
    internal sealed record UnsupportedFolder : PromptLaunch;
    internal sealed record InvalidCommand : PromptLaunch;
    internal sealed record Failed(int WindowsError) : PromptLaunch;
}

internal static class CommandPrompt
{
    private const int CommandLimit = 8191;

    internal static Task<PromptLaunch> LaunchAsync(PromptRequest request) => Task.Run(() => Launch(request));

    private static PromptLaunch Launch(PromptRequest request)
    {
        var root = Path.GetPathRoot(request.Folder);
        if (root is not { Length: 3 } || root[1] != ':' || !Path.IsPathFullyQualified(request.Folder))
            return new PromptLaunch.UnsupportedFolder();

        if (request.Command is { } command &&
            (command.Length > CommandLimit || command.IndexOfAny(['\0', '\r', '\n']) >= 0))
            return new PromptLaunch.InvalidCommand();
        var executable = Path.Join(Environment.SystemDirectory, "cmd.exe");
        var arguments = request.Command is null ? "/d /v:off" : $"/d /v:off /s /k \"{request.Command}\"";
        if (executable.Length + 3 + arguments.Length > CommandLimit)
            return new PromptLaunch.InvalidCommand();

        try
        {
            using var process = Process.Start(new ProcessStartInfo
            {
                FileName = executable,
                Arguments = arguments,
                WorkingDirectory = request.Folder,
                UseShellExecute = true,
            });
            return new PromptLaunch.Started();
        }
        catch (Win32Exception failure)
        {
            return new PromptLaunch.Failed(failure.NativeErrorCode);
        }
    }
}
