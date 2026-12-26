using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using Syno.Files;

internal static class ChecksumChecks
{
    // The official BLAKE3 test vectors: the first 32 bytes of the hash of bytes 0, 1, ..., 250, 0, 1, ...
    private static readonly (int Length, string Hash)[] Blake3Vectors =
    [
        (0, "af1349b9f5f9a1a6a0404dea36dcc9499bcb25c9adc112b7cc9a93cae41f3262"),
        (1, "2d3adedff11b61f14c886e35afa036736dcd87a74d27b5c1510225d0f592e213"),
        (63, "e9bc37a594daad83be9470df7f7b3798297c3d834ce80ba85d6e207627b7db7b"),
        (64, "4eed7141ea4a5cd4b788606bd23f46e212af9cacebacdc7d1f4c6dc7f2511b98"),
        (65, "de1e5fa0be70df6d2be8fffd0e99ceaa8eb6e8c93a63f2d8d1c30ecb6b263dee"),
        (1023, "10108970eeda3eb932baac1428c7a2163b0e924c9a9e25b35bba72b28f70bd11"),
        (1024, "42214739f095a406f3fc83deb889744ac00df831c10daa55189b5d121c855af7"),
        (1025, "d00278ae47eb27b34faecf67b4fe263f82d5412916c1ffd97c8cb7fb814b8444"),
        (2048, "e776b6028c7cd22a4d0ba182a8bf62205d2ef576467e838ed6f2529b85fba24a"),
        (2049, "5f4d72f40d7a5f82b15ca2b2e44b1de3c2ef86c426c95c1af0b6879522563030"),
        (3072, "b98cb0ff3623be03326b373de6b9095218513e64f1ee2edd2525c7ad1e5cffd2"),
        (3073, "7124b49501012f81cc7f11ca069ec9226cecb8a2c850cfe644e327d22d3e1cd3"),
        (4096, "015094013f57a5277b59d8475c0501042c0b642e531b0a1c8f58d2163229e969"),
        (4097, "9b4052b38f1c5fc8b1f9ff7ac7b27cd242487b3d890d15c96a1c25b8aa0fb995"),
        (5120, "9cadc15fed8b5d854562b26a9536d9707cadeda9b143978f319ab34230535833"),
        (5121, "628bd2cb2004694adaab7bbd778a25df25c47b9d4155a55f8fbd79f2fe154cff"),
        (8192, "aae792484c8efe4f19e2ca7d371d8c467ffb10748d8a5a1ae579948f718a2a63"),
        (8193, "bab6c09cb8ce8cf459261398d2e7aef35700bf488116ceb94a36d0f5f1b7bc3b"),
        (16384, "f875d6646de28985646f34ee13be9a576fd515f76b5b0a26bb324735041ddde4"),
        (31744, "62b6960e1a44bcc1eb1a611a8d6235b6b4b78f32e7abc4fb4c6cdcce94895c47"),
        (102400, "bc3e3d41a1146b069abffad3c0d44860cf664390afce4d9661f7902e7943e085")
    ];

    internal static async Task RunAsync()
    {
        CheckHashers();
        CheckParsing();
        var root = Directory.CreateTempSubdirectory("pSyCo-Checksums-");
        var operations = new FileOperations();
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            await CheckCreateAndVerifyAsync(operations, root.FullName, deadline.Token);
            await CheckSingleSourcesAsync(operations, root.FullName, deadline.Token);
            await CheckUtf8WithoutMarkAsync(operations, root.FullName, deadline.Token);
            await CheckSeveralFoldersAsync(operations, root.FullName, deadline.Token);
        }
        finally
        {
            await operations.ShutdownAsync();
            root.Delete(recursive: true);
        }
    }

    /// <summary>A wrong hash makes every created and verified checksum of that kind wrong.</summary>
    private static void CheckHashers()
    {
        Require(Hex(ChecksumKind.Crc32, "123456789"u8) == "cbf43926", "CRC32 must give the standard check value.");
        Require(Hex(ChecksumKind.Crc32, []) == "00000000", "CRC32 of no bytes must be zero.");
        foreach (var (length, expected) in Blake3Vectors)
        {
            var input = new byte[length];
            for (var index = 0; index < length; index++)
                input[index] = (byte)(index % 251);
            Require(Hex(ChecksumKind.Blake3, input) == expected, $"BLAKE3 of {length} bytes must match the test vector.");
            // Appends that end inside a block, on a block end and on a chunk end must give the same hash.
            foreach (var piece in new[] { 1, 7, 64, 1024, 4097 })
            {
                using var hasher = ChecksumKind.Blake3.CreateHasher();
                for (var offset = 0; offset < length; offset += piece)
                    hasher.Append(input.AsSpan(offset, Math.Min(piece, length - offset)));
                Require(Convert.ToHexStringLower(hasher.Finish()) == expected,
                    $"BLAKE3 of {length} bytes appended {piece} at a time must match the test vector.");
            }
        }
    }

    private static void CheckParsing()
    {
        var sha256 = new string('a', 64);
        var lines = Parse("""
            ; made by pSyCo
            file one.txt 1234ABCD
            """, ChecksumKind.Crc32);
        Require(lines is [ChecksumLine.Entry { Name: "file one.txt", Kind: ChecksumKind.Crc32, Expected: "1234abcd", Number: 2 }],
            "An SFV line must give the name before the CRC and skip comments.");

        lines = Parse($"""
            d41d8cd98f00b204e9800998ecf8427e *dir/a.txt
            {sha256}  ./b.txt
            SHA256(c d.txt)= {sha256}
            SHA224(e.txt)= {new string('b', 56)}
            abcd  f.txt
            {sha256}  -
            """, ChecksumKind.Md5);
        Require(lines is
            [
                ChecksumLine.Entry { Name: @"dir\a.txt", Kind: ChecksumKind.Md5, Number: 1 },
                ChecksumLine.Entry { Name: "b.txt", Kind: ChecksumKind.Sha256 },
                ChecksumLine.Entry { Name: "c d.txt", Kind: ChecksumKind.Sha256 },
                ChecksumLine.Entry { Name: "e.txt", Kind: null, Method: "SHA224" },
                ChecksumLine.Unreadable { Number: 5 },
                ChecksumLine.Unreadable { Number: 6 }
            ], "GNU and OpenSSL lines must give the name and kind; a short hash or a stream name must be unreadable.");

        Require(ChecksumFile.CrcInName("episode[1234ABCD].mkv") == "1234abcd" && ChecksumFile.CrcInName("plain.mkv") is null,
            "A CRC32 in square brackets must be read from the name.");
        Require(ChecksumKinds.FromFileName("photos.sha256") == ChecksumKind.Sha256 &&
            ChecksumKinds.FromFileName("MD5SUMS") == ChecksumKind.Md5 && ChecksumKinds.FromFileName("notes.txt") is null,
            "The checksum file's name must imply its kind.");

        static ChecksumLine[] Parse(string text, ChecksumKind kind) =>
            [.. ChecksumFile.Read(new StringReader(text), kind, CancellationToken.None)];
    }

    private static async Task CheckCreateAndVerifyAsync(FileOperations operations, string root, CancellationToken token)
    {
        var work = Directory.CreateDirectory(Path.Join(root, "set")).FullName;
        File.WriteAllText(Path.Join(work, "a.txt"), "alpha");
        File.WriteAllText(Path.Join(work, "b.txt"), "beta");
        var sub = Directory.CreateDirectory(Path.Join(work, "sub")).FullName;
        File.WriteAllText(Path.Join(sub, "c.txt"), "gamma");
        ImmutableArray<FolderEntry> files = [Entry("a.txt", FileAttributes.Normal), Entry("b.txt", FileAttributes.Normal)];
        ImmutableArray<FolderEntry> entries = [.. files, Entry("sub", FileAttributes.Directory)];
        var target = Path.Join(work, "set.sha256");

        var stopped = await operations.StartCreateChecksums(new(new(work), entries, ChecksumKind.Sha256,
            new ChecksumLayout.Single(target)), new CancellationToken(canceled: true)).Completion;
        Require(stopped.Stopped && stopped.Outputs.IsEmpty && !File.Exists(target), "A Create stopped before its start must write nothing.");

        var created = await operations.StartCreateChecksums(new(new(work), entries, ChecksumKind.Sha256,
            new ChecksumLayout.Single(target)), token).Completion;
        Require(created is { Files: 3, Bytes: 14, Stopped: false, Issues.IsEmpty: true, Outputs: [{ Write: ChecksumWrite.Written }] },
            "A Create must read every selected file and the files below a selected folder.");
        Require(File.ReadAllLines(target) is [var first, var second, var third] &&
            first == $"{Sha256("alpha")} *a.txt" && second == $"{Sha256("beta")} *b.txt" && third == $@"{Sha256("gamma")} *sub\c.txt",
            "A SHA256 file must list each file in name order, relative to its own folder.");
        Require(!Directory.EnumerateFiles(work, "~syco-*").Any(), "A Create must not leave its temporary file.");

        var again = await operations.StartCreateChecksums(new(new(work), entries, ChecksumKind.Sha256,
            new ChecksumLayout.Single(target)), token).Completion;
        Require(again.Outputs is [{ Write: ChecksumWrite.Exists }], "A Create must not replace a checksum file unless the person chose to.");

        var verified = await operations.StartVerifyChecksums([new ChecksumSource.Listed(target)], token).Completion;
        Require(verified is { Matched: 3, Stopped: false, Checks.Length: 3 }, "Verify must match each file that Create listed.");

        var link = Path.Join(work, "back");
        LinkChecks.CreateJunction(link, work);
        try
        {
            var linked = await operations.StartCreateChecksums(new(new(work),
                [Entry("back", FileAttributes.Directory | FileAttributes.ReparsePoint)], ChecksumKind.Sha256,
                new ChecksumLayout.Single(Path.Join(work, "linked.sha256"))), token).Completion;
            Require(linked is { Files: 0, Issues: [{ Outcome: ChecksumOutcome.FolderLink, Path: var left }] } && left == link,
                "A Create must not follow a link to a folder, and must say that it left it out.");
        }
        finally
        {
            Directory.Delete(link);
        }

        File.WriteAllText(Path.Join(work, "b.txt"), "changed");
        File.Delete(Path.Join(sub, "c.txt"));
        using (File.Open(Path.Join(work, "a.txt"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            verified = await operations.StartVerifyChecksums([new ChecksumSource.Listed(target)], token).Completion;
        }
        Require(verified.Checks is
            [
                { Outcome: ChecksumOutcome.ReadFailed, Line: 1 },
                { Outcome: ChecksumOutcome.Mismatch, Kind: ChecksumKind.Sha256, Line: 2 },
                { Outcome: ChecksumOutcome.Missing, Line: 3 }
            ], "One unreadable file must not hide the outcomes of the others.");

        var replaced = await operations.StartCreateChecksums(new(new(work), files, ChecksumKind.Sha256,
            new ChecksumLayout.Single(target)) { ReplaceExisting = true }, token).Completion;
        Require(replaced.Outputs is [{ Write: ChecksumWrite.Written }] && File.ReadAllLines(target).Length == 2,
            "A confirmed Create must replace the checksum file.");

        var each = await operations.StartCreateChecksums(new(new(work), files, ChecksumKind.Crc32,
            new ChecksumLayout.EachFile(work, AppendExtension: false)) { UnixFormat = true }, token).Completion;
        var crc = Path.Join(work, "b.sfv");
        Require(each.Outputs.Length == 2 && File.ReadAllText(crc) == $"b.txt {Hex(ChecksumKind.Crc32, "changed"u8).ToUpperInvariant()}\n",
            "An SFV file for each file must name the file before its upper-case CRC.");
        verified = await operations.StartVerifyChecksums([new ChecksumSource.Listed(crc)], token).Completion;
        Require(verified.Matched == 1, "Verify must read the SFV file that Create wrote.");

        static FolderEntry Entry(string name, FileAttributes attributes) => new(name, attributes, null, null);
    }

    private static async Task CheckSingleSourcesAsync(FileOperations operations, string root, CancellationToken token)
    {
        var work = Directory.CreateDirectory(Path.Join(root, "single")).FullName;
        var content = "named"u8.ToArray();
        var named = Path.Join(work, $"ep[{Hex(ChecksumKind.Crc32, content).ToUpperInvariant()}].bin");
        File.WriteAllBytes(named, content);
        var plain = Path.Join(work, "plain.bin");
        File.WriteAllBytes(plain, content);
        var blake3 = Hex(ChecksumKind.Blake3, content);

        var verified = await operations.StartVerifyChecksums(
        [
            new ChecksumSource.InName(named),
            new ChecksumSource.InName(plain),
            new ChecksumSource.Typed(plain, $" {blake3.ToUpperInvariant()} ", [ChecksumKind.Sha256, ChecksumKind.Blake3]),
            new ChecksumSource.Typed(plain, new string('0', 64), [ChecksumKind.Sha256])
        ], token).Completion;
        Require(verified.Checks is
            [
                { Outcome: ChecksumOutcome.Match, Kind: ChecksumKind.Crc32 },
                { Outcome: ChecksumOutcome.Unreadable },
                { Outcome: ChecksumOutcome.Match, Kind: ChecksumKind.Blake3 },
                { Outcome: ChecksumOutcome.Mismatch }
            ], "A typed checksum must match any chosen kind of its length, and a name must hold a CRC in brackets.");
    }

    /// <summary>Linux tools write UTF-8 without a byte order mark; read as ANSI, a name like "café" is reported missing.</summary>
    private static async Task CheckUtf8WithoutMarkAsync(FileOperations operations, string root, CancellationToken token)
    {
        var work = Directory.CreateDirectory(Path.Join(root, "utf8")).FullName;
        File.WriteAllText(Path.Join(work, "café.txt"), "alpha");
        var listed = Path.Join(work, "linux.sha256");
        File.WriteAllText(listed, $"{Sha256("alpha")}  café.txt\n", new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

        var verified = await operations.StartVerifyChecksums([new ChecksumSource.Listed(listed)], token).Completion;
        Require(verified is { Matched: 1, Checks: [{ Outcome: ChecksumOutcome.Match }] },
            "Verify must read a checksum file without a byte order mark as UTF-8 when all of it is valid UTF-8.");
    }

    /// <summary>Checksums of search results in several folders list each file by its path below the checksum file's folder,
    /// so files of one name in two folders both get a line, and Verify reads checksum files of several folders at once.</summary>
    private static async Task CheckSeveralFoldersAsync(FileOperations operations, string root, CancellationToken token)
    {
        var work = Directory.CreateDirectory(Path.Join(root, "several")).FullName;
        var one = Directory.CreateDirectory(Path.Join(work, "one")).FullName;
        var deep = Directory.CreateDirectory(Path.Join(work, "two", "deep")).FullName;
        File.WriteAllText(Path.Join(one, "a.txt"), "alpha");
        File.WriteAllText(Path.Join(deep, "a.txt"), "beta");
        ImmutableArray<FolderEntry> file = [new("a.txt", FileAttributes.Normal, null, null)];
        ImmutableArray<SourceFolder> folders = [new(new(one), file), new(new(deep), file)];
        var target = Path.Join(work, "several.sha256");

        var created = await operations.StartCreateChecksums(new(folders, ChecksumKind.Sha256, new ChecksumLayout.Single(target)),
            token).Completion;
        Require(created is { Files: 2, Issues.IsEmpty: true, Outputs: [{ Write: ChecksumWrite.Written }] } &&
            File.ReadAllLines(target) is [var first, var second] &&
            first == $@"{Sha256("alpha")} *one\a.txt" && second == $@"{Sha256("beta")} *two\deep\a.txt",
            "Checksums of files in several folders must list each file by its path below the checksum file's folder.");

        var each = await operations.StartCreateChecksums(new(folders, ChecksumKind.Sha256, new ChecksumLayout.EachFolder()),
            token).Completion;
        Require(each.Outputs.Length == 2, "A checksum file for each folder must be written in each folder of the selection.");
        var verified = await operations.StartVerifyChecksums(
            [.. each.Outputs.Select(static output => new ChecksumSource.Listed(output.Path))], token).Completion;
        Require(verified is { Matched: 2, Checks.Length: 2 }, "Verify of checksum files in several folders must check each.");

        foreach (var output in new[] { work, Path.Join(root, "several-out") })
        {
            var own = await operations.StartCreateChecksums(new(folders, ChecksumKind.Md5,
                new ChecksumLayout.EachFile(output, AppendExtension: true)), token).Completion;
            Require(own.Outputs is [{ Write: ChecksumWrite.Written } left, { Write: ChecksumWrite.Written } right] &&
                left.Path == Path.Join(output, @"one\a.txt.md5") && right.Path == Path.Join(output, @"two\deep\a.txt.md5"),
                "Two files of one name in different folders must each get their checksum file.");
            verified = await operations.StartVerifyChecksums(
                [.. own.Outputs.Select(static written => new ChecksumSource.Listed(written.Path))], token).Completion;
            Require(verified is { Matched: 2, Checks.Length: 2 }, "Verify must find each file from its own checksum file.");
        }
    }

    private static string Hex(ChecksumKind kind, ReadOnlySpan<byte> data)
    {
        using var hasher = kind.CreateHasher();
        hasher.Append(data);
        return Convert.ToHexStringLower(hasher.Finish());
    }

    private static string Sha256(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
