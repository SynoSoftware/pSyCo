using Syno.SyCo.Models;

namespace Syno.SyCo.Services.Desktop;

internal static class Drives
{
    /// <summary>
    /// Reads one drive's kind, label and space. Each call asks the drive itself, and on a network drive that stopped
    /// answering it waits until Windows gives up on the network, so call it on a worker of its own.
    /// </summary>
    /// <param name="root">A root that <see cref="Directory.GetLogicalDrives"/> gave, such as <c>C:\</c>.</param>
    internal static DriveAnswer Read(string root)
    {
        var drive = new DriveInfo(root);
        var kind = drive.DriveType switch
        {
            DriveType.Fixed => DriveKind.Fixed,
            DriveType.Removable => DriveKind.Removable,
            DriveType.Network => DriveKind.Network,
            DriveType.CDRom => DriveKind.Optical,
            DriveType.Ram => DriveKind.Ram,
            _ => DriveKind.Unknown
        };
        return drive.IsReady ? new DriveAnswer.Ready(kind, ReadLabel(drive), DiskSpace.ReadSpace(root))
            : new DriveAnswer.NotAvailable(kind);
    }

    private static string? ReadLabel(DriveInfo drive)
    {
        try
        {
            return drive.VolumeLabel is { Length: > 0 } label ? label : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
