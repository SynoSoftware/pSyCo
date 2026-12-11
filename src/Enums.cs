namespace Syno.SyCo;

public enum Side
{
    Left,
    Right
}

public enum PageId
{
    Commander,
    Search
}

public enum CommandId
{
    Back,
    ShowCommander,
    ShowSearch,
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
