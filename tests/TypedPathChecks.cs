using Syno.Files;
using Syno.SyCo.Models;
using Syno.SyCo.ViewModels;

/// <summary>A path typed in a dialog means the same in Unpack, Pack, Create shortcut, checksums and Find duplicate files.</summary>
static class TypedPathChecks
{
    private const string Offered = @"D:\Backup";

    internal static void Check()
    {
        var home = Environment.GetEnvironmentVariable("USERPROFILE")!;
        var archive = Path.Join(Offered, "photos.zip");
        var pack = new PackPrompt(@"C:\Work", [], archive);
        var shortcut = new ShortcutPrompt([], @"C:\Work", Offered);
        Func<string, string?>[] folders =
        [
            text => Operations.UnpackDestination(text, Offered, @"C:\Work\a.zip"),
            shortcut.Resolve,
            text => DuplicateFolders.Read(text, Offered) is { Invalid: null, Folders: [var one] } ? one : null,
            text => Path.GetDirectoryName(pack.ReadTarget(text + @"\new.zip")),
        ];
        foreach (var read in folders)
        {
            Check(read(@"%USERPROFILE%\Old") == Path.Join(home, "Old"), "A dialog did not read %USERPROFILE% in a path.");
            Check(read(@"C:\Old\bad*name") is null, "A dialog accepted a name that Windows does not allow.");
        }
        foreach (var read in folders[..3])
            Check(read(@"""C:\Old files""") == @"C:\Old files", "A dialog refused a path in quotes, as Copy as path gives it.");

        Check(pack.ReadTarget(@"""C:\Old files\new.zip""") == @"C:\Old files\new.zip" && pack.ReadTarget("new.zip") == Path.Join(Offered, "new.zip"),
            "Pack refused a quoted path, or did not put a bare name in the offered folder.");
        Check(PackPrompt.WithFormat(@"""C:\Old files\new.zip""", ArchiveFormat.SevenZip) == @"C:\Old files\new.7z",
            "Another format did not change the extension of a quoted path.");
        Check(pack.ReadTarget(@"C:\Old\") is null && pack.ReadTarget(" ") is null, "Pack accepted a folder as the archive's file.");
        Check(shortcut.Resolve("Links") == @"C:\Work\Links" && Operations.UnpackDestination("New", Offered, @"C:\Work\a.zip") == @"D:\Backup\New" &&
            Operations.UnpackDestination(" ", Offered, @"C:\Work\a.zip") == @"C:\Work",
            "A relative path did not start in the folder that its dialog names, or an empty Unpack folder was not the archive's.");
        const string percent = @"D:\%USERPROFILE%";
        Check(TypedPath.Folder(percent, percent) == percent, "The folder a dialog offered was read as a variable.");

        Check(DuplicateFolders.Read(@"C:\One; ""C:\Two; three""", Offered).Folders.SequenceEqual([@"C:\One", @"C:\Two; three"]) &&
            DuplicateFolders.Read(@"C:\One; two", Offered).Invalid == "two" && DuplicateFolders.Read(";", Offered).Invalid == "",
            "Search in did not split its folders, or did not name the part that is no full path.");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
