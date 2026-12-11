using System.ComponentModel;
using Syno.Index;

namespace Syno.SyCo.ViewModels;

/// <summary>
/// One position of a search answer. The row exists before its entry is read, so the table can
/// scroll the whole answer while only the windows on screen are read.
/// </summary>
public sealed class ResultRow : INotifyPropertyChanged
{
    // An empty name tells a bound cell that every property changed.
    private static readonly PropertyChangedEventArgs Filled = new(string.Empty);

    internal ResultRow(int position) => Position = position;

    internal int Position { get; }
    internal SearchRow? Entry { get; private set; }

    public string Name => Entry switch
    {
        null => string.Empty,
        { Path: null } => "No longer exists",
        { Path: { } path } => Path.GetFileName(Path.TrimEndingDirectorySeparator(path)) is { Length: > 0 } name ? name : path
    };

    public string Folder => Entry?.Path is { } path ? Path.GetDirectoryName(path) ?? string.Empty : string.Empty;

    public string SizeText => Entry switch
    {
        null or { IsGone: true } => string.Empty,
        { Bytes: ulong bytes } => bytes.ToString("N0"),
        { IsDirectory: true } => "Folder",
        _ => string.Empty
    };

    public string ModifiedText => Entry is { IsGone: false, Modified: { } modified }
        ? modified.ToLocalTime().ToString("g") : string.Empty;

    // A list row's accessible name is its item's text, so a screen reader reads the name.
    public override string ToString() => Name;

    public event PropertyChangedEventHandler? PropertyChanged;

    internal void Fill(SearchRow entry)
    {
        if (Entry == entry)
            return;
        Entry = entry;
        PropertyChanged?.Invoke(this, Filled);
    }
}
