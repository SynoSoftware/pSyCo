using System.ComponentModel;
using Syno.Files;
using Syno.SyCo.Models;

namespace Syno.SyCo.ViewModels;

/// <summary>One captured entry of the Multi-Rename list, for as long as it stays in the list. Its new name changes in place.</summary>
public sealed class RenameItem : INotifyPropertyChanged
{
    private static readonly PropertyChangedEventArgs NewNameChanged = new(nameof(NewName));
    private static readonly PropertyChangedEventArgs StateChanged = new(nameof(State));
    private static readonly PropertyChangedEventArgs StateTextChanged = new(nameof(StateText));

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
    public string SizeText => Row.Entry.Size is long bytes ? ListFormats.Size((ulong)bytes) : Row.Entry.IsDirectory ? "Folder" : string.Empty;
    public string ModifiedText => Row.Entry.Modified is { } modified ? ListFormats.Date(modified) : string.Empty;
    public string Location => Row.Parent;

    /// <summary>The name the entry has after Rename: the new name, or its old name when it keeps it.</summary>
    public string NewName { get; private set; }

    public RenameItemState State { get; private set; }

    /// <summary>Why the row differs from a plain new name, such as "Numbered" or the reason it keeps its name.</summary>
    public string StateText { get; private set; } = string.Empty;

    public event PropertyChangedEventHandler? PropertyChanged;

    // A list row's accessible name is its item's text, so a screen reader reads the name.
    public override string ToString() => OldName;

    internal void Show(string newName, RenameItemState state, string stateText)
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
        if (stateText != StateText)
        {
            StateText = stateText;
            PropertyChanged?.Invoke(this, StateTextChanged);
        }
    }
}
