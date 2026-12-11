using Syno.SyCo;
using Syno.SyCo.Models;
using Syno.SyCo.Services.Desktop;

/// <summary>The file icons' keys and their bounded cache; the shell's icons themselves need a running window.</summary>
static class FileIconChecks
{
    internal static void Check()
    {
        var text = FileType.Of("Report.TXT", isFolder: false);
        Check(text == FileType.Of("notes.txt", isFolder: false) && text is { Kind: FileKind.ByExtension, Extension: ".txt" },
            "Two files of one extension in different case asked for two icons.");
        Check(FileType.Of("photos.zip", isFolder: true) == FileType.Folder,
            "A folder with a dot in its name took the icon of an extension.");
        Check(FileType.Of("README", isFolder: false) == FileType.NoExtension && FileType.Of("name.", isFolder: false) == FileType.NoExtension,
            "A file without an extension did not take the icon of a file without one.");
        Check(FileType.Folder != FileType.NoExtension && FileType.NoExtension != text,
            "A folder, a file without an extension and a file with one shared an icon.");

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
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
