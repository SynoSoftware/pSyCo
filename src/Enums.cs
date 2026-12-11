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
    Operations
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
    EditPath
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
