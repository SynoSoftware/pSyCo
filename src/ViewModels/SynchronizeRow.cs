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
    private static readonly PropertyChangedEventArgs ActionDetailChanged = new(nameof(ActionDetail));
    private static readonly PropertyChangedEventArgs SourceSizeChanged = new(nameof(SourceSize));
    private static readonly PropertyChangedEventArgs DestinationSizeChanged = new(nameof(DestinationSize));
    private bool _mirror;

    internal SynchronizeRow(TreeEntry entry, bool mirror)
    {
        Entry = entry;
        _mirror = mirror;
    }

    internal TreeEntry Entry { get; }

    public string Action => Entry.Difference switch
    {
        TreeDifference.SourceOnly => Strings.Get("synchronize", "action_copy"),
        TreeDifference.Changed => Strings.Get("synchronize", "action_replace"),
        TreeDifference.Same => Strings.Get("synchronize", "action_same"),
        TreeDifference.DestinationOnly => _mirror ? Strings.Get("synchronize", "action_delete") : Strings.Get("synchronize", "action_keep"),
        TreeDifference.KindConflict => Strings.Get("synchronize", "action_conflict"),
        _ => Entry.Failure is EntryEditOutcome.UnsupportedEntry
            ? Strings.Get("synchronize", "action_skip") : Strings.Get("synchronize", "action_unreadable")
    };

    /// <summary>Why the row is a conflict or was not compared; null for the other rows.</summary>
    /// <remarks>The reason Windows gives is its own text, which follows the translated sentence.</remarks>
    public string? ActionDetail => Entry.Difference switch
    {
        TreeDifference.Changed => Entry.Failure switch
        {
            null => null,
            EntryEditOutcome.Refused { WindowsError: var error } =>
                Strings.Format("synchronize", "detail_content_refused", new Win32Exception(error).Message),
            _ => Strings.Get("synchronize", "detail_content_failed")
        },
        TreeDifference.KindConflict => Strings.Get("synchronize", "detail_kind_conflict"),
        TreeDifference.NotCompared => Entry.Failure switch
        {
            EntryEditOutcome.UnsupportedEntry => Strings.Get("synchronize", "detail_unsupported"),
            EntryEditOutcome.Refused { WindowsError: 5 } => Strings.Get("synchronize", "detail_access_denied"),
            EntryEditOutcome.Refused { WindowsError: var error } =>
                Strings.Format("synchronize", "detail_unreadable", new Win32Exception(error).Message),
            EntryEditOutcome.NameInUse => Strings.Get("synchronize", "detail_name_in_use"),
            _ => Strings.Get("synchronize", "detail_changed")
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
    public override string ToString() => ActionDetail is { } detail
        ? Strings.Format("synchronize", "row_name_detail", Action, Path, detail)
        : Strings.Format("synchronize", "row_name", Action, Path);

    internal void SetMirror(bool mirror)
    {
        if (mirror == _mirror)
            return;
        _mirror = mirror;
        if (Entry.Difference == TreeDifference.DestinationOnly)
            PropertyChanged?.Invoke(this, ActionChanged);
    }

    /// <summary>Announces the row's words again after a change of language.</summary>
    internal void RefreshText()
    {
        PropertyChanged?.Invoke(this, ActionChanged);
        PropertyChanged?.Invoke(this, ActionDetailChanged);
        if (Entry.IsFolder)
        {
            PropertyChanged?.Invoke(this, SourceSizeChanged);
            PropertyChanged?.Invoke(this, DestinationSizeChanged);
        }
    }

    // A folder that one side alone has shows the bytes of its files.
    private string SizeText(TreeSide? side) => side switch
    {
        null => string.Empty,
        { Size: { } bytes } => ListFormats.Size(bytes),
        _ when Entry.IsFolder => Strings.Get("synchronize", "folder"),
        _ => string.Empty
    };

    private static string ModifiedText(TreeSide? side) =>
        side?.Modified is { } modified ? ListFormats.Date(modified) : string.Empty;
}
