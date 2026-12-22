using System.Text.Json;

namespace Syno.Index;

/// <summary>Why the service has no figure of a drive.</summary>
public enum DriveUnread
{
    /// <summary>The drive or its driver does not report the figure.</summary>
    NotReported,

    /// <summary>The service may not open the drive.</summary>
    NoRights,

    /// <summary>The service reads health only from NVMe drives, and this drive is on another bus.</summary>
    UnsupportedBus,

    /// <summary>Windows failed the read.</summary>
    Failed
}

/// <summary>A physical drive and its own figures of its health.</summary>
/// <param name="Mounts">The mount points of the fixed volumes on the drive, such as C:\.</param>
/// <param name="Bus">Windows' STORAGE_BUS_TYPE; null when it could not be read.</param>
/// <param name="Used">The drive's estimate of the rated life it has used, in percent. It passes 100, and 255 means 255 or more.</param>
/// <param name="Written">The bytes written to the drive over its life.</param>
/// <param name="Unread">Why <paramref name="Used"/> or <paramref name="Written"/> is null; null when both are known.</param>
/// <param name="ErrorCode">Windows' error code when <paramref name="Unread"/> is <see cref="DriveUnread.Failed"/>.</param>
public sealed record IndexedDrive(string? Model, IReadOnlyList<string> Mounts, int? Bus, byte? Used, ulong? Written,
    DriveUnread? Unread, uint? ErrorCode);

/// <summary>The limits of writing that the service watches; it does not watch a limit that is null.</summary>
/// <param name="FileWrites">Writes to one file in an hour.</param>
/// <param name="FileBytes">Bytes written to one file in an hour.</param>
/// <param name="FolderBytes">Bytes written to the files directly in one folder in an hour.</param>
/// <param name="ProgramBytes">Bytes one program wrote in an hour.</param>
/// <param name="DriveWeeks">Bytes a drive wrote in a week, as this many normal weeks.</param>
public sealed record WriteLimits(uint? FileWrites, ulong? FileBytes, ulong? FolderBytes, ulong? ProgramBytes, uint? DriveWeeks,
    bool CopiedIntoItself)
{
    public bool IsOff => this is
    {
        FileWrites: null, FileBytes: null, FolderBytes: null, ProgramBytes: null, DriveWeeks: null, CopiedIntoItself: false
    };
}

/// <summary>How far a client has read the service's events. The default is the start of a watch.</summary>
/// <param name="Run">The service's id of its own run. A service that starts again has another id and numbers from the start.</param>
public readonly record struct WritePosition(ulong Run, ulong Number);

/// <summary>What wrote or received so much that a limit was crossed. A path is null when the file or folder is gone.</summary>
public abstract record WriteEvent
{
    private WriteEvent() { }

    public sealed record FileWrites(string? Path, ulong Count, bool IsAtLeast) : WriteEvent;
    public sealed record FileBytes(string? Path, ulong Bytes, bool IsAtLeast) : WriteEvent;
    public sealed record FolderBytes(string? Path, ulong Bytes, bool IsAtLeast) : WriteEvent;

    /// <param name="Path">The program's full path, or only its file name when the service may not name its folder to this user.</param>
    public sealed record ProgramBytes(string Path, ulong Bytes) : WriteEvent;

    /// <param name="Counted">The time in which the drive wrote <paramref name="Bytes"/>, at most a week.</param>
    /// <param name="NormalWeeks">How many normal weeks <paramref name="Bytes"/> are.</param>
    public sealed record DriveWeek(string? Model, IReadOnlyList<string> Mounts, ulong Bytes, TimeSpan Counted,
        double NormalWeeks) : WriteEvent;

    /// <param name="Copies">How many times the folder's path repeats.</param>
    public sealed record CopiedIntoItself(string Path, uint Copies) : WriteEvent;
}

/// <param name="Position">Where the next request starts.</param>
public sealed record WriteEvents(WritePosition Position, IReadOnlyList<WriteEvent> Events);

public sealed partial class IndexClient
{
    // gozler's own limit: a path that repeats fewer times is an ordinary nested folder.
    private const uint FewestCopies = 4;

    /// <summary>Asks the service for the health that each physical drive reports.</summary>
    /// <remarks>A service older than this request fails with <see cref="IndexFailureKind.UnknownRequest"/>.</remarks>
    public Task<IndexOutcome<IReadOnlyList<IndexedDrive>>> ReadDriveHealthAsync(TimeSpan timeout,
        CancellationToken cancellationToken = default) =>
        Task.Run(() => RequestAsync(async (frames, _, token) =>
        {
            await frames.SendAsync("""{"t":"DiskHealth"}"""u8.ToArray(), token).ConfigureAwait(false);
            using var reply = await frames.ReceiveControlAsync(token).ConfigureAwait(false);
            ControlReplies.RequireType(reply.RootElement, "DiskHealth", IndexFailureKind.Refused);
            return ControlReplies.ReadArray(reply.RootElement.GetProperty("disks"), ReadDrive);
        }, timeout, cancellationToken), cancellationToken);

    /// <summary>
    /// Waits until something crosses one of <paramref name="limits"/> and returns it. The service watches a limit only
    /// while a client waits for it.
    /// </summary>
    /// <param name="after">The position of the last reply. The start of a watch is answered at once, with the drives that
    /// are over their limit and with no earlier event.</param>
    /// <param name="connectTimeout">The longest wait for the service to accept the request; the wait for an event has no limit.</param>
    /// <remarks>A service older than this request fails with <see cref="IndexFailureKind.UnknownRequest"/>.</remarks>
    public Task<IndexOutcome<WriteEvents>> WaitForWritesAsync(WriteLimits limits, WritePosition after, TimeSpan connectTimeout,
        CancellationToken cancellationToken)
    {
        var request = JsonSerializer.SerializeToUtf8Bytes(new
        {
            t = "Wear",
            after = new { run = after.Run, number = after.Number },
            copies = limits.CopiedIntoItself ? FewestCopies : uint.MaxValue,
            limits = new
            {
                file_writes = limits.FileWrites,
                file_written = limits.FileBytes,
                folder_written = limits.FolderBytes,
                program_written = limits.ProgramBytes,
                disk_week = limits.DriveWeeks
            }
        });
        return Task.Run(() => RequestAsync(async (frames, _, token) =>
        {
            await frames.SendAsync(request, token).ConfigureAwait(false);
            using var reply = await frames.ReceiveControlAsync(token).ConfigureAwait(false);
            ControlReplies.RequireType(reply.RootElement, "Wear", IndexFailureKind.Refused);
            return ReadWrites(reply.RootElement, limits);
        }, connectTimeout, cancellationToken, connectDeadlineOnly: true), cancellationToken);
    }

    private static IndexedDrive ReadDrive(JsonElement drive)
    {
        var (unread, code) = drive.GetProperty("unread") switch
        {
            { ValueKind: JsonValueKind.Null } => ((DriveUnread?)null, (uint?)null),
            // gozlerd writes a reason with a value as the one property of an object: {"Failed":{"code":5}}.
            { ValueKind: JsonValueKind.Object } reason when reason.TryGetProperty("Failed", out var failed) =>
                (DriveUnread.Failed, failed.GetProperty("code").GetUInt32()),
            { ValueKind: JsonValueKind.String } reason => (reason.GetString() switch
            {
                "NoRights" => DriveUnread.NoRights,
                "UnsupportedBus" => DriveUnread.UnsupportedBus,
                _ => DriveUnread.NotReported
            }, null),
            _ => (DriveUnread.NotReported, null)
        };
        return new(drive.GetProperty("model").GetString(), ReadPaths(drive.GetProperty("mounts")),
            Number(drive.GetProperty("bus"), static bus => bus.GetInt32()),
            Number(drive.GetProperty("used"), static used => used.GetByte()),
            Number(drive.GetProperty("written"), static written => written.GetUInt64()), unread, code);

        static T? Number<T>(JsonElement value, Func<JsonElement, T> read) where T : struct =>
            value.ValueKind == JsonValueKind.Null ? null : read(value);
    }

    private static WriteEvents ReadWrites(JsonElement reply, WriteLimits limits)
    {
        var position = new WritePosition(reply.GetProperty("run").GetUInt64(), reply.GetProperty("highest").GetUInt64());
        var events = new List<WriteEvent>();
        foreach (var folder in reply.GetProperty("events").EnumerateArray())
            events.Add(new WriteEvent.CopiedIntoItself(ControlReplies.ReadString(folder, "top"), folder.GetProperty("copies").GetUInt32()));
        if (reply.TryGetProperty("alarms", out var alarms))
        {
            foreach (var alarm in alarms.EnumerateArray())
            {
                if (ReadAlarm(alarm, limits) is { } crossed)
                    events.Add(crossed);
            }
        }
        return new(position, events);
    }

    /// <returns>Null for a limit that this client did not ask for.</returns>
    private static WriteEvent? ReadAlarm(JsonElement alarm, WriteLimits limits)
    {
        var what = alarm.GetProperty("what");
        var value = alarm.GetProperty("value").GetUInt64();
        var atLeast = alarm.GetProperty("at_least").GetBoolean();
        if (what.ValueKind != JsonValueKind.Object)
            return null;
        if (what.TryGetProperty("FileWrites", out var writes))
            return new WriteEvent.FileWrites(writes.GetProperty("path").GetString(), value, atLeast);
        if (what.TryGetProperty("FileWritten", out var file))
            return new WriteEvent.FileBytes(file.GetProperty("path").GetString(), value, atLeast);
        if (what.TryGetProperty("FolderWritten", out var folder))
            return new WriteEvent.FolderBytes(folder.GetProperty("path").GetString(), value, atLeast);
        if (what.TryGetProperty("ProgramWritten", out var program))
            return new WriteEvent.ProgramBytes(ControlReplies.ReadString(program, "path"), value);
        if (what.TryGetProperty("DiskWeek", out var drive) && limits.DriveWeeks is { } weeks)
        {
            // The service gives the limit in bytes, which is the asked number of normal weeks.
            var limit = alarm.GetProperty("limit").GetUInt64();
            return new WriteEvent.DriveWeek(drive.GetProperty("model").GetString(), ReadPaths(drive.GetProperty("mounts")), value,
                TimeSpan.FromTicks(alarm.GetProperty("time").GetInt64() - drive.GetProperty("since").GetInt64()),
                limit == 0 ? 0 : (double)value * weeks / limit);
        }
        return null;
    }

    private static IReadOnlyList<string> ReadPaths(JsonElement paths) => ControlReplies.ReadArray(paths, static path =>
        path.GetString() ?? throw new InvalidDataException("The index omitted a mount point."));
}
