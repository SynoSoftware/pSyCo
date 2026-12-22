using System.Text.Json;

namespace Syno.Index;

/// <summary>A handle that a process has to a file or folder.</summary>
/// <param name="Handle">The handle's value in that process.</param>
/// <param name="Access">The rights it was opened with, a Windows access mask.</param>
public readonly record struct IndexedHandle(uint Process, ulong Handle, uint Access);

/// <summary>A file or folder that programs use.</summary>
/// <param name="Path">Its NT path, such as \Device\HarddiskVolume3\a.txt.</param>
/// <param name="Running">The processes that run this program.</param>
/// <param name="Loaded">The processes that loaded this library.</param>
public sealed record IndexedUse(string Path, bool IsFolder, IReadOnlyList<IndexedHandle> Open, IReadOnlyList<uint> Running,
    IReadOnlyList<uint> Loaded);

/// <param name="Protected">How many programs Windows does not let the service look into either.</param>
/// <param name="IsLate">Whether the service ran out of time before it had looked at everything.</param>
public sealed record IndexedHolders(IReadOnlyList<IndexedUse> Uses, uint Protected, bool IsLate);

public sealed partial class IndexClient
{
    /// <summary>The most UTF-16 units that the paths of one <see cref="ReadHoldersAsync"/> may have together.</summary>
    /// <remarks>gozlerd's pipe holds 64 KiB that it has not read, and a unit takes up to 6 bytes in the request.</remarks>
    public const int HolderPathLimit = 10_000;

    /// <summary>Asks the service which programs use these files and folders and what lies below them. The service also sees
    /// programs that run as administrator.</summary>
    /// <param name="paths">NT paths without a backslash at their end. The service leaves network shares out.</param>
    /// <remarks>A service older than this request fails with <see cref="IndexFailureKind.UnknownRequest"/>.</remarks>
    public Task<IndexOutcome<IndexedHolders>> ReadHoldersAsync(IReadOnlyList<string> paths, TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        if (paths.Sum(static path => path.Length) > HolderPathLimit)
            throw new ArgumentException("The paths are too long for one request.", nameof(paths));
        // The protocol carries each path as numbers, because a Windows path can hold what no text encoding can.
        var request = JsonSerializer.SerializeToUtf8Bytes(new
        {
            t = "Holders",
            paths = paths.Select(static path => path.Select(static unit => (int)unit))
        });
        return Task.Run(() => RequestAsync(async (frames, _, token) =>
        {
            await frames.SendAsync(request, token).ConfigureAwait(false);
            using var reply = await frames.ReceiveControlAsync(token).ConfigureAwait(false);
            ControlReplies.RequireType(reply.RootElement, "Holders", IndexFailureKind.Refused);
            return new IndexedHolders(ControlReplies.ReadArray(reply.RootElement.GetProperty("files"), ReadUse),
                reply.RootElement.GetProperty("protected").GetUInt32(), reply.RootElement.GetProperty("late").GetBoolean());
        }, timeout, cancellationToken), cancellationToken);
    }

    private static IndexedUse ReadUse(JsonElement file) => new(
        string.Concat(ControlReplies.ReadArray(file.GetProperty("path"), static unit => (char)unit.GetUInt16())),
        file.GetProperty("is_folder").GetBoolean(),
        ControlReplies.ReadArray(file.GetProperty("open"), static open => new IndexedHandle(open.GetProperty("process").GetUInt32(),
            open.GetProperty("handle").GetUInt64(), open.GetProperty("access").GetUInt32())),
        ControlReplies.ReadArray(file.GetProperty("running"), static process => process.GetUInt32()),
        ControlReplies.ReadArray(file.GetProperty("loaded"), static process => process.GetUInt32()));
}
