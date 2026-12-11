using System.Security;
using Microsoft.Win32;
using Syno.SyCo.Models;

namespace Syno.SyCo.Services.Desktop;

/// <summary>
/// The per-user Run entry that starts pSyCo when the person signs in to Windows. Windows keeps the entry, so pSyCo
/// reads it once at start and writes it only when the person changes the setting. Task Manager can turn the entry
/// off without removing it; pSyCo then counts it as off.
/// </summary>
internal sealed class SignInStart
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ApprovedKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";
    private const string EntryName = "pSyCo";

    private readonly string _command;

    private SignInStart(string command, bool isOn, string? readError)
    {
        _command = command;
        IsOn = isOn;
        ReadError = readError;
    }

    /// <summary>Whether pSyCo starts at sign-in, as read at start.</summary>
    internal bool IsOn { get; }

    /// <summary>Why the entry could not be read; <see cref="IsOn"/> is then false.</summary>
    internal string? ReadError { get; }

    /// <param name="dataFolder">The data folder that this start named on its command line; null for the default one.</param>
    internal static Task<SignInStart> ReadAsync(string? dataFolder) => Task.Run(() =>
    {
        var command = Command(Environment.ProcessPath ?? Path.Join(AppContext.BaseDirectory, "pSyCo.exe"), dataFolder);
        try
        {
            using var run = Registry.CurrentUser.OpenSubKey(RunKey);
            using var approved = Registry.CurrentUser.OpenSubKey(ApprovedKey);
            var isOn = run?.GetValue(EntryName) is string && !IsTurnedOff(approved?.GetValue(EntryName));
            return new SignInStart(command, isOn, null);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or SecurityException)
        {
            return new SignInStart(command, false, $"pSyCo could not read its sign-in entry. {error.Message}");
        }
    });

    /// <summary>Writes or removes the entry off the calling thread, and returns the state Windows now holds.</summary>
    internal Task<bool> SetAsync(bool isOn) => Task.Run(() =>
    {
        using (var run = Registry.CurrentUser.CreateSubKey(RunKey))
        {
            if (isOn)
                run.SetValue(EntryName, _command, RegistryValueKind.String);
            else
                run.DeleteValue(EntryName, throwOnMissingValue: false);
        }
        // Task Manager's choice to turn the entry off would otherwise outlive the person's choice here.
        using (var approved = Registry.CurrentUser.OpenSubKey(ApprovedKey, writable: true))
            approved?.DeleteValue(EntryName, throwOnMissingValue: false);
        return isOn;
    });

    /// <summary>The entry's command line. A data folder that ends in a backslash gets it doubled, so the quote after it closes the argument.</summary>
    internal static string Command(string program, string? dataFolder)
    {
        var command = $"\"{program}\" {StartRequest.SignInArgument}";
        if (dataFolder is null)
            return command;
        var endingBackslashes = dataFolder.Length - dataFolder.TrimEnd('\\').Length;
        return $"{command} --data-dir \"{dataFolder}{new string('\\', endingBackslashes)}\"";
    }

    // The first byte of Explorer's approval value is odd when Task Manager turned the entry off.
    private static bool IsTurnedOff(object? approval) => approval is byte[] { Length: > 0 } bytes && (bytes[0] & 1) == 1;
}
