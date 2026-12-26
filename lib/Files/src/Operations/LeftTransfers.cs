using System.Collections.Immutable;
using System.Diagnostics;
using System.Text.Json;

namespace Syno.Files;

/// <summary>A Copy or Move of an earlier session, with the files that it listed when the program closed.</summary>
/// <param name="Run">An ended run, whose files <see cref="FileOperations.Retry"/> takes as those of any other.</param>
/// <param name="Entries">The selected entries that lead to the files.</param>
public sealed record LeftTransfer(TransferRun Run, FileOperationKind Kind, string Source, ImmutableArray<SourceFolder> Entries, string Destination,
    ExistingFiles Rule, string? Filter);

/// <summary>Keeps the list of files that ended transfers did not do, from one session to the next.</summary>
/// <remarks>It is for files that need no recovery record, above all those that a rule kept. A transfer that failed on files has a
/// record, and Continue lists them again.</remarks>
internal static class LeftTransfers
{
    private sealed record Saved(AdministratorOrders.TransferPart Transfer, ImmutableArray<long?> Sizes);

    /// <param name="left">The files that each run still lists.</param>
    internal static void Save(string file, IEnumerable<(TransferRun Run, IReadOnlyList<TransferFailure> Files)> left)
    {
        Saved[] saved = [.. left.Where(static entry => entry.Files.Count != 0 && entry.Run is { Accepted: not null, LeavesRecord: false }).Select(static entry =>
        {
            TransferItem[] items = [.. entry.Files.Select(static failure => failure.Item)];
            var rest = entry.Run.Accepted!.Narrow(new EntryPaths(items.Select(static item => item.Source)));
            return new Saved(AdministratorOrders.For(rest, items).Transfer!, [.. entry.Files.Select(static failure => failure.Size)]);
        })];
        try
        {
            if (saved.Length == 0)
            {
                File.Delete(file);
                return;
            }
            var written = file + ".tmp";
            File.WriteAllBytes(written, Administrator.Messages.Write(saved));
            File.Move(written, file, overwrite: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Trace.TraceWarning("Could not save the files that were not done: {0}", error.Message);
        }
    }

    internal static ImmutableArray<LeftTransfer> Load(string file)
    {
        try
        {
            return File.Exists(file) ? [.. Administrator.Messages.Parse<Saved[]>(File.ReadAllBytes(file)).Select(Open)] : [];
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            Trace.TraceWarning("Could not read the files that an earlier session did not do: {0}", error.Message);
            return [];
        }
    }

    private static LeftTransfer Open(Saved saved)
    {
        var transfer = saved.Transfer;
        var accepted = transfer.Accept();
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
