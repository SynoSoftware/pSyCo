using System.Diagnostics;
using System.Globalization;
using System.Text.Json;

namespace Syno.Index;

/// <summary>The files of one class of an <see cref="IndexedComparison"/>.</summary>
/// <param name="Bytes">The size of the source files together.</param>
/// <param name="ExistingBytes">The size of the files that have their names at the destination.</param>
public readonly record struct ComparedFiles(ulong Files, ulong Bytes, ulong ExistingBytes = 0);

/// <summary>How the files below a selected folder compare with what the destination holds. Each file is in one class.</summary>
public sealed record IndexedComparison
{
    /// <summary>Nothing has the file's name at the destination.</summary>
    public ComparedFiles Missing { get; init; }
    /// <summary>The destination's file was written before the source.</summary>
    public ComparedFiles Older { get; init; }
    /// <summary>The destination's file was written after the source.</summary>
    public ComparedFiles Newer { get; init; }
    /// <summary>The same date and size.</summary>
    public ComparedFiles Same { get; init; }
    /// <summary>The same date and another size.</summary>
    public ComparedFiles Resized { get; init; }
    /// <summary>A folder has the file's name, or a file has the name of a folder above it.</summary>
    public ComparedFiles Blocked { get; init; }
    /// <summary>The index cannot tell what these files meet.</summary>
    public ComparedFiles Unknown { get; init; }
    /// <summary>Every file is in its class with its size; otherwise each number is "at least".</summary>
    public bool IsComplete { get; init; }
}

public sealed partial class IndexClient
{
    // gozlerd's pipe holds 64 KiB that it has not read, and a UTF-16 unit takes up to 6 bytes in the request.
    private const int CompareRequestBytes = 60 * 1024;
    private const int CompareEntryBytes = 64;

    /// <summary>Compares the files below folders of one volume with the folder that they would be copied into, from the index alone.</summary>
    /// <param name="folders">The ID of each folder and the name that it gets at the destination.</param>
    /// <param name="into">The destination folder; null when it does not exist yet.</param>
    /// <returns>One answer for each folder, in their order; null for one that the index does not have.</returns>
    /// <remarks>A service older than this request fails with <see cref="IndexFailureKind.UnknownRequest"/>.</remarks>
    public Task<IndexOutcome<IReadOnlyList<IndexedComparison?>>> CompareAsync(Guid volume, IReadOnlyList<(UInt128 FileId, string Name)> folders,
        IndexedIdentity? into, TimeSpan timeout, CancellationToken cancellationToken = default) =>
        Task.Run(() => RequestAsync<IReadOnlyList<IndexedComparison?>>(async (frames, _, token) =>
        {
            var started = Stopwatch.GetTimestamp();
            var answers = new List<IndexedComparison?>(folders.Count);
            while (answers.Count < folders.Count)
            {
                // A little earlier than the client gives up, so what the service counted by then still arrives.
                var left = (long)((timeout - Stopwatch.GetElapsedTime(started)).TotalMilliseconds * 0.8);
                var part = TakePart(folders, answers.Count);
                await frames.SendAsync(CompareMessage(volume, part, into, Math.Max(left, 0)), token).ConfigureAwait(false);
                using var reply = await frames.ReceiveControlAsync(token).ConfigureAwait(false);
                ControlReplies.RequireType(reply.RootElement, "Compared", IndexFailureKind.Refused);
                var entries = ControlReplies.ReadArray(reply.RootElement.GetProperty("entries"), ReadComparison);
                if (entries.Count != part.Length)
                    throw new InvalidDataException("The index did not answer for each compared folder.");
                answers.AddRange(entries);
            }
            return answers;
        }, timeout, cancellationToken), cancellationToken);

    private static (UInt128 FileId, string Name)[] TakePart(IReadOnlyList<(UInt128 FileId, string Name)> folders, int first)
    {
        var bytes = 0;
        return [.. folders.Skip(first).TakeWhile((folder, index) =>
            (bytes += CompareEntryBytes + 6 * folder.Name.Length) <= CompareRequestBytes || index == 0)];
    }

    private static byte[] CompareMessage(Guid volume, IEnumerable<(UInt128 FileId, string Name)> folders, IndexedIdentity? into, long limit) =>
        JsonSerializer.SerializeToUtf8Bytes(new
        {
            t = "Compare",
            volume = VolumePath(volume),
            entries = folders.Select(static folder => new
            {
                file_id = Hex(folder.FileId),
                name = folder.Name.Select(static unit => (int)unit)
            }),
            into = into is { } target
                ? new { Folder = new { volume = VolumePath(target.Volume), file_id = Hex(target.FileId) } } : (object)"New",
            limit_ms = limit
        });

    private static string Hex(UInt128 id) => id.ToString("x32", CultureInfo.InvariantCulture);

    private static string VolumePath(Guid volume) => $@"\\?\Volume{volume:B}";

    private static IndexedComparison? ReadComparison(JsonElement entry) => entry.ValueKind == JsonValueKind.Null ? null : new()
    {
        Missing = ReadClass(entry, "missing"),
        Older = ReadClass(entry, "older"),
        Newer = ReadClass(entry, "newer"),
        Same = ReadClass(entry, "same"),
        Resized = ReadClass(entry, "resized"),
        Blocked = ReadClass(entry, "blocked"),
        Unknown = ReadClass(entry, "unknown"),
        IsComplete = entry.GetProperty("complete").GetBoolean()
    };

    // The service leaves out a class without files.
    private static ComparedFiles ReadClass(JsonElement entry, string name) => entry.TryGetProperty(name, out var found)
        ? new(found.GetProperty("files").GetUInt64(), found.GetProperty("bytes").GetUInt64(), found.GetProperty("there_bytes").GetUInt64())
        : default;
}
