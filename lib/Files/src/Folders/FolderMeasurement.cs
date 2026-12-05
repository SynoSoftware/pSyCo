using System.IO.Enumeration;

namespace Syno.Files;

public readonly record struct FolderTally(ulong Bytes, ulong Files, ulong Folders);

public sealed record FolderReadFailure(string Folder, Exception Error);

/// <summary>A complete tally, the tally of readable entries, or an unreadable root.</summary>
public abstract record FolderMeasurement
{
    private FolderMeasurement() { }

    public sealed record Complete(FolderTally Tally) : FolderMeasurement;
    public sealed record Partial(FolderTally Tally, FolderReadFailure FirstFailure) : FolderMeasurement;
    public sealed record Unavailable(FolderReadFailure Failure) : FolderMeasurement;

    internal static FolderMeasurement Read(string folder, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!Path.IsPathFullyQualified(folder))
            return new Unavailable(new(folder, new ArgumentException("Measuring a folder requires an absolute path.", nameof(folder))));

        try
        {
            var attributes = File.GetAttributes(folder);
            token.ThrowIfCancellationRequested();
            if ((attributes & FileAttributes.ReparsePoint) != 0)
                return new Unavailable(new(folder, new NotSupportedException("Measure the target folder directly instead of its link.")));

            return Walk(folder, token);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            token.ThrowIfCancellationRequested();
            return new Unavailable(new FolderReadFailure(folder, error));
        }
    }

    private static FolderMeasurement Walk(string folder, CancellationToken token)
    {
        var open = new Stack<Folder>();
        open.Push(Open(folder));
        FolderReadFailure? failure = null;
        var readRoot = false;
        ulong bytes = 0, files = 0, folders = 0;
        try
        {
            while (open.TryPeek(out var current))
            {
                token.ThrowIfCancellationRequested();
                bool hasEntry;
                try
                {
                    hasEntry = current.Entries.MoveNext();
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    failure ??= new(current.Path, error);
                    open.Pop().Entries.Dispose();
                    continue;
                }
                readRoot = true;
                if (!hasEntry)
                {
                    open.Pop().Entries.Dispose();
                    continue;
                }

                var entry = current.Entries.Current;
                checked
                {
                    if (entry.IsDirectory)
                        folders++;
                    else
                    {
                        bytes += entry.Bytes;
                        files++;
                    }
                }
                if (entry.Subfolder is not { } child)
                    continue;

                try
                {
                    token.ThrowIfCancellationRequested();
                    open.Push(Open(child));
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    failure ??= new(child, error);
                }
            }
        }
        finally
        {
            while (open.TryPop(out var current))
                current.Entries.Dispose();
        }

        token.ThrowIfCancellationRequested();
        var tally = new FolderTally(bytes, files, folders);
        if (failure is null)
            return new Complete(tally);
        return readRoot ? new Partial(tally, failure) : new Unavailable(failure);
    }

    // Depth-first enumeration keeps handles for the current branch instead of opening every sibling.
    private static Folder Open(string path) => new(path, new FileSystemEnumerable<Entry>(path,
        static (ref FileSystemEntry entry) => new Entry(
            entry.IsDirectory,
            entry.IsDirectory ? 0 : (ulong)entry.Length,
            entry.IsDirectory && (entry.Attributes & FileAttributes.ReparsePoint) == 0 ? entry.ToFullPath() : null),
        Folders.EntryOptions).GetEnumerator());

    private readonly record struct Folder(string Path, IEnumerator<Entry> Entries);
    private readonly record struct Entry(bool IsDirectory, ulong Bytes, string? Subfolder);
}
