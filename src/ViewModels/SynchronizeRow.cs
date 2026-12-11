using System.ComponentModel;
using Syno.Files;
using Syno.SyCo.Models;

namespace Syno.SyCo.ViewModels;

/// <summary>
/// One line of Synchronize folders' list. Only an entry that exists in the destination alone
/// changes after it is listed: Mirror decides whether the synchronization keeps or deletes it.
/// </summary>
public sealed class SynchronizeRow : INotifyPropertyChanged
{
    private static readonly PropertyChangedEventArgs ActionChanged = new(nameof(Action));
    private bool _mirror;

    internal SynchronizeRow(TreeEntry entry, bool mirror)
    {
        Entry = entry;
        _mirror = mirror;
    }

    internal TreeEntry Entry { get; }

    public string Action => Entry.Difference switch
    {
        TreeDifference.SourceOnly => "Copy",
        TreeDifference.Changed => "Replace",
        TreeDifference.Same => "Same",
        TreeDifference.DestinationOnly => _mirror ? "Delete" : "Keep",
        TreeDifference.KindConflict => "Conflict",
        _ => Entry.Failure is EntryEditOutcome.UnsupportedEntry ? "Skip" : "Can't read"
    };

    /// <summary>Why the row is a conflict or was not compared; null for the other rows.</summary>
    public string? ActionDetail => Entry.Difference switch
    {
        TreeDifference.Changed => Entry.Failure switch
        {
            null => null,
            EntryEditOutcome.Refused { WindowsError: var error } =>
                $"Couldn't compare the contents, so it counts as different: {new Win32Exception(error).Message}",
            _ => "Couldn't compare the contents, so it counts as different: a read failed."
        },
        TreeDifference.KindConflict =>
            "A file on one side has the name of a folder on the other. Rename or remove one of them, then compare again.",
        TreeDifference.NotCompared => Entry.Failure switch
        {
            EntryEditOutcome.UnsupportedEntry => "Synchronize doesn't copy links and other special items.",
            EntryEditOutcome.Refused { WindowsError: 5 } => "Windows refused access, so its contents weren't compared.",
            EntryEditOutcome.Refused { WindowsError: var error } =>
                $"Windows couldn't read it: {new Win32Exception(error).Message}",
            EntryEditOutcome.NameInUse => "Another item in this folder has the same name in a different case.",
            _ => "It changed while it was compared. Compare again."
        },
        _ => null
    };

    public string Path => Entry.Path;
    public string SourceSize => SizeText(Entry.Source);
    public string SourceModified => ModifiedText(Entry.Source);
    public string DestinationSize => SizeText(Entry.Destination);
    public string DestinationModified => ModifiedText(Entry.Destination);

    // The table's sort keys read these plain values on a worker thread.
    internal ulong? SourceBytes => Entry.Source?.Size;
    internal DateTimeOffset? SourceDate => Entry.Source?.Modified;
    internal ulong? DestinationBytes => Entry.Destination?.Size;
    internal DateTimeOffset? DestinationDate => Entry.Destination?.Modified;

    public event PropertyChangedEventHandler? PropertyChanged;

    // A list row's accessible name is its item's text, so a screen reader reads the action, the path
    // and the reason that the Action cell's tooltip shows.
    public override string ToString() => ActionDetail is { } detail ? $"{Action} {Path}. {detail}" : $"{Action} {Path}";

    internal void SetMirror(bool mirror)
    {
        if (mirror == _mirror)
            return;
        _mirror = mirror;
        if (Entry.Difference == TreeDifference.DestinationOnly)
            PropertyChanged?.Invoke(this, ActionChanged);
    }

    // A folder that one side alone has shows the bytes of its files.
    private string SizeText(TreeSide? side) => side switch
    {
        null => string.Empty,
        { Size: { } bytes } => ListFormats.Size(bytes),
        _ when Entry.IsFolder => "Folder",
        _ => string.Empty
    };

    private static string ModifiedText(TreeSide? side) =>
        side?.Modified is { } modified ? ListFormats.Date(modified) : string.Empty;
}
