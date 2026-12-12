using Syno.Files;
using Syno.SyCo.Models;
using Syno.SyCo.Views;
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

        CheckRightButtonMenu(reports);
        CheckScrollBand();
    }

    /// <summary>The menu of a right-button drop offers what a left-button drop allows, and its bold default is
    /// the operation a left-button drop starts, so both run the one transfer rule.</summary>
    private static void CheckRightButtonMenu(DroppedFiles reports)
    {
        const DragDropModifiers right = DragDropModifiers.RightButton;
        Check(reports.ChoicesFor(@"D:\Archive", Any, right) == new DropChoices(FileOperationKind.Move, true, true),
            "The menu of a drop on the files' own volume did not offer both with Move as its default.");
        Check(reports.ChoicesFor(@"E:\Backup", Any, right) == new DropChoices(FileOperationKind.Copy, true, true),
            "The menu of a drop on another volume did not offer both with Copy as its default.");
        Check(Files(@"\\server\share\a.txt").ChoicesFor(@"\\server\share\Done", Any, right)?.Default
              == FileOperationKind.Move, "The menu of a drop within one share did not default to Move.");
        Check(reports.ChoicesFor(@"D:\Archive", Any, right | DragDropModifiers.Control)?.Default == FileOperationKind.Copy,
            "Ctrl held at a right-button drop did not make Copy the default.");
        Check(reports.ChoicesFor(@"D:\Work\Reports", Any, right | DragDropModifiers.Control)
              == new DropChoices(FileOperationKind.Copy, true, false),
            "The menu offered a move into the files' own folder.");
        Check(reports.ChoicesFor(@"E:\Backup", DataPackageOperation.Copy, right)
              == new DropChoices(FileOperationKind.Copy, true, false),
            "The menu offered a move the source does not allow.");
        Check(reports.ChoicesFor(@"D:\Work\Reports\Old", Any, right) is null &&
              reports.ChoicesFor(@"D:\Work\Reports", Any, right) is null,
            "A right-button drop showed a menu where a left-button drop does nothing.");

        foreach (var destination in new[] { @"D:\Archive", @"E:\Backup", @"D:\", @"D:\Work\Reports" })
        {
            foreach (var keys in new[] { DragDropModifiers.None, DragDropModifiers.Control, DragDropModifiers.Shift })
            {
                Check(reports.ChoicesFor(destination, Any, keys | right)?.Default == reports.KindFor(destination, Any, keys),
                    $"The menu's default into {destination} with {keys} differed from a left-button drop's operation.");
            }
        }
    }

    /// <summary>A drag scrolls the rows only in the band at their top or bottom edge, faster nearer the edge,
    /// and stops between the bands.</summary>
    private static void CheckScrollBand()
    {
        const double height = 400;
        Check(FolderDropTarget.ScrollStep(200, height) == 0 && FolderDropTarget.ScrollStep(24, height) == 0 &&
              FolderDropTarget.ScrollStep(376, height) == 0,
            "A drag outside the edge bands scrolled the rows.");
        Check(FolderDropTarget.ScrollStep(12, height) < 0 && FolderDropTarget.ScrollStep(388, height) > 0,
            "A drag in the top band did not scroll up, or in the bottom band down.");
        Check(FolderDropTarget.ScrollStep(2, height) < FolderDropTarget.ScrollStep(20, height) &&
              FolderDropTarget.ScrollStep(398, height) > FolderDropTarget.ScrollStep(380, height),
            "A drag nearer the edge did not scroll faster.");
        Check(FolderDropTarget.ScrollStep(-30, height) == FolderDropTarget.ScrollStep(0, height) &&
              FolderDropTarget.ScrollStep(430, height) == FolderDropTarget.ScrollStep(400, height),
            "A drag past the edge, over the header, scrolled faster than at the edge.");
    }

    private static DroppedFiles Files(params string[] paths) =>
        DroppedFiles.From(paths) ?? throw new InvalidOperationException("The paths were refused.");

    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
