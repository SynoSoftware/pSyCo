using System.ComponentModel;
using Syno.Files;
using Syno.SyCo.Models;

namespace Syno.SyCo.ViewModels;

/// <summary>Why a row of the Multi-Rename list differs from a plain new name, which its Status cell words.</summary>
internal abstract record RenameNote
{
    internal sealed record None : RenameNote;
    internal sealed record Unchanged : RenameNote;
    internal sealed record Typed : RenameNote;
    internal sealed record TypedInUse : RenameNote;
    /// <summary>The rule cannot name the entry, so it keeps the name of the step before.</summary>
    internal sealed record KeptStep(RenameNameError Error) : RenameNote;
    internal sealed record Numbered(string RequestedPath) : RenameNote;
    internal sealed record Invalid(RenameNameError Error) : RenameNote;
    internal sealed record Failed(EntryEditOutcome Outcome) : RenameNote;
    internal sealed record NotStarted : RenameNote;
    internal sealed record Duplicate : RenameNote;
}

/// <summary>One captured entry of the Multi-Rename list, for as long as it stays in the list. Its new name changes in place.</summary>
public sealed class RenameItem : INotifyPropertyChanged
{
    private static readonly PropertyChangedEventArgs NewNameChanged = new(nameof(NewName));
    private static readonly PropertyChangedEventArgs StateChanged = new(nameof(State));
    private static readonly PropertyChangedEventArgs StateTextChanged = new(nameof(StateText));
    private static readonly PropertyChangedEventArgs SizeTextChanged = new(nameof(SizeText));

    private RenameNote _note = new RenameNote.None();

    internal RenameItem(RenameRow row, int position)
    {
        Row = row;
        Position = position;
        NewName = row.Entry.Name;
    }

    internal RenameRow Row { get; }

    /// <summary>The entry's place in the capture, which is the list's order while no column sorts it.</summary>
    internal int Position { get; }

    public string OldName => Row.Entry.Name;
    public string Extension => Row.Entry.IsDirectory ? string.Empty : Path.GetExtension(OldName).TrimStart('.');
    public string SizeText => Row.Entry.Size is long bytes ? ListFormats.Size((ulong)bytes)
        : Row.Entry.IsDirectory ? Strings.Get("rename", "folder") : string.Empty;
    public string ModifiedText => Row.Entry.Modified is { } modified ? ListFormats.Date(modified) : string.Empty;
    public string Location => Row.Parent;

    /// <summary>The name the entry has after Rename: the new name, or its old name when it keeps it.</summary>
    public string NewName { get; private set; }

    public RenameItemState State { get; private set; }

    /// <summary>Why the row differs from a plain new name, such as "Numbered" or the reason it keeps its name.</summary>
    public string StateText => _note switch
    {
        RenameNote.Unchanged => Strings.Get("rename", "state_unchanged"),
        RenameNote.Typed => Strings.Get("rename", "state_typed"),
        RenameNote.TypedInUse => Strings.Get("rename", "state_typed_in_use"),
        RenameNote.KeptStep { Error: var error } => Strings.Format("rename", "state_kept_step", Describe(error)),
        RenameNote.Numbered { RequestedPath: var requested } => Strings.Format("rename", "state_numbered", requested),
        RenameNote.Invalid { Error: var error } => Describe(error),
        RenameNote.Failed { Outcome: var outcome } => Strings.Format("rename", "state_failed", OperationText.Reason(outcome)),
        RenameNote.NotStarted => Strings.Get("rename", "state_not_started"),
        RenameNote.Duplicate => Strings.Get("rename", "state_duplicate"),
        _ => string.Empty
    };

    public event PropertyChangedEventHandler? PropertyChanged;

    // A list row's accessible name is its item's text, so a screen reader reads the name.
    public override string ToString() => OldName;

    internal void Show(string newName, RenameItemState state, RenameNote note)
    {
        if (newName != NewName)
        {
            NewName = newName;
            PropertyChanged?.Invoke(this, NewNameChanged);
        }
        if (state != State)
        {
            State = state;
            PropertyChanged?.Invoke(this, StateChanged);
        }
        if (note != _note)
        {
            _note = note;
            PropertyChanged?.Invoke(this, StateTextChanged);
        }
    }

    /// <summary>Announces the row's words again after a change of language.</summary>
    internal void RefreshText()
    {
        PropertyChanged?.Invoke(this, StateTextChanged);
        if (Row.Entry.Size is null && Row.Entry.IsDirectory)
            PropertyChanged?.Invoke(this, SizeTextChanged);
    }

    private static string Describe(RenameNameError error) => error switch
    {
        RenameNameError.MissingModified => Strings.Get("rename", "error_missing_modified"),
        RenameNameError.MissingTaken => Strings.Get("rename", "error_missing_taken"),
        RenameNameError.MissingClipboard => Strings.Get("rename", "error_missing_clipboard"),
        RenameNameError.DateOutOfRange => Strings.Get("rename", "error_date_out_of_range"),
        RenameNameError.SearchTimedOut => Strings.Get("rename", "error_search_timed_out"),
        RenameNameError.NumberingUnavailable => Strings.Get("rename", "error_numbering_unavailable"),
        _ => Strings.Get("rename", "error_invalid_path")
    };
}
