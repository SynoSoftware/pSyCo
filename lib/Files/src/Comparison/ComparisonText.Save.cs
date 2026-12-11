using System.Buffers;
using System.ComponentModel;
using System.Runtime.Versioning;
using System.Security.Cryptography;

namespace Syno.Files;

public abstract record ComparisonSaveTarget
{
    private ComparisonSaveTarget() { }

    public sealed record Original : ComparisonSaveTarget;

    /// <summary>A file the person named. Without <see cref="ReplacesExisting"/>, a file that has the name is left intact.</summary>
    public sealed record NewFile(string Path) : ComparisonSaveTarget
    {
        /// <summary>The person confirmed that the save replaces a file that has the name, whatever it holds now.
        /// The new text takes the name in one rename, so a failed save leaves that file whole.</summary>
        public bool ReplacesExisting { get; init; }
    }
}

public abstract record ComparisonSave
{
    private ComparisonSave() { }

    public sealed record Saved(ComparisonText Document, string? BackupCleanupPath = null) : ComparisonSave;
    public sealed record InvalidText(ComparisonEncoding.Failed Reason) : ComparisonSave;
    public sealed record SourceChanged(string Path) : ComparisonSave;
    public sealed record SourceUnverifiable(string Path) : ComparisonSave;
    public sealed record DestinationExists(string Path) : ComparisonSave;
    public sealed record Failed(string Path, Exception Error) : ComparisonSave;
    public sealed record Withheld : ComparisonSave;
    /// <summary>Replacement could not be verified. The paths identify where to look for recovery copies.</summary>
    public sealed record RecoveryRequired(string Path, string BackupPath, string? StagingPath, Exception? Error) : ComparisonSave;
    public sealed record Cancelled : ComparisonSave;

    public string? StagingCleanupPath { get; init; }
}

public sealed partial class ComparisonText
{
    private const int FileExists = 80;
    private const int AlreadyExists = 183;
    private const int OriginalRenamed = 1177;

    internal ComparisonText ApplySave(ComparisonText revision, ComparisonSave? outcome)
    {
        if (outcome is not ComparisonSave.Saved saved || !ReferenceEquals(_origin, revision._origin))
            return this;
        return ReferenceEquals(this, revision) ? saved.Document : new(saved.Document._origin, Text, Lines);
    }

    /// <summary>Replaces the source if its identity and bytes still match the original revision.</summary>
    [SupportedOSPlatform("windows")]
    public Task<ComparisonSave> SaveAsync(CancellationToken cancellationToken = default) =>
        Task.Run(() => Save(new ComparisonSaveTarget.Original(), cancellationToken));

    /// <summary>Saves to a new file. A file that has the name is left intact.</summary>
    [SupportedOSPlatform("windows")]
    public Task<ComparisonSave> SaveAsAsync(string destination, CancellationToken cancellationToken = default) =>
        Task.Run(() => Save(new ComparisonSaveTarget.NewFile(destination), cancellationToken));

    [SupportedOSPlatform("windows")]
    private ComparisonSave Save(ComparisonSaveTarget target, CancellationToken token)
    {
        try
        {
            return Encode(token) switch
            {
                ComparisonEncoding.Encoded encoded => SaveEncoded(target, encoded, token),
                ComparisonEncoding.Failed failure => new ComparisonSave.InvalidText(failure),
                _ => throw new InvalidOperationException(),
            };
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return new ComparisonSave.Cancelled();
        }
    }

    [SupportedOSPlatform("windows")]
    internal ComparisonSave SaveEncoded(ComparisonSaveTarget target, ComparisonEncoding.Encoded encoded, CancellationToken token)
    {
        var replace = target is ComparisonSaveTarget.Original;
        var destination = target is ComparisonSaveTarget.NewFile file ? file.Path : Path;
        string? staging = null;
        EntryIdentity? stagingIdentity = null;
        EntryHandle? output = null;
        string? cleanup = null;
        ComparisonSave outcome;
        try
        {
            token.ThrowIfCancellationRequested();
            var origin = (Origin.Editable)_origin;
            var expected = replace ? origin.Version : null;
            if (replace && expected is null)
                return new ComparisonSave.SourceUnverifiable(destination);

            if (!System.IO.Path.IsPathFullyQualified(destination))
                throw new ArgumentException("A comparison save requires an absolute path.", nameof(destination));
            var path = System.IO.Path.GetFullPath(destination);
            var native = WindowsPath.Extend(path);
            if (native is null || System.IO.Path.GetDirectoryName(native) is not { } parent ||
                !WindowsPath.IsLeaf(System.IO.Path.GetFileName(path)))
                throw new ArgumentException("A comparison save requires a file path.", nameof(destination));

            using var folder = Open(EntryHandle.OpenParent(parent, EntryAccess.Traverse));
            var stageName = $".syco-save-{Guid.NewGuid():N}.tmp";
            var stage = System.IO.Path.Join(parent, stageName);
            output = Open(folder.CreateChildFile(stageName));
            staging = stage;
            output.WriteAt(encoded.Bytes.Span, 0);
            token.ThrowIfCancellationRequested();
            var flush = output.FlushToDisk();
            if (flush != 0)
                throw StorageError(flush);
            stagingIdentity = output.ReadIdentity(out var id) == 0 ? id : null;
            var version = stagingIdentity is { } identity ? Version.Capture(identity, encoded.Bytes.Span) : null;

            var split = Split(encoded.Text, token);
            var form = origin.Form with { LineEnding = split.LineEnding, HasFinalLineEnding = split.HasFinalLineEnding };
            var saved = new ComparisonText(new Origin.Editable(path, encoded.Text, form, version)
            {
                SavedDraft = string.Equals(Text, encoded.Text, StringComparison.Ordinal) ? null : Text,
            }, encoded.Text, split.Lines);
            token.ThrowIfCancellationRequested();
            if (expected is null)
                outcome = PublishNew(folder, output, saved, target is ComparisonSaveTarget.NewFile { ReplacesExisting: true });
            else if (version is null)
                outcome = new ComparisonSave.Failed(saved.Path, new IOException("The staged comparison file could not be identified."));
            else
            {
                output.Dispose();
                output = null;
                outcome = ReplaceOriginal(new(native, stage, saved, version), folder, expected, token);
            }
            if (outcome is ComparisonSave.Saved or ComparisonSave.RecoveryRequired)
                staging = null;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            outcome = new ComparisonSave.Cancelled();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            outcome = new ComparisonSave.Failed(destination, error);
        }
        finally
        {
            if (staging is not null && !(output is { } owned ? owned.SetClassicDisposition() == 0 : TryDelete(staging, stagingIdentity)))
                cleanup = staging;
            output?.Dispose();
        }
        return cleanup is null ? outcome : outcome with { StagingCleanupPath = cleanup };
    }

    [SupportedOSPlatform("windows")]
    private static ComparisonSave PublishNew(EntryHandle folder, EntryHandle staged, ComparisonText saved, bool replace)
    {
        // Compare itself can hold the file it replaces open, as when Save As picks the side's own file.
        var error = staged.Rename(folder, System.IO.Path.GetFileName(saved.Path), replace, replaceOpenFile: replace);
        return error switch
        {
            0 => new ComparisonSave.Saved(saved),
            FileExists or AlreadyExists => new ComparisonSave.DestinationExists(saved.Path),
            _ => new ComparisonSave.Failed(saved.Path, StorageError(error)),
        };
    }

    [SupportedOSPlatform("windows")]
    private static ComparisonSave ReplaceOriginal(StagedWrite write, EntryHandle parent, Version expected, CancellationToken token)
    {
        var (destination, stage, saved, version) = write;
        var ignoreCase = !parent.IsCaseSensitiveDirectory();
        var name = System.IO.Path.GetFileName(destination);
        using var original = OpenForRead(parent, name, ignoreCase);
        if (original is null)
            return new ComparisonSave.SourceChanged(saved.Path);
        if (original.ReadAttributes(out var attributes) != 0 ||
            (attributes & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0 || original.ReadIdentity(out var actual) != 0)
            return new ComparisonSave.SourceUnverifiable(saved.Path);
        if (actual != expected.Identity || !Matches(original, expected, token))
            return new ComparisonSave.SourceChanged(saved.Path);

        token.ThrowIfCancellationRequested();
        using var named = OpenForRead(parent, name, ignoreCase);
        if (named is null || named.ReadIdentity(out var current) != 0 || current != actual)
            return new ComparisonSave.SourceChanged(saved.Path);

        // Delete sharing lets Windows replace the name while the verified file is still held against writers.
        var backup = System.IO.Path.Join(System.IO.Path.GetDirectoryName(stage), $".syco-save-{Guid.NewGuid():N}.original");
        token.ThrowIfCancellationRequested();
        try
        {
            File.Replace(stage, destination, backup);
        }
        catch (IOException error) when (WindowsError(error) == OriginalRenamed)
        {
            return new ComparisonSave.RecoveryRequired(saved.Path, backup, stage, error);
        }

        try
        {
            using var installed = OpenForRead(parent, name, ignoreCase, FileShare.Read);
            using var replaced = OpenForRead(parent, System.IO.Path.GetFileName(backup), ignoreCase);
            if (installed is null || installed.ReadIdentity(out var published) != 0 || published != version.Identity ||
                !Matches(installed, version, CancellationToken.None) || replaced is null ||
                replaced.ReadIdentity(out var displaced) != 0 || displaced != actual)
                return new ComparisonSave.RecoveryRequired(saved.Path, backup, StagingPath: null, Error: null);
            return new ComparisonSave.Saved(saved, TryDelete(backup, actual) ? null : backup);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return new ComparisonSave.RecoveryRequired(saved.Path, backup, StagingPath: null, error);
        }
    }

    [SupportedOSPlatform("windows")]
    private static bool Matches(EntryHandle entry, Version expected, CancellationToken token)
    {
        var bytes = ArrayPool<byte>.Shared.Rent(expected.Length + 1);
        try
        {
            var read = 0;
            while (read <= expected.Length)
            {
                token.ThrowIfCancellationRequested();
                var count = entry.ReadAt(bytes.AsSpan(read, expected.Length + 1 - read), read);
                if (count == 0)
                    break;
                read += count;
            }
            return read == expected.Length && SHA256.HashData(bytes.AsSpan(0, read)).AsSpan().SequenceEqual(expected.Digest);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(bytes);
        }
    }

    [SupportedOSPlatform("windows")]
    private static EntryHandle? OpenForRead(EntryHandle parent, string name, bool ignoreCase,
        FileShare share = FileShare.Read | FileShare.Delete) =>
        parent.OpenChild(name, EntryAccess.List, new(Share: share, IgnoreCase: ignoreCase)) switch
        {
            EntryOpen.Opened opened => opened.Entry,
            EntryOpen.Failed { WindowsError: 2 or 3 } => null,
            EntryOpen.Failed failed => throw StorageError(failed.WindowsError),
            _ => throw new InvalidOperationException(),
        };

    [SupportedOSPlatform("windows")]
    private static bool TryDelete(string path, EntryIdentity? identity)
    {
        if (identity is null)
            return false;
        if (EntryHandle.OpenParent(System.IO.Path.GetDirectoryName(path)!) is not EntryOpen.Opened opened)
            return false;
        using var parent = opened.Entry;
        var candidate = parent.OpenChild(System.IO.Path.GetFileName(path), EntryAccess.Delete);
        if (candidate is not EntryOpen.Opened existing)
            return candidate is EntryOpen.Failed { WindowsError: 2 or 3 };
        using var entry = existing.Entry;
        return entry.ReadIdentity(out var actual) == 0 && actual == identity && entry.SetPosixDisposition() == 0;
    }

    private static EntryHandle Open(EntryOpen result) => result is EntryOpen.Opened opened ? opened.Entry
        : throw StorageError(((EntryOpen.Failed)result).WindowsError);

    private static IOException StorageError(int code)
    {
        var error = new Win32Exception(code);
        return new IOException(error.Message, error);
    }

    private static int WindowsError(IOException error) => error.HResult & 0xffff;

    private sealed record StagedWrite(string Destination, string Staging, ComparisonText Document, Version Version);
}
