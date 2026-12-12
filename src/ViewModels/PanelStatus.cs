using Syno.Files;
using Syno.SyCo.Models;
using Syno.SyCo.Services.Desktop;

namespace Syno.SyCo.ViewModels;

/// <summary>What a panel's status line says, kept as facts; <see cref="Text"/> words them in the current language.</summary>
internal abstract record PanelStatus
{
    private PanelStatus() { }

    internal abstract string Text { get; }

    /// <summary>What Windows answered when it opened an entry; null when it opened, or the person cancelled.</summary>
    internal static PanelStatus? FromShell(int error, string name) =>
        ShellOpen.Describe(error, name) is null ? null : new Shell(error, name);

    internal sealed record Shell(int Error, string Name) : PanelStatus
    {
        internal override string Text => ShellOpen.Describe(Error, Name) ?? string.Empty;
    }

    internal sealed record Unpacking(string Name) : PanelStatus
    {
        internal override string Text => Strings.Format("panel", "unpacking", Name);
    }

    internal sealed record DamagedInArchive(string Name) : PanelStatus
    {
        internal override string Text => Strings.Format("panel", "damaged_in_archive", Name);
    }

    /// <param name="Detail">Windows' message; null when the archive gave no copy.</param>
    internal sealed record NotUnpacked(string Name, string? Detail) : PanelStatus
    {
        internal override string Text => Detail is null
            ? Strings.Format("panel", "not_unpacked", Name)
            : Strings.Format("panel", "unpack_failed", Name, Detail);
    }

    internal sealed record MarksHidden(int Count) : PanelStatus
    {
        internal override string Text => Count == 1
            ? Strings.Get("panel", "mark_hidden")
            : Strings.Format("panel", "marks_hidden", Count);
    }

    internal sealed record Duplicates(DuplicateSelection Selection) : PanelStatus
    {
        internal override string Text => Selection.Describe();
    }

    internal sealed record NoEarlierSelection : PanelStatus
    {
        internal override string Text => Strings.Get("panel", "no_earlier_selection");
    }

    internal sealed record PartlyRestored(int Marked, int Total) : PanelStatus
    {
        internal override string Text => Strings.FormatCount("panel", "restored", Total - Marked, Marked, Total);
    }

    /// <summary>Calculate folder sizes found no folder to measure.</summary>
    internal sealed record NoSizes : PanelStatus
    {
        internal override string Text => Strings.Get("panel", "sizes_none");
    }

    /// <summary>Some folder sizes are partial; <paramref name="SomeUnavailable"/> when others could not be read at all.</summary>
    internal sealed record SizesPartial(bool SomeUnavailable) : PanelStatus
    {
        internal override string Text => SomeUnavailable
            ? Strings.Get("panel", "sizes_partial_unavailable") : Strings.Get("panel", "sizes_partial");
    }

    internal sealed record SizesUnavailable : PanelStatus
    {
        internal override string Text => Strings.Get("panel", "sizes_unavailable");
    }

    internal sealed record SizesStopped : PanelStatus
    {
        internal override string Text => Strings.Get("panel", "sizes_stopped");
    }

    /// <summary>Why New folder, New file or Rename did not apply.</summary>
    internal sealed record EditRefused(EntryNameAction Action, EntryEditOutcome Outcome) : PanelStatus
    {
        internal override string Text => Outcome switch
        {
            EntryEditOutcome.NameInUse collision =>
                Strings.Format("panel", "name_in_use", System.IO.Path.GetFileName(collision.Path)),
            EntryEditOutcome.InvalidName => Strings.Get("panel", "invalid_name"),
            EntryEditOutcome.SourceChanged changed =>
                Strings.Format("panel", "source_changed", System.IO.Path.GetFileName(changed.Path)),
            EntryEditOutcome.UnresolvedPath => Strings.Get("panel", "unverified"),
            EntryEditOutcome.InvalidParent or EntryEditOutcome.Refused { WindowsError: 3 } =>
                Strings.Get("panel", "destination_unavailable"),
            EntryEditOutcome.Refused { WindowsError: 5 } => Strings.Get("panel", "access_denied"),
            EntryEditOutcome.Refused failure => Strings.Format("panel", "edit_failed", Action switch
            {
                EntryNameAction.Rename => Strings.Caption(CommandId.Rename),
                EntryNameAction.CreateFile => Strings.Caption(CommandId.NewFile),
                _ => Strings.Caption(CommandId.NewFolder),
            }, failure.WindowsError),
            _ => string.Empty,
        };
    }

    internal sealed record PasswordRefused(string Archive) : PanelStatus
    {
        internal override string Text => Strings.Format("panel", "password_refused", System.IO.Path.GetFileName(Archive));
    }

    internal sealed record NotArchive(string File) : PanelStatus
    {
        internal override string Text => Strings.Format("panel", "not_archive", System.IO.Path.GetFileName(File));
    }

    internal sealed record ArchiveUnavailable(ArchiveProblem Problem) : PanelStatus
    {
        internal override string Text => Problem switch
        {
            ArchiveProblem.MissingFolder missing => Strings.Format("panel", "archive_missing_folder",
                System.IO.Path.GetFileName(missing.Archive), missing.Folder),
            ArchiveProblem.Unreadable unreadable => Strings.Format("panel", "archive_unreadable",
                System.IO.Path.GetFileName(unreadable.Archive), unreadable.Detail),
            ArchiveProblem.NotArchive notArchive => Strings.Format("panel", "not_archive", System.IO.Path.GetFileName(notArchive.Archive)),
            ArchiveProblem.TooDeep deep => Strings.Format("panel", "archive_too_deep", System.IO.Path.GetFileName(deep.Archive), deep.Limit),
            ArchiveProblem.NoSpace space => Strings.Format("panel", "archive_no_space", System.IO.Path.GetFileName(space.Archive),
                ByteSize.Format(space.Needed), ByteSize.Format(space.Free)),
            _ => string.Empty,
        };
    }

    /// <summary>An archive inside another is being written to the view folder before it opens.</summary>
    internal sealed record OpeningInnerArchive(string Archive, long Bytes) : PanelStatus
    {
        internal override string Text => Strings.Format("panel", "opening_inner_archive", System.IO.Path.GetFileName(Archive),
            ByteSize.Format(Bytes));
    }

    internal sealed record NotOpened(string Path) : PanelStatus
    {
        internal override string Text => Strings.Format("panel", "open_failed", Path);
    }

    /// <summary>The folder's listing lacks entries Windows could not read.</summary>
    internal sealed record Incomplete : PanelStatus
    {
        internal override string Text => Strings.Get("panel", "incomplete");
    }

    /// <summary>The panel shows a folder inside an archive, which only View and Copy act on.</summary>
    /// <param name="Damage">The library's message about the damage; null for an archive that read whole.</param>
    /// <param name="Renamed">The stored names changed to be valid on Windows.</param>
    internal sealed record ReadOnlyArchive(string? Damage, int Renamed) : PanelStatus
    {
        internal override string Text => Damage is { } damage ? Strings.Format("panel", "archive_damaged", damage)
            : Renamed > 0 ? Strings.FormatCount("panel", "archive_renamed", Renamed)
            : Strings.Get("panel", "archive_read_only");
    }

    internal sealed record FolderUnavailable : PanelStatus
    {
        internal override string Text => Strings.Get("panel", "folder_unavailable");
    }

    /// <summary>The tab did not follow the other panel's folder change while both panels follow them.</summary>
    /// <param name="Name">The folder the other panel entered, for <see cref="FollowFailure.NoFolder"/>.</param>
    internal sealed record NotFollowed(FollowFailure Reason, string? Name) : PanelStatus
    {
        internal override string Text => Reason switch
        {
            FollowFailure.NoFolder => Strings.Format("panel", "not_followed_no_folder", Name),
            FollowFailure.NoParent => Strings.Get("panel", "not_followed_no_parent"),
            FollowFailure.Locked => Strings.Get("panel", "not_followed_locked"),
            _ => Strings.Get("panel", "not_followed_results"),
        };
    }
}
