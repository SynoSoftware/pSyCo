using System.Diagnostics;
using Syno.SyCo.Models;
using Syno.SyCo.Services.Desktop;

namespace Syno.SyCo.ViewModels;

/// <summary>
/// The drive menu's answers. Each drive is read on a worker of its own and waited for at most <c>wait</c>, so a drive
/// that does not answer delays only its own row and then reads "Not available".
/// </summary>
/// <param name="read">Reads one drive; it may block for as long as the drive does.</param>
internal sealed class DriveList(Func<string, DriveAnswer> read, TimeSpan wait)
{
    /// <summary>The drive list of both panels and the path bar, so they share each drive's read.</summary>
    internal static DriveList Shared { get; } = new(Drives.Read, TimeSpan.FromSeconds(3));

    // A drive that does not answer holds its worker until Windows gives up on it. The read stays here until it ends, so
    // a menu opened again waits on that read instead of blocking a second worker on the same drive.
    private readonly Dictionary<string, (Task<DriveAnswer> Answer, long Started)> _reads = new(StringComparer.OrdinalIgnoreCase);

    /// <returns>The drive's answer, or <see cref="DriveAnswer.NotAvailable"/> with an unknown kind once the wait has passed.</returns>
    internal async Task<DriveAnswer> ReadAsync(string root)
    {
        (Task<DriveAnswer> Answer, long Started) reading;
        lock (_reads)
        {
            if (!_reads.TryGetValue(root, out reading))
            {
                reading = (Task.Run(() => read(root)), Stopwatch.GetTimestamp());
                _reads.Add(root, reading);
                _ = reading.Answer.ContinueWith(Forget, root, CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
        }

        if (reading.Answer.IsCompleted)
            return await reading.Answer.ConfigureAwait(false);
        var left = wait - Stopwatch.GetElapsedTime(reading.Started);
        if (left <= TimeSpan.Zero)
            return new DriveAnswer.NotAvailable(DriveKind.Unknown);
        try
        {
            return await reading.Answer.WaitAsync(left).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            return new DriveAnswer.NotAvailable(DriveKind.Unknown);
        }
    }

    private void Forget(Task<DriveAnswer> ended, object? root)
    {
        lock (_reads)
        {
            if (_reads.TryGetValue((string)root!, out var reading) && reading.Answer == ended)
                _reads.Remove((string)root!);
        }
    }

    /// <summary>A drive's name before it answers, such as "C:".</summary>
    internal static string Letter(string root) => root.TrimEnd('\\');

    /// <summary>A drive's row: its letter, then its label and its space, or what is missing of them.</summary>
    internal static string Caption(string root, DriveAnswer answer) => answer switch
    {
        DriveAnswer.Ready { Label: { } label, Space: { } space } => Strings.Format("panel", "drive_label_space", Letter(root), label,
            ByteSize.Format(space.Free), ByteSize.Format(space.Total)),
        DriveAnswer.Ready { Space: { } space } => Strings.Format("panel", "drive_space", Letter(root),
            ByteSize.Format(space.Free), ByteSize.Format(space.Total)),
        DriveAnswer.Ready { Label: { } label } => Strings.Format("panel", "drive_label_space_unknown", Letter(root), label),
        DriveAnswer.Ready => Strings.Format("panel", "drive_space_unknown", Letter(root)),
        _ => Strings.Format("panel", "drive_not_available", Letter(root))
    };
}
