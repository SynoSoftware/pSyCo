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
    MultiRename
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
    SynchronizeFolders
}

internal enum DeleteChoice { Cancel, Delete, Queue }
internal enum RecoveryChoice { Continue, Dismiss }
internal enum ProgressUnit { Items, Bytes }

internal enum EntryNameAction
{
    CreateFolder,
    Rename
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

/// <summary>How one entry of Synchronize folders' comparison differs between the source and the destination.</summary>
internal enum SynchronizeDifference
{
    SourceOnly,
    Changed,
    Same,
    DestinationOnly,
    KindConflict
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
