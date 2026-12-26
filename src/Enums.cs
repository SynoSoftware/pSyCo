namespace Syno.SyCo;

public enum Side
{
    Left,
    Right
}

/// <summary>
/// How a folder tab is locked, as Total Commander's tab menu offers it. A locked tab of either kind does not close.
/// The names are the values in the view-state and tab files.
/// </summary>
public enum TabLock
{
    None,

    /// <summary>The tab keeps its folder: a move to another folder opens that folder in a new tab.</summary>
    Locked,

    /// <summary>The tab moves to other folders, and returns to its locked folder when it shows again after another tab.</summary>
    FolderChangesAllowed
}

public enum PageId
{
    Commander,
    Search,
    Operations,
    Problems,
    MultiRename,
    Settings
}

/// <summary>Why a Copy, Move or Unpack did not do a file, in the order the Problems page lists the reasons.</summary>
public enum ProblemReason
{
    InUse,
    AccessDenied,
    Exists,
    Unreadable,
    TooLarge,
    NotFound,
    Other
}

/// <summary>What the person can do about a problem.</summary>
public enum ProblemAnswer
{
    Retry,
    KeepBoth,
    Replace,
    Skip
}

public enum CommandId
{
    Back,
    ShowCommander,
    ShowSearch,
    ShowOperations,
    ShowProblems,
    NewFolder,
    Rename,
    CalculateFolderSizes,
    CalculatePanelSizes,
    RefreshFolder,
    ToggleHiddenFiles,
    OpenTerminal,
    NameToCommandLine,
    PathToCommandLine,
    FolderToCommandLine,
    SwapPanels,
    MarkDifferences,
    Exit,
    FolderBack,
    FolderForward,
    ParentFolder,
    DriveRoot,
    LeftDrives,
    RightDrives,
    FolderHistory,
    Favorites,
    Delete,
    Copy,
    Move,
    EditPath,
    SelectAll,
    InvertSelection,
    SelectByMask,
    UnselectByMask,
    CutToClipboard,
    CopyToClipboard,
    PasteFromClipboard,
    CopyPaths,
    CopyNames,
    ShowProperties,
    ShowInExplorer,
    View,
    MultiRename,
    SynchronizeFolders,
    CompareByContent,
    QuickFilter,
    FindInPanel,
    ShowOnlyMarked,
    HideEqualEntries,
    FilterByMask,
    ShowOnlyPrograms,
    ShowAllEntries,
    SelectSameExtension,
    UnselectSameExtension,
    RestoreSelection,
    ClearSelection,
    SaveSelection,
    SaveSelectionToFile,
    LoadSelectionFromFile,
    LoadSelectionFromClipboard,
    SelectSameName,
    UnselectSameName,
    SelectSameNameAndExtension,
    UnselectSameNameAndExtension,
    SelectSameFolder,
    UnselectSameFolder,
    GoToNextSelected,
    GoToPreviousSelected,
    ShowInLeftPanel,
    ShowInRightPanel,
    NewTab,
    OpenInNewTab,
    NextTab,
    PreviousTab,
    CloseTab,
    CloseOtherTabs,
    Edit,
    ShowFolderProperties,
    OpenFolderInExplorer,
    CopyDetails,
    CopyNamesWithDetails,
    SaveListing,
    SearchSyntax,
    About,
    NewFile,
    ChangeAttributes,
    Unlock,
    CreateChecksums,
    VerifyChecksums,
    VerifyClipboardChecksum,
    SortByName,
    SortByExtension,
    SortByDate,
    SortBySize,
    ClearSort,
    VerticalArrangement,
    SynchronousNavigation,
    CopyNetworkPaths,
    CopyOtherPanelPath,
    CreateShortcut,
    CopyToSameFolder,
    ShowFolderInOtherPanel,
    OpenWith,
    ViewExternally,
    ShowSettings,
    TitleSearch,
    Pack,
    Unpack,
    BranchView,
    QuickView,
    TestArchive,
    LeftPathBar,
    RightPathBar,
    LockTab,
    RenameTab,
    ReopenClosedTab,
    TabList,
    LockTabAllowingFolderChanges,
    MoveTabToOtherPanel,
    CopyTabToOtherPanel,
    SaveTabs,
    LoadTabs,
    AddTabsFromFile,
    NewBackgroundTab,
    OpenInNewTabOfOtherPanel,
    CloseDuplicateTabs,
    GoToLockedFolder,
    ShowTab1,
    ShowTab2,
    ShowTab3,
    ShowTab4,
    ShowTab5,
    ShowTab6,
    ShowTab7,
    ShowTab8,
    ShowTab9,
    ShowTab10,
    FolderTree,
    SeparateTree,
    TreeInPanel,
    OpenAsArchive,
    FindDuplicates,
    SelectDuplicates,
    CheckForUpdates,
    Inspector
}

/// <summary>The window's colours. The names are the values in the settings file.</summary>
public enum Theme
{
    System,
    Light,
    Dark
}

/// <summary>Whether a panel opens a file as an archive, and what a file that is no archive does then.</summary>
internal enum ArchiveRequest
{
    None,
    /// <summary>Enter on a file with an archive's extension; a file that holds something else opens with its program.</summary>
    ByExtension,
    /// <summary>Ctrl+PgDn on any file; a file that holds no archive stays closed, and the status line says so.</summary>
    ByContent
}

internal enum DeleteChoice { Cancel, Delete, Queue }
internal enum RecoveryChoice { Continue, Dismiss }
internal enum ProgressUnit { Items, Bytes }

internal enum EntryNameAction
{
    CreateFolder,
    Rename,
    CreateFile
}

/// <summary>What the entries that Select same … marks share with the cursor's entry.</summary>
internal enum SameAs
{
    /// <summary>The name without its extension; a folder's whole name, as a folder has no extension.</summary>
    Name,
    NameAndExtension,
    Extension,

    /// <summary>The folder that holds the entry, which differs between rows only in results and Branch view.</summary>
    Folder
}

internal enum FolderSizeScope
{
    Targets,
    Panel
}

internal enum FolderSizeSource
{
    Index,
    Disk,
    PartialDisk
}

/// <summary>A panel's sortable column. The names are the columns' ids in the panel's table and in the saved view state.</summary>
public enum EntryColumn
{
    Name,
    Extension,
    Size,
    Modified,
    /// <summary>The groups of copies in the results of Find duplicates.</summary>
    Group,
    Created,

    /// <summary>A folder's files and folders below it, from the index.</summary>
    Files,
    Folders,

    /// <summary>The writes of the last hour, and the bytes they put on the disk, from the index.</summary>
    Writes,
    Written
}

/// <summary>What a panel's shown or sorted columns need beyond the listing and its folder sizes.</summary>
[Flags]
internal enum ColumnNeeds
{
    None = 0,

    /// <summary>The date each entry was created, which the folder's read from the disk gives.</summary>
    Created = 1,

    /// <summary>The folders' counts, which come with the folder sizes the panel asks the index for anyway.</summary>
    Counts = 2,

    /// <summary>The entries' writes of the last hour, which the folder-size request asks the index for too.</summary>
    Writes = 4,
    FromIndex = Counts | Writes
}

/// <summary>What typing in a panel does: nothing yet, move the focus to a name, or narrow the listing.</summary>
internal enum QuickSearchMode
{
    Closed,
    Jump,
    Filter
}

/// <summary>Where a search in a panel stands: still reading, read to the end, stopped by the person, stopped at the row
/// limit, or unable to start.</summary>
internal enum PanelSearchState
{
    Searching,
    Finished,
    Stopped,
    Limited,
    Failed
}

/// <summary>What a panel shows in place of its folder: Find in folder's results, the branch view's every file, or
/// the groups of duplicate files.</summary>
internal enum PanelSearchKind
{
    Find,
    Branch,
    Duplicates
}

internal enum FolderMenu
{
    Drives,
    History,
    Favorites
}

/// <summary>The kind of a row of the favorites editor, one for each kind of <see cref="Models.FavoriteNode"/>.</summary>
internal enum FavoriteKind
{
    Favorite,
    Group,
    Separator
}

/// <summary>The kind of a drive, which its row in the drive menu shows as an icon.</summary>
internal enum DriveKind
{
    Unknown,
    Fixed,
    Removable,
    Network,
    Optical,
    Ram
}

/// <summary>A folder of the person's that the drive menu lists below the drives, in the menu's order.</summary>
internal enum KnownPlace
{
    Desktop,
    Documents,
    Downloads
}

/// <summary>What shows in place of the panel of the side that is not active.</summary>
internal enum PanelCover
{
    None,
    QuickView,
    FolderTree
}

/// <summary>Where the two panels stand. The names are the values in the view-state file.</summary>
public enum PanelArrangement
{
    SideBySide,
    /// <summary>The left panel above the right one, as Total Commander's Vertical arrangement.</summary>
    Stacked
}

/// <summary>Why the panel that follows the other panel's folder changes stayed where it was.</summary>
internal enum FollowFailure
{
    /// <summary>It has no folder of the name the other panel entered.</summary>
    NoFolder,
    /// <summary>It shows a drive's or a share's root, which has no parent to go up to.</summary>
    NoParent,
    /// <summary>It shows search results, which a folder change would close.</summary>
    ShowsResults,
    /// <summary>Its tab is locked, so a folder change would open a new tab at each step.</summary>
    Locked
}

/// <summary>
/// What the File operations page shows for one operation: its turn while it runs, its outcome once it ends.
/// <see cref="Interrupted"/> is an operation that the last exit interrupted; it waits for Continue or Dismiss.
/// </summary>
public enum OperationState
{
    Preparing,
    Queued,
    Running,
    Paused,
    Question,
    Waiting,
    Stopping,
    Interrupted,
    Finished,
    Stopped,
    Issues,
    Failed
}

/// <summary>What the first button of the File operations page does for the selected rows.</summary>
public enum PauseAct
{
    Pause,
    /// <summary>The selected operations are paused, so the button resumes them.</summary>
    Resume,
    /// <summary>The selected operations are interrupted, so the button continues them.</summary>
    Continue
}

/// <summary>What the Search page's result list shows.</summary>
internal enum SearchState
{
    Waiting,
    Found,
    NoMatches,
    InvalidQuery,
    Unavailable
}

/// <summary>The Search filter's kinds of entries, in the order its list shows them.</summary>
internal enum KindFilter
{
    All,
    Folders,
    Files,
    Audio,
    Archives,
    Documents,
    Executables,
    Pictures,
    Videos
}

/// <summary>The Search filter's modified dates, in the order its list shows them.</summary>
internal enum ModifiedFilter
{
    AnyTime,
    Today,
    Yesterday,
    Last7Days,
    Last30Days,
    Last365Days,
    Custom
}

/// <summary>The Search filter's sizes, gozler's size words, in the order its list shows them.</summary>
internal enum SizeFilter
{
    AnySize,
    Empty,
    Tiny,
    Small,
    Medium,
    Large,
    Huge,
    Gigantic,
    Custom
}

/// <summary>The unit of a custom size range, in the order the Search filter's list shows them.</summary>
internal enum SizeUnit
{
    Kilobytes,
    Megabytes,
    Gigabytes
}

/// <summary>What the Search filter asks of one attribute, in the order each attribute's list shows the choices.</summary>
internal enum AttributeChoice
{
    Any,
    Only,
    Exclude
}

/// <summary>What Multi-Rename does with one entry of its list.</summary>
public enum RenameItemState
{
    Waiting,
    Changed,
    Numbered,
    Unchanged,
    Invalid,
    Failed
}

/// <summary>The column that orders Multi-Rename's list, and so its counter.</summary>
internal enum RenameSortKey
{
    Name,
    Extension,
    Size,
    Modified,
    Location
}

/// <summary>What Synchronize folders' list shows.</summary>
internal enum SynchronizeState
{
    NotCompared,
    Comparing,
    Compared,
    Stopped,
    Failed
}

/// <summary>What a Compare window's sides show.</summary>
internal enum CompareState
{
    Comparing,
    Shown,
    Failed
}

/// <summary>The one thing the status bar says, in the order of need.</summary>
internal enum StatusSubject { None, Notice, Work, Interrupted, Result }

/// <summary>What the button beside the status bar's message does.</summary>
internal enum StatusAction { Stop, Close }

/// <summary>The answer to "Save changes?" when a window with unsaved text closes.</summary>
internal enum SaveChoice { Cancel, Save, DontSave }

/// <summary>What Verify checksums found for one listed file. The problems come first, so sorting by it lists them first.</summary>
public enum ChecksumState
{
    Different,
    ReadFailed,
    Missing,
    NotChecked,
    Matches
}

/// <summary>What a Viewer's document area shows.</summary>
public enum ViewerState
{
    Opening,
    Shown,
    Failed
}

/// <summary>What the one line in a Viewer's status bar says.</summary>
public enum ViewerNoticeKind
{
    None,
    Progress,
    Warning,
    Error
}

/// <summary>A shortcut that works from any program, named by the page it shows.</summary>
internal enum GlobalShortcut
{
    ShowCommander,
    ShowSearch
}

/// <summary>Whether Windows gave pSyCo the key of a shortcut that works from any program.</summary>
internal enum GlobalShortcutState
{
    /// <summary>The person chose no key.</summary>
    None,
    Registered,
    /// <summary>Windows or another program holds the key.</summary>
    InUse,
    /// <summary>Windows refused the key for another reason.</summary>
    Refused
}

/// <summary>Why no command can have a key: Windows, a panel, a text box or the menus own it.</summary>
internal enum ShortcutRefusal
{
    WindowsKey,
    Escape,
    PanelKey,
    AltLetter
}

/// <summary>Why the clipboard's text gives Verify from clipboard no checksum.</summary>
internal enum PastedChecksumProblem
{
    NoText,
    NoChecksum
}

/// <summary>How the lists' Size columns show a size. The names are the values in the settings file.</summary>
public enum SizeFormat
{
    /// <summary>The exact count, as Total Commander shows it.</summary>
    Bytes,
    /// <summary>Whole KB, rounded up, as File Explorer shows them.</summary>
    Kilobytes,
    /// <summary>MB with two decimals, rounded up, so a file that is not empty never shows 0.00 MB.</summary>
    Megabytes
}

/// <summary>How the lists' date columns show a date. The names are the values in the settings file.</summary>
public enum DateFormat
{
    /// <summary>Windows' short date and short time.</summary>
    ShortDateTime,
    /// <summary>Windows' short date.</summary>
    ShortDate,
    /// <summary>2026-12-11 17:44, the same in every region.</summary>
    Iso,
    /// <summary>"Today 17:44", "Yesterday 17:44" or "Tomorrow 17:44" in Windows' short time; other days as <see cref="ShortDateTime"/>.</summary>
    Relative
}

/// <summary>
/// An item of Search's row menu that the person can show or hide, in the menu's order. Open is two items, as in
/// gozler-ui, because a person may want Open on folders and not on files. The names are the settings file's names.
/// </summary>
public enum SearchMenuItem
{
    OpenFolders,
    OpenFiles,
    ShowInCommander,
    OpenLocation,
    CopyPaths,
    CopyNames,
    CopyToFolder,
    MoveToFolder,
    Delete,
    Properties
}

/// <summary>When a menu shows an item. The names are the values in the settings file.</summary>
public enum MenuItemVisibility
{
    Shown,
    /// <summary>Shown when Shift is down as the menu opens, as File Explorer's extended menu.</summary>
    WithShift,
    Hidden
}

/// <summary>What decides an entry's icon. Windows gives one icon per folder, per file without an extension and per extension.</summary>
public enum FileKind
{
    Folder,
    NoExtension,
    ByExtension,
    /// <summary>One program, which has an icon of its own inside its file.</summary>
    Program,
    /// <summary>The open folder of a panel's `..` line, Windows' <c>SIID_FOLDEROPEN</c>.</summary>
    OpenFolder
}

/// <summary>Which checksum files Create Checksum Files writes.</summary>
internal enum ChecksumFiles
{
    /// <summary>One checksum file for every file.</summary>
    OneFile,
    EachFile,

    /// <summary>One checksum file in each folder.</summary>
    EachFolder
}

/// <summary>What the Unlock dialog does once the items are free.</summary>
internal enum UnlockPurpose
{
    Delete,
    Move,

    /// <summary>Nothing more: the person asked only to free them.</summary>
    Unlock
}

/// <summary>Where the Unlock dialog is with one program.</summary>
internal enum UnlockStep
{
    Waiting,
    Releasing,

    /// <summary>The person kept the program open, or Windows did not let pSyCo free its items.</summary>
    Refused
}
