using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using Syno.Files;

/// <summary>Find duplicate files on real temporary folders, listed from the disk without the index.</summary>
[SupportedOSPlatform("windows")]
internal static class DuplicateChecks
{
    internal static async Task RunAsync()
    {
        await CheckGroupsAsync();
        await CheckUnreadableAsync();
        await CheckStopAsync();
        Console.WriteLine("PASS: duplicate files by content, size and name, hard links, an unreadable copy, and Stop.");
    }

    /// <summary>A false group would offer a file for deletion that has no copy; a hard link would offer the only copy.</summary>
    private static async Task CheckGroupsAsync()
    {
        var root = Directory.CreateTempSubdirectory("pSyCo-Duplicates-");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var operations = new FileOperations();
        try
        {
            var top = root.FullName;
            var a = root.CreateSubdirectory("a").FullName;
            var deep = root.CreateSubdirectory(Path.Join("b", "deep")).FullName;
            byte[] small = [1, 2, 3];
            // Read whole with the sample.
            var medium = Bytes(100_000, seed: 1);
            // Hashed whole after the sample.
            var large = Bytes(300_000, seed: 2);
            // Same size, first 64 KB and last 64 KB as the large file, so only the whole hash tells them apart.
            var largeLookalike = (byte[])large.Clone();
            largeLookalike[150_000] ^= 0xFF;
            var falseCopy = Bytes(200_000, seed: 3);
            var falseLookalike = (byte[])falseCopy.Clone();
            falseLookalike[100_000] ^= 0xFF;

            File.WriteAllBytes(Path.Join(a, "s.bin"), small);
            File.WriteAllBytes(Path.Join(deep, "s.bin"), small);
            File.WriteAllBytes(Path.Join(top, "s copy.bin"), small);
            File.WriteAllBytes(Path.Join(a, "m.bin"), medium);
            File.WriteAllBytes(Path.Join(deep, "m.bin"), medium);
            if (!CreateHardLink(Path.Join(top, "m link.bin"), Path.Join(a, "m.bin"), 0))
                throw new InvalidOperationException($"Could not create the hard link (Windows error {Marshal.GetLastPInvokeError()}).");
            File.WriteAllBytes(Path.Join(a, "l.bin"), large);
            File.WriteAllBytes(Path.Join(top, "l copy.bin"), large);
            File.WriteAllBytes(Path.Join(deep, "l.bin"), largeLookalike);
            File.WriteAllBytes(Path.Join(a, "f.bin"), falseCopy);
            File.WriteAllBytes(Path.Join(deep, "g.bin"), falseLookalike);
            File.WriteAllBytes(Path.Join(top, "unique.bin"), Bytes(5, seed: 4));
            File.WriteAllBytes(Path.Join(a, "empty.txt"), []);
            File.WriteAllBytes(Path.Join(deep, "empty.txt"), []);

            var content = await FindAsync(operations, top, sameName: false, DuplicateContent.SameContent, deadline.Token);
            Check(Groups(content, top) == @"a\l.bin|l copy.bin;a\m.bin|b\deep\m.bin;a\s.bin|b\deep\s.bin|s copy.bin" &&
                  content is { HardLinks: 1, Unread.IsEmpty: true, Stopped: false, Listing: DuplicateListing.Disk },
                "Same content did not find the three groups, largest first, without the false copies, the empty files and the hard link.");

            var size = await FindAsync(operations, top, sameName: false, DuplicateContent.SameSize, deadline.Token);
            Check(Groups(size, top) ==
                  @"a\l.bin|b\deep\l.bin|l copy.bin;a\f.bin|b\deep\g.bin;a\m.bin|b\deep\m.bin;a\s.bin|b\deep\s.bin|s copy.bin" &&
                  size.HardLinks == 1,
                "Same size did not group every file of one size, the lookalikes included.");

            var name = await FindAsync(operations, top, sameName: true, DuplicateContent.Ignored, deadline.Token);
            Check(Groups(name, top) == @"a\empty.txt|b\deep\empty.txt;a\l.bin|b\deep\l.bin;a\m.bin|b\deep\m.bin;a\s.bin|b\deep\s.bin",
                "Same name did not group the files of one name in name order, empty files included.");

            var both = await FindAsync(operations, top, sameName: true, DuplicateContent.SameContent, deadline.Token);
            Check(Groups(both, top) == @"a\m.bin|b\deep\m.bin;a\s.bin|b\deep\s.bin",
                "Same name and content grouped files that differ in name or content.");
        }
        finally
        {
            await operations.ShutdownAsync();
            root.Delete(recursive: true);
        }
    }

    private static async Task CheckUnreadableAsync()
    {
        var root = Directory.CreateTempSubdirectory("pSyCo-DuplicatesRefused-");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var operations = new FileOperations();
        var refused = new FileInfo(Path.Join(root.FullName, "x2.bin"));
        var deny = new FileSystemAccessRule(WindowsIdentity.GetCurrent().User!, FileSystemRights.ReadData, AccessControlType.Deny);
        FileSecurity? security = null;
        try
        {
            var data = Bytes(500, seed: 5);
            foreach (var file in new[] { "x1.bin", "x2.bin", "x3.bin" })
                File.WriteAllBytes(Path.Join(root.FullName, file), data);
            security = refused.GetAccessControl();
            security.AddAccessRule(deny);
            refused.SetAccessControl(security);

            var report = await FindAsync(operations, root.FullName, sameName: false, DuplicateContent.SameContent, deadline.Token);
            Check(Groups(report, root.FullName) == "x1.bin|x3.bin" &&
                  report.Unread is [{ HResult: unchecked((int)0x80070005) } unread] && unread.Path == refused.FullName,
                "An unreadable copy was not reported, or it hid the copies that could be read.");
        }
        finally
        {
            await operations.ShutdownAsync();
            if (security is not null)
            {
                security.RemoveAccessRule(deny);
                refused.SetAccessControl(security);
            }
            root.Delete(recursive: true);
        }
    }

    private static async Task CheckStopAsync()
    {
        var root = Directory.CreateTempSubdirectory("pSyCo-DuplicatesStop-");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var operations = new FileOperations();
        try
        {
            File.WriteAllBytes(Path.Join(root.FullName, "a1.bin"), [7, 7]);
            File.WriteAllBytes(Path.Join(root.FullName, "a2.bin"), [7, 7]);
            // Large enough that hashing the pair outlasts the stop request, which follows the first group.
            var big = Bytes(32 * 1024 * 1024, seed: 6);
            File.WriteAllBytes(Path.Join(root.FullName, "b1.bin"), big);
            File.WriteAllBytes(Path.Join(root.FullName, "b2.bin"), big);

            var operation = operations.StartFindDuplicates(
                new DuplicateSearch([root.FullName], SameName: false, DuplicateContent.SameContent), deadline.Token);
            var seen = operation.ReadProgress();
            while (seen is { Ended: false, Progress.Groups: 0 })
            {
                await operation.WaitForProgressAsync(seen, deadline.Token);
                seen = operation.ReadProgress();
            }
            await operation.StopAsync();
            var report = await operation.Completion.WaitAsync(deadline.Token);
            Check(report.Stopped && Groups(report, root.FullName) == "a1.bin|a2.bin" && operations.ReadQueue().Turns.IsEmpty,
                "Stop lost the groups found so far, or kept the search's place in the transfer lane.");
        }
        finally
        {
            await operations.ShutdownAsync();
            root.Delete(recursive: true);
        }
    }

    private static async Task<DuplicateReport> FindAsync(FileOperations operations, string folder, bool sameName,
        DuplicateContent content, CancellationToken token) =>
        await operations.StartFindDuplicates(new DuplicateSearch([folder], sameName, content), token).Completion.WaitAsync(token);

    /// <summary>The groups as "a\x|b\x;…", each path relative to <paramref name="root"/>.</summary>
    private static string Groups(DuplicateReport report, string root) => string.Join(';',
        report.Groups.Select(group => string.Join('|', group.Files.Select(file => Path.GetRelativePath(root, file.Path)))));

    private static byte[] Bytes(int length, int seed)
    {
        var bytes = new byte[length];
        new Random(seed).NextBytes(bytes);
        return bytes;
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateHardLinkW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLink(string fileName, string existingFileName, nint securityAttributes);
}
