using Syno.SyCo;
using Syno.SyCo.Models;
using Syno.SyCo.Services.Desktop;

/// <summary>The file icons' keys and their bounded cache; the shell's icons themselves need a running window.</summary>
static class FileIconChecks
{
    internal static void Check()
    {
        var text = FileType.Of("Report.TXT", isFolder: false, isLink: false);
        Check(text == FileType.Of("notes.txt", isFolder: false, isLink: false) && text is { Kind: FileKind.ByExtension, Extension: ".txt" },
            "Two files of one extension in different case asked for two icons.");
        Check(FileType.Of("photos.zip", isFolder: true, isLink: false) == FileType.Folder,
            "A folder with a dot in its name took the icon of an extension.");
        Check(FileType.Of("README", isFolder: false, isLink: false) == FileType.NoExtension && FileType.Of("name.", isFolder: false, isLink: false) == FileType.NoExtension,
            "A file without an extension did not take the icon of a file without one.");
        Check(FileType.Folder != FileType.NoExtension && FileType.NoExtension != text,
            "A folder, a file without an extension and a file with one shared an icon.");

        var linkedText = FileType.Of("notes.txt", isFolder: false, isLink: true);
        Check(IconKey.For(linkedText, 1) != IconKey.For(text, 1) && linkedText.Kind == text.Kind && linkedText.Extension == text.Extension,
            "A symbolic link and a plain file of one type shared an icon, so one of them showed the wrong arrow.");
        Check(FileType.Of("Projects", isFolder: true, isLink: true) is { IsLink: true } junction && junction != FileType.Folder
                && FileType.Of("README", isFolder: false, isLink: true) != FileType.NoExtension,
            "A junction showed a plain folder's icon, or a plain folder showed the link arrow.");

        var atOne = IconKey.For(text, 1);
        var atOneAndHalf = IconKey.For(text, 1.5);
        Check(atOne.Pixels == 16 && atOneAndHalf.Pixels == 24 && atOne != atOneAndHalf,
            "An icon kept for one display scale was shown at another.");

        var cache = new IconCache<string>(capacity: 2);
        var folder = IconKey.For(FileType.Folder, 1);
        var none = IconKey.For(FileType.NoExtension, 1);
        cache.Add(atOne, "text");
        cache.Add(folder, "folder");
        Check(cache.Find(atOne) == "text", "The cache lost an icon it had room for.");
        cache.Add(none, "none");
        Check(cache.Count == 2 && cache.Find(folder) is null && cache.Find(atOne) == "text" && cache.Find(none) == "none",
            "A full cache grew, or dropped an icon that was looked up more recently than another.");
        cache.Add(none, "none again");
        Check(cache.Count == 2 && cache.Find(none) == "none again", "An icon read again was kept twice.");

        var scaled = new IconCache<string>(capacity: 4);
        scaled.Add(atOne, "text at 16");
        scaled.Add(folder, "folder at 16");
        scaled.Add(atOneAndHalf, "text at 24");
        scaled.RemoveSize(16);
        Check(scaled.Count == 1 && scaled.Find(atOne) is null && scaled.Find(folder) is null && scaled.Find(atOneAndHalf) == "text at 24",
            "A change of scale kept a blurred icon of the old size, or dropped an icon of another size.");
        scaled.Add(atOne, "text at 16 again");
        Check(scaled.Count == 2 && scaled.Find(atOne) == "text at 16 again", "The cache did not take an icon after a change of scale.");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
