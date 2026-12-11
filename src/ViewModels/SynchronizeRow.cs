using System.ComponentModel;

namespace Syno.SyCo.ViewModels;

/// <summary>One side's facts about a compared entry.</summary>
internal readonly record struct SynchronizeSide(ulong? Size, DateTimeOffset? Modified);

/// <summary>An entry of a comparison, named by its path relative to both roots. A side is null
/// where that root has no entry of this name.</summary>
internal sealed record SynchronizeEntry(string Path, bool IsFolder, SynchronizeDifference Difference,
    SynchronizeSide? Source, SynchronizeSide? Destination);

/// <summary>
/// One line of Synchronize folders' list. Only an entry that exists in the destination alone
/// changes after it is listed: Mirror decides whether the synchronization keeps or deletes it.
/// </summary>
public sealed class SynchronizeRow : INotifyPropertyChanged
{
    private static readonly PropertyChangedEventArgs ActionChanged = new(nameof(Action));
    private bool _mirror;

    internal SynchronizeRow(SynchronizeEntry entry, bool mirror)
    {
        Entry = entry;
        _mirror = mirror;
    }

    internal SynchronizeEntry Entry { get; }

    public string Action => Entry.Difference switch
    {
        SynchronizeDifference.SourceOnly => "Copy",
        SynchronizeDifference.Changed => "Replace",
        SynchronizeDifference.Same => "Same",
        SynchronizeDifference.DestinationOnly => _mirror ? "Delete" : "Keep",
        _ => "Conflict"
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

    // A list row's accessible name is its item's text, so a screen reader reads the action and the path.
    public override string ToString() => $"{Action} {Path}";

    internal void SetMirror(bool mirror)
    {
        if (mirror == _mirror)
            return;
        _mirror = mirror;
        if (Entry.Difference == SynchronizeDifference.DestinationOnly)
            PropertyChanged?.Invoke(this, ActionChanged);
    }

    private string SizeText(SynchronizeSide? side) => side switch
    {
        null => string.Empty,
        _ when Entry.IsFolder => "Folder",
        { Size: { } bytes } => bytes.ToString("N0"),
        _ => string.Empty
    };

    private static string ModifiedText(SynchronizeSide? side) =>
        side?.Modified is { } modified ? modified.ToLocalTime().ToString("g") : string.Empty;
}
