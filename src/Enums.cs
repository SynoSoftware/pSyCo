namespace Syno.SyCo;

public enum Side
{
    Left,
    Right
}

public enum PageId
{
    Commander,
    Search,
    Operations,
    MultiRename,
    Settings
}

public enum CommandId
{
    Back,
    ShowCommander,
    ShowSearch,
    ShowOperations,
    NewFolder,
    Rename,
    CalculateFolderSizes,
    CalculatePanelSizes,
    RefreshFolder,
    ToggleHiddenFiles,
    OpenTerminal,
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
    ShowAllEntries,
    SelectSameExtension,
    UnselectSameExtension,
    RestoreSelection,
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
    SaveListing,
    SearchSyntax,
    About,
    NewFile,
    ChangeAttributes,
    CreateChecksums,
    VerifyChecksums,
    SortByName,
    SortByExtension,
    SortByDate,
    SortBySize,
    CopyToSameFolder,
    ShowFolderInOtherPanel,
    OpenWith,
    ShowSettings,
    Pack,
    Unpack,
    BranchView
}

/// <summary>The window's colours. The names are the values in the settings file.</summary>
public enum Theme
{
    System,
    Light,
    Dark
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
    Modified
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

internal enum FolderMenu
{
    Drives,
    History,
    Favorites
}

/// <summary>What the File operations page shows for one operation: its turn while it runs, its outcome once it ends.</summary>
public enum OperationState
{
    Preparing,
    Queued,
    Running,
    Paused,
    Question,
    Waiting,
    Stopping,
    Finished,
    Stopped,
    Issues,
    Failed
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
