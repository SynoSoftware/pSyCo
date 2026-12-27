using System.Collections.Immutable;
using System.Diagnostics;
using System.Text.Json;

namespace Syno.Files;

/// <summary>A Copy or Move of an earlier session, with the files that it listed when the program closed.</summary>
/// <param name="Run">An ended run, whose files <see cref="FileOperations.Retry"/> takes as those of any other.</param>
/// <param name="Entries">The selected entries that lead to the files.</param>
public sealed record LeftTransfer(TransferRun Run, FileOperationKind Kind, string Source, ImmutableArray<SourceFolder> Entries, string Destination,
    ExistingFiles Rule, string? Filter);

/// <summary>Files of a transfer that the person can still retry or skip.</summary>
/// <param name="Lists">Whether a source path is one of them. It runs after the shutdown, on another thread.</param>
public sealed record LeftFiles(TransferRun Run, Func<string, bool> Lists)
{
    /// <summary>The later run that took the files and had not ended. Those that it did are not left; null when no run took them.</summary>
    public TransferRun? Retry { get; init; }
}

/// <summary>Keeps the list of files that ended transfers did not do, from one session to the next.</summary>
/// <remarks>It is for files that need no recovery record, above all those that a rule kept. A transfer that failed on files has a
/// record, and Continue lists them again.</remarks>
internal static class LeftTransfers
{
    // Far above a list of 100,000 files.
    private const int MostBytes = 128 << 20;

    private sealed record Saved(AdministratorOrders.TransferPart Transfer, ImmutableArray<long?> Sizes);

    internal static void Save(string file, IEnumerable<LeftFiles> left)
    {
        Saved[] saved = [.. left.GroupBy(static part => part.Run).Select(Read).OfType<Saved>()];
        try
        {
            if (saved.Length == 0)
            {
                File.Delete(file);
                return;
            }
            var written = file + ".tmp";
            using (var stream = File.Create(written))
            {
                stream.Write(Administrator.Messages.Write(saved));
                stream.Flush(flushToDisk: true);
            }
            File.Move(written, file, overwrite: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Trace.TraceWarning("Could not save the files that were not done: {0}", error.Message);
        }
    }

    private static Saved? Read(IGrouping<TransferRun, LeftFiles> left)
    {
        if (left.Key is not { Accepted: { } accepted } run)
            return null;
        var parts = left.Select(static part =>
            (part.Lists, part.Retry, Done: part.Retry?.ReadProgress().Progress.Handled.ToHashSet(StringComparer.OrdinalIgnoreCase))).ToArray();
        TransferFailure[] files = [.. run.ReadProgress().Progress.Failures.Where(failure => failure.Item.Source is var source && !run.Records(source) &&
            Array.Exists(parts, part => part.Lists(source) && part.Retry?.Records(source) != true && part.Done?.Contains(source) != true))];
        if (files.Length == 0)
            return null;
        TransferItem[] items = [.. files.Select(static failure => failure.Item)];
        var rest = accepted.Narrow(new EntryPaths(items.Select(static item => item.Source)));
        return new Saved(AdministratorOrders.PartOf(rest, items), [.. files.Select(static failure => failure.Size)]);
    }

    /// <returns>Null when the file is there and cannot be read now.</returns>
    internal static ImmutableArray<LeftTransfer>? Load(string file)
    {
        try
        {
            if (new FileInfo(file) is not { Exists: true, Length: <= MostBytes })
                return [];
            using var document = JsonDocument.Parse(File.ReadAllBytes(file));
            return document.RootElement.ValueKind == JsonValueKind.Array
                ? [.. document.RootElement.EnumerateArray().Select(TryOpen).OfType<LeftTransfer>()] : [];
        }
        catch (JsonException error)
        {
            Trace.TraceWarning("The files that an earlier session did not do are damaged: {0}", error.Message);
            return [];
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Trace.TraceWarning("Could not read the files that an earlier session did not do: {0}", error.Message);
            return null;
        }
    }

    // Another version can have written the file, and then any part can be missing. The list must never keep file operations from
    // starting, so an entry that does not open is left out, whatever is wrong with it.
    private static LeftTransfer? TryOpen(JsonElement saved)
    {
        try
        {
            return Open(Administrator.Messages.Parse<Saved>(saved));
        }
        catch (Exception error)
        {
            Trace.TraceWarning("Files that an earlier session did not do could not be listed: {0}", error.Message);
            return null;
        }
    }

    private static LeftTransfer Open(Saved saved)
    {
        var transfer = saved.Transfer;
        var accepted = (transfer with { IsContinued = true }).Accept();
        if (transfer.Items.Any(static item => item?.Source is null) || transfer.Items.Length != saved.Sizes.Length)
            throw new JsonException("An entry has no file.");
        var failures = transfer.Items.Zip(saved.Sizes, static (item, size) => new TransferFailure(item, size)).ToImmutableList();
        var run = new TransferRun(new TransferAnswers(), (operation, _) =>
        {
            ((TransferRun)operation).Accepted = accepted;
            operation.Update(failures, static (progress, found) => progress with { FoundFailures = found });
            var report = new TransferReport(transfer.Items, Stopped: false);
            return Task.FromResult(accepted.Action == TransferAction.Move ? report.From(accepted) : report);
        }, CancellationToken.None, CancellationToken.None);
        return new(run, accepted.Action == TransferAction.Move ? FileOperationKind.Move : FileOperationKind.Copy, accepted.Source.Path,
            [.. transfer.Sources.Select(static part => new SourceFolder(new FolderReference(part.Path, part.Identity), part.Entries))],
            accepted.Destination, accepted.Policy, accepted.Source.CopyFilter?.Text);
    }
}
