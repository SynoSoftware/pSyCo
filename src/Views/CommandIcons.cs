using Syno.Files;

namespace Syno.SyCo.Views;

/// <summary>The icon of each command and operation, the same wherever the window shows it.</summary>
internal static class CommandIcons
{
    // Segoe Fluent Icons and Segoe MDL2 Assets both draw these; the Glyphs library has no name for them yet.
    internal const string Rename = "";
    internal const string NewFolder = "";
    internal const string Stop = "";
    internal const string Sync = "";
    internal const string Redo = "";
    internal const string Unlock = "\uE785";

    internal static string For(CommandId id) => id switch
    {
        CommandId.Rename => Rename,
        CommandId.Copy => Segoe.Copy,
        CommandId.Move => Segoe.FolderInput,
        CommandId.NewFolder => NewFolder,
        CommandId.Delete => Segoe.Trash2,
        CommandId.View => Segoe.Eye,
        CommandId.Pack => Segoe.FileArchive,
        CommandId.Unpack => Segoe.FolderDown,
        CommandId.Edit => Segoe.Pencil,
        CommandId.Unlock => Unlock,
        CommandId.ShowSearch => Segoe.Search,
        CommandId.ShowOperations => Segoe.ListChecks,
        CommandId.ShowProblems => Segoe.TriangleAlert,
        CommandId.Back => Segoe.ArrowLeft,
        CommandId.Exit => Segoe.Power,
        _ => string.Empty
    };

    internal static string For(FileOperationKind kind) => kind switch
    {
        FileOperationKind.Copy => Segoe.Copy,
        FileOperationKind.Move => Segoe.FolderInput,
        FileOperationKind.Delete => Segoe.Trash2,
        FileOperationKind.Rename => Rename,
        FileOperationKind.Attributes => Segoe.Tag,
        FileOperationKind.Checksums => Segoe.Hash,
        FileOperationKind.Extract => Segoe.FolderDown,
        FileOperationKind.Pack or FileOperationKind.Test => Segoe.FileArchive,
        FileOperationKind.Sync or FileOperationKind.Mirror => Sync,
        _ => Segoe.Files
    };
}
