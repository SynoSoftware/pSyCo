using System.Collections.Immutable;
using Syno.Index;
using Syno.SyCo.Models;

namespace Syno.SyCo.ViewModels;

/// <summary>One warning about writing, worded in the window's language when it is read.</summary>
internal sealed class WriteWarning(WriteEvent cause)
{
    internal WriteEvent Cause { get; } = cause;

    /// <summary>What the warning is about. Two causes about the same file, folder, program or drive have the same subject.</summary>
    internal string Subject => Cause switch
    {
        WriteEvent.FileWrites file => EntryKey(file.Path),
        WriteEvent.FileBytes file => EntryKey(file.Path),
        WriteEvent.FolderBytes folder => EntryKey(folder.Path),
        WriteEvent.CopiedIntoItself folder => EntryKey(folder.Path),
        WriteEvent.ProgramBytes program => "program|" + program.Path,
        WriteEvent.DriveWeek drive => DrivePrefix + drive.Model + "|" + string.Join("|", drive.Mounts),
        _ => throw new InvalidOperationException("An unknown cause of a warning.")
    };

    /// <summary>The subjects that need no warning of their own after this one: a file's warning also covers its folder.</summary>
    internal ImmutableArray<string> Covers => Cause is WriteEvent.FileWrites or WriteEvent.FileBytes && EntryPath is { } path &&
        Path.GetDirectoryName(path) is { } folder ? [Subject, EntryKey(folder)] : [Subject];

    internal static bool IsDrive(string subject) => subject.StartsWith(DrivePrefix, StringComparison.Ordinal);

    internal string Title => Cause switch
    {
        WriteEvent.FileWrites => Strings.Get("warnings", "file_writes_title"),
        WriteEvent.FileBytes => Strings.Get("warnings", "file_bytes_title"),
        WriteEvent.FolderBytes => Strings.Get("warnings", "folder_bytes_title"),
        WriteEvent.CopiedIntoItself => Strings.Get("warnings", "copied_title"),
        WriteEvent.ProgramBytes => Strings.Get("warnings", "program_title"),
        WriteEvent.DriveWeek drive => Strings.Format("warnings", "drive_title", NameOf(drive)),
        _ => throw new InvalidOperationException("An unknown cause of a warning.")
    };

    internal string Message => Cause switch
    {
        WriteEvent.FileWrites file => Strings.FormatCount("warnings", "file_writes", (long)file.Count, FileName(file.Path),
            file.IsAtLeast ? "≥" : string.Empty),
        WriteEvent.FileBytes file => Written(FileName(file.Path), file.Bytes, file.IsAtLeast),
        WriteEvent.FolderBytes folder => Written(FolderName(folder.Path), folder.Bytes, folder.IsAtLeast),
        WriteEvent.CopiedIntoItself folder => Strings.FormatCount("warnings", "copied", folder.Copies, FolderName(folder.Path)),
        WriteEvent.ProgramBytes program => Written(NameOf(program.Path), program.Bytes, isAtLeast: false),
        WriteEvent.DriveWeek drive => Strings.FormatCount("warnings", "drive_week",
            Math.Max(1, (long)Math.Ceiling(drive.Counted.TotalDays)), ByteSize.Format(drive.Bytes), drive.NormalWeeks),
        _ => throw new InvalidOperationException("An unknown cause of a warning.")
    };

    /// <summary>The full path of what the message names; null when it has none.</summary>
    internal string? EntryPath => Cause switch
    {
        WriteEvent.FileWrites file => file.Path,
        WriteEvent.FileBytes file => file.Path,
        WriteEvent.FolderBytes folder => folder.Path,
        WriteEvent.CopiedIntoItself folder => folder.Path,
        // The service gives only the program's file name when it may not tell this user where the program is.
        WriteEvent.ProgramBytes program when Path.IsPathFullyQualified(program.Path) => program.Path,
        _ => null
    };

    /// <summary>What Show does; null when there is nothing left to show.</summary>
    internal StartAction? Action => Cause switch
    {
        WriteEvent.DriveWeek { Mounts.Count: > 0 } drive => new StartAction.Search(
            string.Join(" | ", drive.Mounts.Select(static mount => $"startwith:\"{mount}\"")),
            SortKey: SearchSortKey.Written, Descending: true),
        // A drive's root lies in no folder that could show it.
        _ when EntryPath is { } path => Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(path)) is null
            ? (StartAction)new StartAction.Open(path) : new StartAction.Reveal(Path.TrimEndingDirectorySeparator(path)),
        _ => null
    };

    internal string ActionTip => Cause switch
    {
        WriteEvent.DriveWeek drive => Strings.Format("warnings", "show_drive_tip", NameOf(drive)),
        WriteEvent.ProgramBytes => Strings.Get("warnings", "show_program_tip"),
        WriteEvent.FileWrites or WriteEvent.FileBytes => Strings.Get("warnings", "show_file_tip"),
        _ => Strings.Get("warnings", "show_folder_tip")
    };

    private const string DrivePrefix = "drive|";

    // Every deleted file has the same subject, because the service names none of them.
    private static string EntryKey(string? path) => "entry|" + Path.TrimEndingDirectorySeparator(path ?? string.Empty);

    private static string Written(string name, ulong bytes, bool isAtLeast) =>
        Strings.Format("warnings", "written", name, (isAtLeast ? "≥" : string.Empty) + ByteSize.Format(bytes));

    private static string FileName(string? path) => path is null ? Strings.Get("warnings", "deleted_file") : NameOf(path);
    private static string FolderName(string? path) => path is null ? Strings.Get("warnings", "deleted_folder") : NameOf(path);

    private static string NameOf(string path) => Path.GetFileName(path) is { Length: > 0 } name ? name : path;

    private static string NameOf(WriteEvent.DriveWeek drive) => DriveHealthRow.LettersOf(drive.Mounts) switch
    {
        [var first, var second] => Strings.Format("warnings", "two_drives", first, second),
        [] => drive.Model ?? Strings.Get("warnings", "unnamed_drive"),
        var letters => string.Join(", ", letters)
    };
}
