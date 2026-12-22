using System.IO.Compression;
using Syno.Files;
using Syno.SyCo.Models;
using Syno.SyCo.Services;
using Syno.SyCo.ViewModels;

/// <summary>The panel's path bar: the segments a path splits into, the folder each opens, and a segment's subfolders.</summary>
static class PathBarChecks
{
    internal static async Task CheckAsync()
    {
        CheckSegments();
        CheckShortPaths();

        var root = Directory.CreateTempSubdirectory("pSyCo-PathBar-");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var engine = new Engine(new Folders(index: null));
        var commander = new Commander(new ViewState(), engine);
        var tab = commander.Left;
        try
        {
            foreach (var name in new[] { "beta", "alpha", "gamma", "hidden" })
                Directory.CreateDirectory(Path.Join(root.FullName, name));
            new DirectoryInfo(Path.Join(root.FullName, "hidden")).Attributes |= FileAttributes.Hidden;
            File.WriteAllText(Path.Join(root.FullName, "aaa.txt"), "file");

            var shown = await engine.ReadSubfoldersAsync(root.FullName, null, showHiddenFiles: false, limit: 2, onPath: null, deadline.Token);
            Check(shown is { Names: ["alpha", "beta"], Total: 3, IsComplete: true },
                "A segment's menu did not list the first subfolders by name and count the hidden-free rest, or listed a file.");
            Check(await engine.ReadSubfoldersAsync(root.FullName, null, showHiddenFiles: false, limit: 1, onPath: "Gamma", deadline.Token)
                    is { Names: ["alpha", "gamma"], Total: 3 },
                "A segment's menu left out the folder on the path when it lies after the listed ones.");
            var all = await engine.ReadSubfoldersAsync(root.FullName, null, showHiddenFiles: true, limit: 10, onPath: null, deadline.Token);
            Check(all is { Total: 4 } && all.Names.Contains("hidden"), "A segment's menu left out a hidden folder the panel shows.");
            Check(await engine.ReadSubfoldersAsync(Path.Join(root.FullName, "missing"), null, false, 10, null, deadline.Token)
                    is { Total: 0, IsComplete: false, Failure: not null },
                "A folder that cannot be read gave an empty menu instead of saying why.");

            var zip = Path.Join(root.FullName, "photos.zip");
            using (var archive = ZipFile.Open(zip, ZipArchiveMode.Create))
            {
                archive.CreateEntry("docs/2024/inside.txt");
                archive.CreateEntry("readme.txt");
            }
            await tab.NavigateAsync(Path.Join(zip, "docs", "2024")).WaitAsync(deadline.Token);
            var segments = PathSegments.Split(tab.Path);
            Check(tab.Archive is not null && segments[^1].Name == "2024" && segments[^3].Path == zip,
                "A folder inside an archive did not split into the archive file and its inner folders.");
            Check(await tab.ReadSubfoldersAsync(zip, 10, null, deadline.Token) is { Names: ["docs"], Total: 1 },
                "The archive segment's menu did not list the archive's folders.");

            await tab.NavigateAsync(segments[^3].Path).WaitAsync(deadline.Token);
            Check(tab.Path == zip && tab.Archive is not null, "The archive segment did not open the archive's root.");
            await tab.NavigateAsync(segments[^4].Path).WaitAsync(deadline.Token);
            Check(tab.Path == root.FullName && tab.Archive is null, "A segment outside the archive did not leave the archive.");
        }
        finally
        {
            commander.Close();
            root.Delete(recursive: true);
        }
    }

    private static void CheckSegments()
    {
        Check(Splits(@"C:\", new PathSegment("C:", @"C:\")),
            "A drive root did not show as one segment that opens the root.");
        Check(Splits(@"C:\Users\me",
            new PathSegment("C:", @"C:\"), new PathSegment("Users", @"C:\Users"), new PathSegment("me", @"C:\Users\me")),
            "A drive path did not split into its folders.");
        Check(Path.IsPathFullyQualified(PathSegments.Split(@"D:\a")[0].Path),
            "The drive segment opens a path relative to the drive's current folder.");
        Check(Splits(@"\\server\share\a",
            new PathSegment(@"\\server\share", @"\\server\share"), new PathSegment("a", @"\\server\share\a")),
            "A share's server and name did not form one root segment.");
        Check(Splits(@"C:\x\a.zip\inner", new PathSegment("C:", @"C:\"), new PathSegment("x", @"C:\x"),
            new PathSegment("a.zip", @"C:\x\a.zip"), new PathSegment("inner", @"C:\x\a.zip\inner")),
            "An archive path did not show the archive file as a segment.");

        var folders = Enumerable.Range(0, 40).Select(index => $"level{index:D2}-with-a-long-name").ToArray();
        var longPath = @"C:\" + string.Join('\\', folders);
        var many = PathSegments.Split(longPath);
        Check(longPath.Length > 260 && many.Length == 41 && many[^1].Path == longPath && many[^1].Name == folders[^1] &&
            many[20].Path == @"C:\" + string.Join('\\', folders[..20]),
            "A long path lost a segment or gave a segment the wrong folder.");
    }

    /// <summary>A path too long for its place keeps its drive or share and its end, which tells two files apart.</summary>
    private static void CheckShortPaths()
    {
        Check(ShortTo(@"C:\work\web\lucide\icons", 18) == @"C:\…\lucide\icons",
            "A long path did not lose only as many folders after its drive as it had to.");
        Check(ShortTo(@"C:\work\web\lucide\icons", 1) == @"C:\…\icons", "A path that fits nowhere lost its last name.");
        Check(ShortTo(@"\\server\share\a\b\c", 18) == @"\\server\share\…\c", "A long path on a share lost the share.");
        Check(ShortTo(@"a\bb\c.txt", 7) == @"…\c.txt", "A long path below a compared folder did not keep the file's name.");
        Check(ShortTo(@"C:\name", 1) is null && ShortTo("name.txt", 1) is null, "A path without folders to leave out was shortened.");
    }

    private static string? ShortTo(string path, int length) => ShortPath.Fit(path, text => text.Length <= length);

    private static bool Splits(string path, params PathSegment[] expected) =>
        Enumerable.SequenceEqual(PathSegments.Split(path), expected);

    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
