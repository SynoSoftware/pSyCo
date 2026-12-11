using Syno.Files;
using Syno.SyCo.Models;
using Windows.ApplicationModel.DataTransfer;
using Windows.ApplicationModel.DataTransfer.DragDrop;

/// <summary>
/// What a drop of files on a panel does, as File Explorer decides it: the cursor a person sees and the
/// operation the drop starts.
/// </summary>
static class FileDropChecks
{
    private const DataPackageOperation Any = DataPackageOperation.Copy | DataPackageOperation.Move | DataPackageOperation.Link;

    internal static void Check()
    {
        var reports = Files(@"D:\Work\Reports\a.txt", @"D:\Work\Reports\Old");
        Check(reports.KindFor(@"D:\Archive", Any, DragDropModifiers.None) == FileOperationKind.Move,
            "A drop on the files' own volume did not move them.");
        Check(reports.KindFor(@"E:\Backup", Any, DragDropModifiers.None) == FileOperationKind.Copy,
            "A drop on another volume did not copy.");
        Check(reports.KindFor(@"D:\", Any, DragDropModifiers.None) == FileOperationKind.Move,
            "A drop on the root of the files' volume did not move them.");
        Check(reports.KindFor(@"D:\Archive", Any, DragDropModifiers.Control) == FileOperationKind.Copy &&
              reports.KindFor(@"E:\Backup", Any, DragDropModifiers.Shift) == FileOperationKind.Move,
            "Ctrl did not force a copy or Shift a move.");
        Check(reports.KindFor(@"D:\Archive", Any, DragDropModifiers.Alt) is null &&
              reports.KindFor(@"D:\Archive", Any, DragDropModifiers.Control | DragDropModifiers.Shift) is null,
            "A drop that asks for shortcuts did something.");
        Check(reports.KindFor(@"D:\Archive", Any, DragDropModifiers.LeftButton) == FileOperationKind.Move,
            "The held button changed the drop's effect.");

        Check(reports.KindFor(@"D:\Work\Reports\", Any, DragDropModifiers.None) is null,
            "A move into the files' own folder was offered.");
        Check(reports.KindFor(@"D:\Work\Reports", Any, DragDropModifiers.Control) == FileOperationKind.Copy,
            "A copy into the files' own folder was refused; it keeps both.");
        Check(reports.KindFor(@"D:\Work\Reports\Old", Any, DragDropModifiers.Control) is null &&
              reports.KindFor(@"D:\Work\Reports\Old\2025", Any, DragDropModifiers.None) is null,
            "A dropped folder was offered as its own destination.");
        Check(Files(@"D:\Work\a.txt", @"E:\Other\b.txt").KindFor(@"D:\Archive", Any, DragDropModifiers.None)
              == FileOperationKind.Copy, "Files from two volumes were moved by default.");
        Check(Files(@"D:\Work\a.txt", @"D:\Other\b.txt").KindFor(@"D:\Work", Any, DragDropModifiers.None)
              == FileOperationKind.Move, "Files from two folders were refused a move into one of them.");

        Check(reports.KindFor(@"D:\Archive", DataPackageOperation.Copy, DragDropModifiers.None) == FileOperationKind.Copy,
            "A source that allows only copy was not copied on its own volume.");
        Check(reports.KindFor(@"E:\Backup", DataPackageOperation.Move, DragDropModifiers.None) == FileOperationKind.Move,
            "A source that allows only move was not moved across volumes.");
        Check(reports.KindFor(@"D:\Archive", DataPackageOperation.Copy, DragDropModifiers.Shift) is null &&
              reports.KindFor(@"D:\Archive", DataPackageOperation.Link, DragDropModifiers.None) is null,
            "An effect the source does not allow was offered.");

        Check(Files(@"\\server\share\a.txt").KindFor(@"\\server\share\Done", Any, DragDropModifiers.None)
              == FileOperationKind.Move, "A drop within one share did not move.");
        Check(DroppedFiles.From([null, string.Empty, "relative.txt"]) is null,
            "Items without a full path, such as a mail program's attachments, were accepted.");
        var mixed = DroppedFiles.From([null, @"D:\Work\a.txt"]);
        Check(mixed is not null && mixed.Paths is [@"D:\Work\a.txt"],
            "One item without a path dropped the items that have one.");
    }

    private static DroppedFiles Files(params string[] paths) =>
        DroppedFiles.From(paths) ?? throw new InvalidOperationException("The paths were refused.");

    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
