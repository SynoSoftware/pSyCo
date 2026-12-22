using System.Collections.Immutable;
using Syno.Files;
using Syno.SyCo.Commands;

namespace Syno.SyCo.Models;

/// <summary>The person's settings. A setting that a saved file does not name has the default given here.</summary>
public sealed record Preferences
{
    public Theme Theme { get; init; } = Theme.System;

    /// <summary>The tag of the language the person chose, such as nl; null follows Windows (<see cref="Strings.Choose"/>).</summary>
    public string? Language { get; init; }

    /// <summary>The full path of the program that Edit (F4) opens a file in; empty runs the Edit command of the file's type.</summary>
    public string Editor { get; init; } = string.Empty;

    /// <summary>The full path of the program that View with external viewer (Alt+F3) opens a file in; empty for none.</summary>
    public string Viewer { get; init; } = string.Empty;

    /// <summary>The program that Compare by content starts; an empty program opens the Compare window.</summary>
    public ComparisonProgram Comparison { get; init; } = new();

    /// <summary>The choice the Copy and Move question first shows for files that already exist.</summary>
    public ExistingFiles ExistingFiles { get; init; } = ExistingFiles.UpdateChanged;

    /// <summary>
    /// The Copy and Move question first shows Verify on. The question still changes it for one operation, and an
    /// interrupted operation that continues keeps the choice it started with.
    /// </summary>
    public bool VerifyCopies { get; init; }

    public int TransfersPerDevice { get; init; } = 1;
    public int DeletesPerDevice { get; init; } = 1;

    /// <summary>The keys of each command whose keys differ from its default keys. An empty list removes every key.</summary>
    public ImmutableDictionary<CommandId, ImmutableArray<Shortcut>> Shortcuts { get; init; } =
        ImmutableDictionary<CommandId, ImmutableArray<Shortcut>>.Empty;

    /// <summary>Closing the window hides it and leaves pSyCo in the notification area; only Exit ends it.</summary>
    public bool KeepRunning { get; init; }

    /// <summary>The key that shows Commander from any program; null for none.</summary>
    public Shortcut? ShowCommanderShortcut { get; init; }

    /// <summary>The key that shows Search from any program; null for none.</summary>
    public Shortcut? ShowSearchShortcut { get; init; }

    public SizeFormat SizeFormat { get; init; } = SizeFormat.Bytes;
    public DateFormat DateFormat { get; init; } = DateFormat.ShortDateTime;

    /// <summary>The Commander page shows the function key bar; hidden, its keys still work.</summary>
    public bool ShowKeyBar { get; init; } = true;

    /// <summary>The Name column of the panels and of Search shows each entry's file icon before its name.</summary>
    public bool ShowIcons { get; init; } = true;

    /// <summary>
    /// pSyCo asks GitHub for a newer release at most once a day after it starts. Off by default, because a file
    /// manager that contacts a server unasked surprises the person.
    /// </summary>
    public bool CheckForUpdates { get; init; }

    /// <summary>Search searches once typing pauses; off, only Enter in the search box searches.</summary>
    public bool SearchAsYouType { get; init; } = true;

    /// <summary>An empty search box with no filter lists every indexed file and folder; off, it lists nothing.</summary>
    public bool ShowEverythingWhenEmpty { get; init; }

    /// <summary>The click that puts the caret in Search's box selects its text.</summary>
    public bool SelectQueryOnClick { get; init; }

    /// <summary>Switching to the window while Search shows selects the text of its box.</summary>
    public bool SelectQueryOnActivation { get; init; }

    /// <summary>When Search's row menu shows each item; an item the dictionary does not name shows.</summary>
    public ImmutableDictionary<SearchMenuItem, MenuItemVisibility> SearchMenu { get; init; } =
        ImmutableDictionary<SearchMenuItem, MenuItemVisibility>.Empty;

    /// <summary>Select by mask also selects the folders whose names match; off, it leaves folders as they are.</summary>
    public bool MaskSelectsFolders { get; init; } = true;

    /// <summary>When pSyCo warns about writing.</summary>
    public WarningLimits Warnings { get; init; } = new();

    // The facts below are not settings the page shows. They live in this file because it saves each change at
    // once; the view state is saved only at Exit, and a session that ends without Exit would lose them.

    /// <summary>When the last automatic check for updates ended; null before the first.</summary>
    public DateTimeOffset? LastUpdateCheck { get; init; }

    /// <summary>The "still running" notice showed when the window first hid to the notification area.</summary>
    public bool HasShownRunningNotice { get; init; }

    /// <summary>When a warning about writing last covered each subject, so a restart does not repeat it.</summary>
    public ImmutableDictionary<string, DateTimeOffset> WarnedWrites { get; init; } = NoWarnedWrites;

    internal static readonly ImmutableDictionary<string, DateTimeOffset> NoWarnedWrites =
        ImmutableDictionary.Create<string, DateTimeOffset>(StringComparer.OrdinalIgnoreCase);
}

/// <summary>
/// An external comparison program and its arguments, as the person typed them. In the arguments, %1 is the
/// left file and %2 the right one.
/// </summary>
public sealed record ComparisonProgram(string Program = "", string Arguments = "");
