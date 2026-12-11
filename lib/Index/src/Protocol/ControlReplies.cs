using System.Text.Json;

namespace Syno.Index;

internal readonly record struct Greeting(string Server, bool Ready);

internal static class ControlReplies
{
    internal static Greeting ReadGreeting(JsonElement reply, ushort protocol)
    {
        RequireType(reply, "Hello", IndexFailureKind.Incompatible);
        if (reply.GetProperty("proto").GetUInt16() != protocol)
            throw new IndexRequestException(IndexFailureKind.Incompatible, "The index protocol version does not match.");

        return new Greeting(ReadString(reply, "server"), reply.GetProperty("ready").GetBoolean());
    }

    internal static IndexStatus ReadStatus(JsonElement reply, Greeting greeting)
    {
        RequireType(reply, "Status", IndexFailureKind.Refused);
        return new IndexStatus
        {
            Server = greeting.Server,
            Ready = greeting.Ready,
            Visibility = ReadString(reply, "caller_sees") switch
            {
                "EveryFile" => IndexVisibility.EveryFile,
                "Filtered" => IndexVisibility.Filtered,
                "Unidentified" => IndexVisibility.Unidentified,
                _ => IndexVisibility.Unknown
            },
            Volumes = ReadArray(reply.GetProperty("volumes"), ReadVolume),
            ExcludedMounts = reply.TryGetProperty("left_out", out var leftOut)
                ? ReadArray(leftOut, ReadMounts) : [],
            Aliases = reply.TryGetProperty("links", out var links)
                ? ReadArray(links, link => ReadString(link, "link")) : null,
            Inclusion = reply.TryGetProperty("include", out var include) && include.ValueKind != JsonValueKind.Null
                ? ReadInclusion(include) : null
        };
    }

    internal static void RequireSearchType(JsonElement reply, string expected)
    {
        if (ReadString(reply, "t") is "Skipped" or "FoldersLeftOut")
            throw new IndexRequestException(IndexFailureKind.Refused, "The index could not answer the requested folder scope.");
        RequireType(reply, expected, IndexFailureKind.Refused);
    }

    private static IndexVolume ReadVolume(JsonElement volume)
    {
        var phase = volume.GetProperty("phase");
        return new()
        {
            Id = ReadString(volume, "guid"),
            Mounts = ReadMounts(volume),
            Phase = ReadString(phase, "phase"),
            MetadataPending = volume.GetProperty("metadata_pending").GetBoolean(),
            UnreadFolders = volume.GetProperty("unread_folders").GetUInt64(),
            Entries = volume.TryGetProperty("entries", out var entries) ? entries.GetUInt64() : null,
            Build = volume.TryGetProperty("progress", out var progress) && progress.ValueKind == JsonValueKind.Object
                ? ReadBuild(progress) : null,
            FailureReason = phase.TryGetProperty("reason", out var reason) ? reason.GetString() : null
        };
    }

    // gozlerd writes the build's step as the one property of the object: {"Scanning":{...}} or {"Preparing":{...}}.
    private static IndexBuild? ReadBuild(JsonElement progress)
    {
        if (progress.TryGetProperty("Scanning", out var scanning))
            return new(false, scanning.GetProperty("entries").GetUInt64(),
                scanning.TryGetProperty("percent", out var percent) && percent.ValueKind == JsonValueKind.Number
                    ? percent.GetByte() : null);
        return progress.TryGetProperty("Preparing", out var preparing)
            ? new(true, preparing.GetProperty("entries").GetUInt64(), null) : null;
    }

    private static IReadOnlyList<string> ReadMounts(JsonElement volume) =>
        ReadArray(volume.GetProperty("mounts"), mount =>
            mount.GetString() ?? throw new InvalidDataException("An indexed mount must have a path."));

    private static IndexInclusion ReadInclusion(JsonElement include) => new(
        include.GetProperty("include_new_drives").GetBoolean(),
        include.GetProperty("exclude_hidden").GetBoolean(),
        include.GetProperty("exclude_system").GetBoolean(),
        ReadString(include, "excluded_names"),
        ReadArray(include.GetProperty("drives"), ReadDrive));

    private static IndexDriveChoice ReadDrive(JsonElement drive) => new(
        ReadString(drive, "volume"), drive.GetProperty("indexed").GetBoolean(),
        ReadArray(drive.GetProperty("folders"), folder =>
            new IndexFolderChoice(ReadString(folder, "path"), folder.GetProperty("indexed").GetBoolean())));

    internal static IReadOnlyList<T> ReadArray<T>(JsonElement value, Func<JsonElement, T> read)
    {
        var items = new T[value.GetArrayLength()];
        var index = 0;
        foreach (var item in value.EnumerateArray())
            items[index++] = read(item);
        return Array.AsReadOnly(items);
    }

    internal static void RequireType(JsonElement reply, string expected, IndexFailureKind refusal)
    {
        var type = ReadString(reply, "t");
        if (type == "Error")
        {
            var code = ReadString(reply, "code");
            var kind = code switch
            {
                "Unsupported" => refusal,
                "UnknownRequest" => IndexFailureKind.UnknownRequest,
                "ResultSnapshotGone" => IndexFailureKind.SnapshotExpired,
                _ => IndexFailureKind.Refused
            };
            throw new IndexRequestException(kind, ReadString(reply, "message"));
        }
        if (type != expected)
            throw new InvalidDataException("The index returned an unexpected control reply.");
    }

    internal static string ReadString(JsonElement element, string property) =>
        element.GetProperty(property).GetString() ?? throw new InvalidDataException($"The index omitted {property}.");
}
