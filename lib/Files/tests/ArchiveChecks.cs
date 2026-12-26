using System.Collections.Immutable;
using System.Formats.Tar;
using System.IO.Compression;
using System.Text;
using Syno.Files;

internal static class ArchiveChecks
{
    private static readonly DateTimeOffset Stamp = new(2020, 1, 2, 3, 4, 5, TimeSpan.Zero);

    internal static async Task RunAsync()
    {
        CheckMappedPaths();
        var root = Directory.CreateTempSubdirectory("pSyCo-Archives-");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var operations = new FileOperations();
        try
        {
            var archives = new Archives();
            var tar = Path.Join(root.FullName, "sample.tar");
            WriteSample(tar);

            var opened = await OpenAsync(archives, tar, deadline.Token);
            Check(opened is { Format: ArchiveFormat.Tar, Failure: null, Count: 9 } &&
                  opened.RenamedEntries.Select(entry => entry.Path).Order(StringComparer.Ordinal)
                      .SequenceEqual([@"__\escape.txt", @"abs\c.txt", "bad_name.txt", "drive.txt"]),
                "The TAR catalog lost an entry or kept an unsafe stored path.");
            await using (var top = await opened.ListAsync("", deadline.Token))
            {
                var page = top.ReadPage(0, FolderListing.PageLimit);
                Check(top.Source == ListingSource.Archive && page.Completeness == ListingCompleteness.Complete &&
                      Names(page).SequenceEqual(["abs", "deep", "docs", "__", "b.txt", "bad_name.txt", "drive.txt", "link"]),
                    "The archive root did not list folders first, implicit folders, safe names and the link.");
                Check(page.Rows.Span.ToArray().Single(row => row.Entry.Name == "b.txt").Entry is { Size: 2, IsDirectory: false },
                    "An archive file lost its stored size.");
            }
            await using (var deep = await opened.ListAsync(@"deep\x\", deadline.Token))
                Check(deep.Folder == Path.Join(tar, @"deep\x") && Names(deep.ReadPage(0, 10)).SequenceEqual(["y.txt"]),
                    "A folder made only by a file's stored path did not list.");
            await using (var missing = await opened.ListAsync("missing", deadline.Token))
                Check(missing is { Completeness: ListingCompleteness.Unavailable, Failure: DirectoryNotFoundException },
                    "A folder the archive does not hold listed as empty.");

            CheckExtraction(opened, root.FullName, deadline.Token);
            await CheckExtractOperationAsync(operations, opened, root.FullName, deadline.Token);
            await CheckMaskAsync(operations, opened, root.FullName, deadline.Token);
            await CheckViewCopyAsync(opened, root.FullName, deadline.Token);
            await CheckExtractRecoveryAsync(opened, root.FullName, deadline.Token);
            await CheckMaskedRecoveryAsync(opened, root.FullName, deadline.Token);
            await CheckNestedAsync(operations, archives, tar, root.FullName, deadline.Token);

            var tgz = Path.Join(root.FullName, "sample.tgz");
            await using (var output = File.Create(tgz))
            await using (var packed = new GZipStream(output, CompressionLevel.Fastest))
            await using (var input = File.OpenRead(tar))
                await input.CopyToAsync(packed, deadline.Token);
            Check(await OpenAsync(archives, tgz, deadline.Token) is { Format: ArchiveFormat.TarGzip, Failure: null, Count: 9 },
                "The TGZ module did not read the same catalog as the TAR.");

            // An odd length never ends on a TAR block boundary, so the reader meets the damage.
            var bytes = await File.ReadAllBytesAsync(tar, deadline.Token);
            var cut = Path.Join(root.FullName, "cut.tar");
            await File.WriteAllBytesAsync(cut, bytes.AsMemory(0, bytes.Length / 2 | 1).ToArray(), deadline.Token);
            var damaged = await OpenAsync(archives, cut, deadline.Token);
            await using (var partial = await damaged.ListAsync("", deadline.Token))
                Check(damaged is { Failure: not null, Count: > 0 and < 9 } && partial.Completeness == ListingCompleteness.Incomplete,
                    "A cut-off TAR hid the entries read before the damage or claimed a complete listing.");

            var text = Path.Join(root.FullName, "notes.tar");
            await File.WriteAllTextAsync(text, new string('x', 2048), deadline.Token);
            var gzipText = Path.Join(root.FullName, "notes.gz");
            await using (var output = File.Create(gzipText))
            await using (var packed = new GZipStream(output, CompressionLevel.Fastest))
                await packed.WriteAsync(Encoding.ASCII.GetBytes(new string('y', 2048)), deadline.Token);
            Check(await archives.OpenAsync(text, cancellationToken: deadline.Token) is ArchiveOpening.NotArchive &&
                  await archives.OpenAsync(gzipText, cancellationToken: deadline.Token) is ArchiveOpening.NotArchive &&
                  await archives.OpenAsync(Path.Join(root.FullName, "absent.tar"), cancellationToken: deadline.Token)
                      is ArchiveOpening.Failed { Error: FileNotFoundException },
                "A file that is not an archive, or a missing file, opened as an archive.");

            await CheckCreationAsync(operations, archives, root.FullName, deadline.Token);
            await CheckUnpackSeveralAsync(operations, archives, root.FullName, deadline.Token);
            await CheckContentDetectionAsync(archives, root.FullName, deadline.Token);
            await CheckFormatsAsync(archives, root.FullName, deadline.Token);
            await CheckTarLinksAsync(archives, root.FullName, deadline.Token);
            await CheckLargeEntryAsync(archives, root.FullName, deadline.Token);
            await CheckTestAsync(operations, archives, root.FullName, deadline.Token);
        }
        finally
        {
            await operations.ShutdownAsync();
            // A failed check can leave a read-only file, which would hide its message behind a failed delete.
            foreach (var file in root.EnumerateFiles("*", SearchOption.AllDirectories))
                file.Attributes = FileAttributes.Normal;
            root.Delete(recursive: true);
        }
        Console.WriteLine("PASS: TAR and TGZ catalogs, safe stored paths, archive folder listings, copy out with existing-file policies, questions and recovery, " +
            "copy out by mask and its recovery record, view copies, archives inside archives with their depth limit and copies, damaged archives, " +
            "ZIP, 7z and RAR reading with passwords and the stored CRC, ZIP, 7z, TAR and TGZ creation, separate archives and " +
            "several archives unpacked in one operation, a ZIP opened by its content, TAR and RAR links as " +
            "copies or text files, Stop inside a large TGZ entry, and Test of a good and a damaged ZIP and of a TGZ whose checksum differs.");
    }

    /// <summary>Test reads every file of a good ZIP without a problem, and names the one file whose stored bytes changed.</summary>
    private static async Task CheckTestAsync(FileOperations operations, Archives archives, string root, CancellationToken token)
    {
        var good = Path.Join(root, "test-good.zip");
        await using (var output = File.Create(good))
        using (var zip = new ZipArchive(output, ZipArchiveMode.Create))
        {
            foreach (var (name, text) in new[] { ("a.txt", "alpha alpha alpha"), ("docs/b.txt", "bravo-marker-bravo") })
            {
                await using var data = zip.CreateEntry(name, CompressionLevel.NoCompression).Open();
                await data.WriteAsync(Encoding.ASCII.GetBytes(text), token);
            }
        }
        var tested = await operations.StartTestArchive(await OpenAsync(archives, good, token), token).Completion.WaitAsync(token);
        Check(tested is { Files: 2, Unchecked: 0, Problems.IsEmpty: true, Stopped: false, Failure: null },
            "Test of a good ZIP reported a problem or left a file unread.");

        // Stored without compression, the file's bytes appear as they are, so one changed byte damages only that file.
        var bytes = await File.ReadAllBytesAsync(good, token);
        var marker = Encoding.ASCII.GetBytes("marker");
        var at = bytes.AsSpan().IndexOf(marker);
        Check(at > 0, "The test ZIP does not hold its file's bytes as they are.");
        bytes[at] ^= 0x20;
        var damaged = Path.Join(root, "test-damaged.zip");
        await File.WriteAllBytesAsync(damaged, bytes, token);
        var report = await operations.StartTestArchive(await OpenAsync(archives, damaged, token), token).Completion.WaitAsync(token);
        Check(report is { Files: 2, Stopped: false, Failure: null } &&
              report.Problems is [{ Path: @"docs\b.txt", Outcome: ExtractOutcome.Damaged or ExtractOutcome.ReadFailed }],
            "Test of a damaged ZIP did not name the damaged file, or named a good one.");

        // A TGZ stores one checksum, after all its data, so a damage there must not pass as checked.
        var tgz = Path.Join(root, "test.tgz");
        await using (var output = File.Create(tgz))
        await using (var packed = new GZipStream(output, CompressionLevel.Fastest))
        await using (var tar = new TarWriter(packed))
        {
            var entry = new PaxTarEntry(TarEntryType.RegularFile, "c.txt")
            {
                DataStream = new MemoryStream(Encoding.ASCII.GetBytes("charlie"))
            };
            await tar.WriteEntryAsync(entry, token);
        }
        var packedBytes = await File.ReadAllBytesAsync(tgz, token);
        packedBytes[^8] ^= 0xFF;
        await File.WriteAllBytesAsync(tgz, packedBytes, token);
        var trailer = await operations.StartTestArchive(await OpenAsync(archives, tgz, token), token).Completion.WaitAsync(token);
        Check(trailer is not { Failure: null, Problems.IsEmpty: true, Unchecked: 0 },
            "Test reported a TGZ whose checksum differs as checked and undamaged.");
    }

    // Made once with 7-Zip 26 and WinRAR 7 from docs/a.txt "alpha" and b.txt "bb", both dated 2020-01-02 03:04:05 UTC;
    // bzip2.zip also holds docs/long.txt (LongText) compressed with BZip2. "secret" is the password of the secret samples,
    // and secret.7z also encrypts its names.
    private static readonly Dictionary<string, string> Samples = new()
    {
        ["solid.7z"] = "N3q8ryccAASjgvKwbgAAAAAAAAAhAAAAAAAAAFk8OUYBAAZiYmFscGhhAAAAgTMHrg/Oha6S96Bt85fwn+Bzo/TAs07YT796FAHxMUPeVwK4at5ese8bg9R4pEnGDvyvuAIOmlCva2Qbk1LkUDF+c7DzjEQn8kAr5rDC4foMe/a35yZhA/f4Is7m/hzsABcGCwEJYwAHCwEAASMDAQEFXQAQAAAMgIoKAZTPO0oAAA==",
        ["secret.7z"] = "N3q8ryccAARKKcwXkAAAAAAAAAA+AAAAAAAAALKG1X9WGjO3wiUDLPVVLhdf8CqPSahbbaFlShCHAwKEKEJ/VtYeZBmbgaiXL1VvEYMEo1xBZVhgc7cngb0o6aKwmTffhae3J6cstmkhgDhhKvQ0L5LakVk1fVJXHwkl251BjpsKtPSupViQ3cRY7pJcluXCfT4Q8VLoOFCjhwDMU2dSdNqj0iywLQ8GSdpgqtAqRgwXBhABCYCAAAcLAQACJAbxBwESUw898p8n/migRo1Pd2WTiH86IwMBAQVdABAAAAEADICAgKoKAThNUQwAAA==",
        ["datapw.7z"] = "N3q8ryccAAQBLJaHkAAAAAAAAAAiAAAAAAAAAC555TY8jnvwGZ3iPCiEsojErCzTAACBMweuD87ysgwHsMPa919FiphISvhcMSGup76zhnh9CF2il3xPLvkFiAeKzOzgIEcqnyx8EtJhy0ld9Vqm7J60u5+3JGBTlvkeItPsarTz2TjJEXwIP5xdzZyuqLRL7quPEW2t/ql6ysQmmscnMK+TxVtIDmAxmxl3WV+aesAXBhABCYCAAAcLAQABIwMBAQVdABAAAAyAqgoBFJUTPAAA",
        ["secret.zip"] = "UEsDBBQAAQAAAIMAIlCuG661DgAAAAIAAAAFAAAAYi50eHTn28dlT80Z80bzmSSNKVBLAwQUAAAAAACDACJQAAAAAAAAAAAAAAAABQAAAGRvY3MvUEsDBBQAAQAAAIMAIlBqOeDQEQAAAAUAAAAKAAAAZG9jcy9hLnR4dBRHJ/FdGkO54psWZI25IypVUEsBAj8AFAABAAAAgwAiUK4brrUOAAAAAgAAAAUAJAAAAAAAAAAgAAAAAAAAAGIudHh0CgAgAAAAAAABABgAgADEShnB1QEAAAAAAAAAAAAAAAAAAAAAUEsBAj8AFAAAAAAAgwAiUAAAAAAAAAAAAAAAAAUAJAAAAAAAAAAQAAAAMQAAAGRvY3MvCgAgAAAAAAABABgAgADEShnB1QEAAAAAAAAAAAAAAAAAAAAAUEsBAj8AFAABAAAAgwAiUGo54NARAAAABQAAAAoAJAAAAAAAAAAgAAAAVAAAAGRvY3MvYS50eHQKACAAAAAAAAEAGACAAMRKGcHVAQAAAAAAAAAAAAAAAAAAAABQSwUGAAAAAAMAAwAKAQAAjQAAAAAA",
        ["bzip2.zip"] = "UEsDBAoAAAAAAIMAIlCuG661AgAAAAIAAAAFAAAAYi50eHRiYlBLAwQUAAAAAAC2AYZdAAAAAAAAAAAAAAAABQAAAGRvY3MvUEsDBAoAAAAAAIMAIlBqOeDQBQAAAAUAAAAKAAAAZG9jcy9hLnR4dGFscGhhUEsDBC4AAAAMALYBhl3QORcbNgIAACIzAAANAAAAZG9jcy9sb25nLnR4dEJaaDkxQVkmU1muiKDGABAxWYAAEkAAf+A7J9xAUAQegD3mqKFOAqnmjU3+pVU0NAAFAAAADCEf6qFKf/pVUAAYFR/qUD8qAABgpUp6kHqAwGjRgItgi4hFyCLgEXD5wwnw9vj8vn79ZAPDQCxQHA2DYOBQFjQDwyAdYADxhoB1kA8NALFAcDYNg4FAWNAPDIB1gALYKA6yAeGgFigOBsGwcCgLGgHhkA6wAHA2DYOBQFjQDwyAdYAD2xjGPWMeveTEkkk+DrIB4aA5znOc73utaAAAAAAAAUSiEkkm25NtttK6akkk73ve9ySKumjdXTRurpo3V00bq6aN1dNG6umjdXTRurpo3V1nOa5kkkdYASSTEkknOc5znYax6xWarWPWDbVXRtqro21V0baq6NtVdG2qujVZx6xVarOPWJve9SSSPDIB1gCXfve9J9Jqro21V0baq6C7oLugu6C7oLugu6C7rOc5jMzMnpJuSSSfJNSST2e973pJ9AAAAAVVVVVN73JuSRwKAsaC7l3dj4AAAAABnOczM7mZOSSTkkk7JIknvez3vSTwAAAAAGc5zMzPZkSSSdkk5JJOSe972e9JOgAAAAAZzm5JJ5GgFigOLu7uWN1VVVVVAAAADmtZ3vczMz5JuSSSekiSSTve97358+YAAAADOc4xnO4IuYRYCLsEXUIvARcgi7hFsEW8ItQi1CLeEWgRaBF3CLwEWwRaBFqEXkIvcItwRehdyRThQkK6IoMYUEsBAj8ACgAAAAAAgwAiUK4brrUCAAAAAgAAAAUAJAAAAAAAAAAgAAAAAAAAAGIudHh0CgAgAAAAAAABABgAgADEShnB1QEAAAAAAAAAAAAAAAAAAAAAUEsBAj8AFAAAAAAAtgGGXQAAAAAAAAAAAAAAAAUAJAAAAAAAAAAQAAAAJQAAAGRvY3MvCgAgAAAAAAABABgAD7FFzC+F3QEAAAAAAAAAAAAAAAAAAAAAUEsBAj8ACgAAAAAAgwAiUGo54NAFAAAABQAAAAoAJAAAAAAAAAAgAAAASAAAAGRvY3MvYS50eHQKACAAAAAAAAEAGACAAMRKGcHVAQAAAAAAAAAAAAAAAAAAAABQSwECPwAuAAAADAC2AYZd0DkXGzYCAAAiMwAADQAkAAAAAAAAACAAAAB1AAAAZG9jcy9sb25nLnR4dAoAIAAAAAAAAQAYAAXYRcwvhd0BAAAAAAAAAAAAAAAAAAAAAFBLBQYAAAAABAAEAGkBAADWAgAAAAA=",
        ["plain.rar"] = "UmFyIRoHAQAzkrXlCgEFBgAFAQGAgAD3C8dCJgIDC4UABIUAIGo54NCAAAAKZG9jcy9hLnR4dAoDAoAAxEoZwdUBYWxwaGEACcExIQIDC4IABIIAIK4brrWAAAAFYi50eHQKAwKAAMRKGcHVAWJigmNTYBoCAwsAAQAQgAAABGRvY3MKAwKAAMRKGcHVAR13VlEDBQQA",
        // Made with 7-Zip 26 (-snl) and WinRAR 7 (-ol) from docs/target.txt "target in docs", sub/inner.txt, top.txt and
        // the Windows symbolic links docs/link-to-file -> target.txt and docs/link-to-dir -> ..\sub.
        ["links.7z"] = "N3q8ryccAAQ0PCj3AwEAAAAAAAAiAAAAAAAAAIID+RbgAF4AQl0ABgAx9U740OK1g/0Pg28PB3yITeJ+dBs5mJoI2LGZpv4uUEM3NTazaUso39sjxHoX3+bBQAhNf8aJFTCNmpN6SZAAAAAAgTMHrg/SdAR9QMCQ0v99aU2JR7V5FrteE5N24z1C7tK+AMHwxCHj3IdoyV2mK+nkQUCzM/ViAbeCI380zRIJeqNT68EYaB46bHeur2v/lrIjrzEHSti6wwGWIPx/AZ7csFcn0EmFfJhv6A2sizThyhEXoIdG1KyTpwebgnGyyZuqZbKI7beFoeRps9FL39DgdXDFEgM8b5DT+Xyuj8YiErsYE8keSwt1j6nLVEDSmnicYcd+mtVLFwZKAQmAuQAHCwEAASMDAQEFXQAQAAAMgUIKAb0BLG8AAA==",
        ["links.rar"] = "UmFyIRoHAQAzkrXlCgEFBgAFAQGAgABsnbo8OwIDGgAEAKAIAAAAAIAAABFkb2NzL2xpbmstdG8tZmlsZQoDAlyXoyk2hd0BDgUCAAp0YXJnZXQudHh0raZTMSsCAwuOAASOACCaWXa+gAAAD2RvY3MvdGFyZ2V0LnR4dAoDAiovJDY2hd0BdGFyZ2V0IGluIGRvY3OvBN/9KQIDC4wABIwAIN8RFjqAAAANc3ViL2lubmVyLnR4dAoDAtJWJDY2hd0BaW5uZXIgaW4gc3Vi0vb0wSMCAwuJAASJACBz2oH1gAAAB3RvcC50eHQKAwICfiQ2NoXdAXRvcCBsZXZlbP243rQyAgMWAAEAkAiAAAAQZG9jcy9saW5rLXRvLWRpcgoDAugLpSk2hd0BCgUCAQYuLi9zdWIE8bTBGgIDCwABABCAAAAEZG9jcwoDAkgbJDY2hd0BxJ28LxkCAwsAAQAQgAAAA3N1YgoDAtJWJDY2hd0BHXdWUQMFBAA=",
        // Made with WinRAR 7 (-oh -oi) from docs/a.txt, its hard link docs/hard.txt and top.txt, all "same content here".
        // WinRAR stored top.txt as a file, not as a file copy.
        ["hardlink.rar"] = "UmFyIRoHAQAzkrXlCgEFBgAFAQGAgABx3NcxJgIDC5EABJEAIC4+9hCAAAAKZG9jcy9hLnR4dAoDAun7/8A7hd0Bc2FtZSBjb250ZW50IGhlcmUeIcrtNgIDGgAEESAAAAAAgAAADWRvY3MvaGFyZC50eHQKAwLp+//AO4XdAQ4FBAAKZG9jcy9hLnR4dK8mj/QjAgMLkQAEkQAgLj72EIAAAAd0b3AudHh0CgMC6fv/wDuF3QFzYW1lIGNvbnRlbnQgaGVyZSZyv8IaAgMLAAEAEIAAAARkb2NzCgMCUwQJwTuF3QEdd1ZRAwUEAA==",
        ["secret.rar"] ="UmFyIRoHAQAzkrXlCgEFBgAFAQGAgAAoG1tHVwIDPJAABIUAINILTRiAAwAKZG9jcy9hLnR4dDABAAMPDIJaJ7ISUfT7WdG5+kzEVzeOG1PrzMmNY2R0v73ruficoWWQn9tTGPgBQY4KAwKAAMRKGcHVAZyFwgXQub4xMp/UB524iQTLC2yxUgIDPJAABIIAIE5gyb+AAwAFYi50eHQwAQADDwyCWieyElH0+1nRufpMxFc+w46+3H/+W0hG75pA9fIlnKFlkJ/bUxj4AUGOCgMCgADEShnB1QFe5mxGRdnysJ4/MYYczl3KgmNTYBoCAwsAAQAQgAAABGRvY3MKAwKAAMRKGcHVAR13VlEDBQQA",
    };

    private static string LongText => string.Concat(Enumerable.Range(0, 400).Select(static line => $"line {line} of a compressible text\r\n"));

    /// <summary>ZIP, 7z and RAR as folders: listing, copy out, passwords and the stored CRC.</summary>
    private static async Task CheckFormatsAsync(Archives archives, string root, CancellationToken token)
    {
        var folder = Directory.CreateDirectory(Path.Join(root, "formats")).FullName;
        string Sample(string name)
        {
            var path = Path.Join(folder, name);
            File.WriteAllBytes(path, Convert.FromBase64String(Samples[name]));
            return path;
        }

        foreach (var (name, format, password) in new (string, ArchiveFormat, string?)[]
                 {
                     ("solid.7z", ArchiveFormat.SevenZip, null), ("plain.rar", ArchiveFormat.Rar, null), ("bzip2.zip", ArchiveFormat.Zip, null),
                     ("secret.7z", ArchiveFormat.SevenZip, "secret"), ("datapw.7z", ArchiveFormat.SevenZip, "secret"),
                     ("secret.zip", ArchiveFormat.Zip, "secret"), ("secret.rar", ArchiveFormat.Rar, "secret")
                 })
        {
            var path = Sample(name);
            if (password is not null)
                Check(await archives.OpenAsync(path, cancellationToken: token) is ArchiveOpening.NeedsPassword &&
                      await archives.OpenAsync(path, "wrong", token) is ArchiveOpening.WrongPassword,
                    $"{name} opened without its password, or took a wrong one.");
            var opened = await archives.OpenAsync(path, password, token) is ArchiveOpening.Opened { Archive: var archive }
                ? archive : throw new InvalidOperationException($"{name} did not open.");
            await using (var top = await opened.ListAsync("", token))
                Check(opened is { Failure: null } && opened.Format == format &&
                      Names(top.ReadPage(0, FolderListing.PageLimit)).SequenceEqual(["docs", "b.txt"]),
                    $"{name} did not list its folder and its file, or named another format.");

            var into = Directory.CreateDirectory(Path.Join(folder, name + "-out")).FullName;
            using var destination = ((EntryOpen.Opened)EntryHandle.OpenParent(into, EntryAccess.Traverse)).Entry;
            var report = opened.Extract("", ["docs", "b.txt"], destination, ExistingFiles.Skip, null, null, token);
            Check(report is { Stopped: false, Failure: null } && report.Items.All(item => item.Outcome is ExtractOutcome.Written) &&
                  File.ReadAllText(Path.Join(into, @"docs\a.txt")) == "alpha" && File.ReadAllText(Path.Join(into, "b.txt")) == "bb" &&
                  (name != "bzip2.zip" || File.ReadAllText(Path.Join(into, @"docs\long.txt")) == LongText),
                $"{name} did not copy out its files with their data. Stopped: {report.Stopped}; failure: {report.Failure}; " +
                $"items: {string.Join("; ", report.Items.Select(static item => $"{item.Path} {item.Outcome}"))}.");
        }

        // From 7z, Total Commander 11.58 writes a file link as the link record 7-Zip stored, and a folder link as a
        // folder; so does pSyCo (plan, Stage 6). RAR links are written as TAR links are: a text file that names the
        // target, here because links.rar stores the file link before its target.
        var links = new Dictionary<string, Func<string, bool>>
        {
            ["links.7z"] = into => new FileInfo(Path.Join(into, @"docs\link-to-file")).Length == 60 &&
                Directory.Exists(Path.Join(into, @"docs\link-to-dir")),
            ["links.rar"] = into => File.ReadAllText(Path.Join(into, @"docs\link-to-file")) == "Link: target.txt" &&
                File.ReadAllText(Path.Join(into, @"docs\link-to-dir")) == @"Link: ..\sub"
        };
        foreach (var (name, written) in links)
        {
            var archive = await OpenAsync(archives, Sample(name), token);
            var into = Directory.CreateDirectory(Path.Join(root, "links-" + name)).FullName;
            using (var destination = ((EntryOpen.Opened)EntryHandle.OpenParent(into, EntryAccess.Traverse)).Entry)
                Check(archive.Extract("", ["docs", "sub", "top.txt"], destination, ExistingFiles.Skip, null, null, token)
                        .Items.All(item => item.Outcome is ExtractOutcome.Written),
                    $"An entry of {name} was not written.");
            Check(written(into) && File.ReadAllText(Path.Join(into, @"docs\target.txt")) == "target in docs",
                $"The links of {name} were not written as expected.");
        }

        // A RAR hard link names its target from the archive's root. A target written before it gets a copy.
        var hardLinks = await OpenAsync(archives, Sample("hardlink.rar"), token);
        var copied = Directory.CreateDirectory(Path.Join(root, "links-hardlink.rar")).FullName;
        using (var destination = ((EntryOpen.Opened)EntryHandle.OpenParent(copied, EntryAccess.Traverse)).Entry)
            Check(hardLinks.Extract("", ["docs"], destination, ExistingFiles.Skip, null, null, token)
                    .Items.All(item => item.Outcome is ExtractOutcome.Written) &&
                  File.ReadAllText(Path.Join(copied, @"docs\hard.txt")) == "same content here",
                "A RAR hard link to a file written before it did not get a copy of that file.");

        // A download cut off before the central directory still lists and gives out what arrived.
        var whole = await File.ReadAllBytesAsync(Sample("bzip2.zip"), token);
        var cut = Path.Join(folder, "cut.zip");
        await File.WriteAllBytesAsync(cut, whole.AsMemory(0, whole.Length - 200).ToArray(), token);
        var partial = await OpenAsync(archives, cut, token);
        Check(partial is { Failure: not null, Count: > 0 }, "A ZIP cut off before its central directory hid the entries that arrived.");

        // One damaged record of the central directory, whose end record is whole.
        var damagedDirectory = Path.Join(folder, "damaged-directory.zip");
        using (var zip = ZipFile.Open(damagedDirectory, ZipArchiveMode.Create))
        await using (var data = zip.CreateEntry("held.txt", CompressionLevel.NoCompression).Open())
            await data.WriteAsync("held"u8.ToArray(), token);
        var directory = await File.ReadAllBytesAsync(damagedDirectory, token);
        directory[directory.AsSpan().IndexOf("PK\u0001\u0002"u8)] = 0;
        await File.WriteAllBytesAsync(damagedDirectory, directory, token);
        var recovered = await OpenAsync(archives, damagedDirectory, token);
        Check(recovered is { Failure: not null, Count: > 0 }, "A ZIP with a damaged central directory hid the entries that it holds.");

        // .NET and SharpCompress check no CRC themselves (measured), so copy out must find the damage.
        var damaged = Path.Join(folder, "damaged.zip");
        var payload = new byte[300_000];
        new Random(7).NextBytes(payload);
        using (var zip = ZipFile.Open(damaged, ZipArchiveMode.Create))
        await using (var data = zip.CreateEntry("random.bin", CompressionLevel.NoCompression).Open())
            await data.WriteAsync(payload, token);
        var bytes = await File.ReadAllBytesAsync(damaged, token);
        bytes[1000] ^= 0xFF;
        await File.WriteAllBytesAsync(damaged, bytes, token);
        var broken = await OpenAsync(archives, damaged, token);
        var target = Directory.CreateDirectory(Path.Join(folder, "damaged-out")).FullName;
        using (var destination = ((EntryOpen.Opened)EntryHandle.OpenParent(target, EntryAccess.Traverse)).Entry)
            Check(broken.Extract("", ["random.bin"], destination, ExistingFiles.Skip, null, null, token).Items
                      is [{ Outcome: ExtractOutcome.Damaged }] && !Directory.EnumerateFileSystemEntries(target).Any(),
                "Copy out kept a file whose data does not match the stored CRC.");
    }

    private static void CheckMappedPaths()
    {
        Check(ArchiveCatalog.MapPath("a/./b", out var plain) == @"a\b" && !plain &&
              ArchiveCatalog.MapPath(@"\\server\share\x", out var rooted) == @"server\share\x" && rooted &&
              ArchiveCatalog.MapPath("a/../../b", out var climbing) == @"a\__\__\b" && climbing &&
              ArchiveCatalog.MapPath("dir/", out var folder) == "dir" && !folder,
            "A stored path was mapped outside the archive folder or changed without need.");
    }

    private static void CheckExtraction(OpenedArchive archive, string root, CancellationToken token)
    {
        var target = Directory.CreateDirectory(Path.Join(root, "out")).FullName;
        using (var destination = ((EntryOpen.Opened)EntryHandle.OpenParent(target, EntryAccess.Traverse)).Entry)
        {
            long bytes = 0;
            var report = archive.Extract("", ["docs", "b.txt", "__", "deep", "link"], destination, ExistingFiles.Skip, null,
                (_, count) => bytes += count, token);
            // The link names b.txt, which this pass wrote before it, so it gets a copy, as in Total Commander.
            Check(report is { Stopped: false, Failure: null } && bytes == "alphabbeybb".Length &&
                  report.Items.Count(item => item.Outcome is ExtractOutcome.Written) == 5 &&
                  File.ReadAllText(Path.Join(target, "link")) == "bb" &&
                  File.ReadAllText(Path.Join(target, @"docs\a.txt")) == "alpha" &&
                  File.ReadAllText(Path.Join(target, @"__\escape.txt")) == "e" &&
                  File.ReadAllText(Path.Join(target, @"deep\x\y.txt")) == "y" &&
                  !File.Exists(Path.Join(root, "escape.txt")) && !File.Exists(Path.Join(target, "drive.txt")) &&
                  File.GetLastWriteTimeUtc(Path.Join(target, "b.txt")) == Stamp.UtcDateTime,
                "Copy out lost a selected entry, wrote outside the destination, took an unselected one or lost the stored time.");

            // The existing b.txt is newer and of another size than the stored one.
            var existing = Path.Join(target, "b.txt");
            File.WriteAllText(existing, "kept");
            ExtractOutcome Again(ExistingFiles policy) =>
                archive.Extract("", ["b.txt"], destination, policy, null, null, token).Items.Single().Outcome;
            Check(Again(ExistingFiles.Skip) is ExtractOutcome.Skipped && Again(ExistingFiles.Ask) is ExtractOutcome.NameInUse &&
                  Again(ExistingFiles.UpdateNewer) is ExtractOutcome.Skipped && File.ReadAllText(existing) == "kept",
                "Copy out replaced a file that Skip, Ask or Update newer keeps.");
            Check(Again(ExistingFiles.KeepBoth) is ExtractOutcome.Written { Name: "b (2).txt" } &&
                  File.ReadAllText(Path.Join(target, "b (2).txt")) == "bb" && File.ReadAllText(existing) == "kept",
                "Keep both did not write the entry under a numbered name.");
            File.SetAttributes(existing, FileAttributes.ReadOnly);
            Check(Again(ExistingFiles.UpdateChanged) is ExtractOutcome.NameInUse && File.ReadAllText(existing) == "kept",
                "Copy out replaced a read-only file without asking.");
            File.SetAttributes(existing, FileAttributes.Normal);
            Check(Again(ExistingFiles.UpdateChanged) is ExtractOutcome.Written { Name: "b.txt" } && File.ReadAllText(existing) == "bb" &&
                  Again(ExistingFiles.UpdateChanged) is ExtractOutcome.AlreadyCurrent,
                "Update changed did not replace a changed file, or wrote a file that is already current.");

            using var stopped = new CancellationTokenSource();
            stopped.Cancel();
            Check(archive.Extract("", ["docs"], destination, ExistingFiles.Skip, null, null, stopped.Token) is { Stopped: true, Items.IsEmpty: true },
                "Stop before the first entry still copied out.");
            Check(!Directory.EnumerateFiles(target, "~syco-*", SearchOption.AllDirectories).Any(),
                "Copy out left a temporary file behind.");
        }

        var single = Directory.CreateDirectory(Path.Join(root, "single")).FullName;
        using var into = ((EntryOpen.Opened)EntryHandle.OpenParent(single, EntryAccess.Traverse)).Entry;
        Check(archive.Extract(@"deep\x", ["y.txt"], into, ExistingFiles.Skip, null, null, token).Items
                  is [{ Path: "y.txt", Outcome: ExtractOutcome.Written }] &&
              File.ReadAllText(Path.Join(single, "y.txt")) == "y",
            "Copy out from an inner archive folder kept the folder path or missed the file.");
    }

    private static async Task CheckViewCopyAsync(OpenedArchive archive, string root, CancellationToken token)
    {
        var views = Path.Join(root, "views");
        var copy = await archive.ExtractForViewAsync(@"docs\a.txt", views, cancellationToken: token);
        Check(copy.File is { } file && Path.GetFileName(file) == "a.txt" && File.ReadAllText(file) == "alpha" &&
              Path.GetDirectoryName(Path.GetDirectoryName(file)) == Path.GetFullPath(views),
            "A file of the archive was not written for viewing under its own name in its own view folder.");
        copy.Remove();
        Check(!Directory.EnumerateFileSystemEntries(views).Any(), "Removing a view copy left its folder.");

        // Alone, the link's target is not written first, so the link is the text that names it.
        var link = await archive.ExtractForViewAsync("link", views, cancellationToken: token);
        Check(link.File is { } text && File.ReadAllText(text) == "Link: b.txt",
            "A link alone was not written for viewing as the text that names its target.");
        link.Remove();
        try
        {
            await archive.ExtractForViewAsync("docs", views, cancellationToken: token);
            Check(false, "A folder of the archive was written for viewing.");
        }
        catch (FileNotFoundException)
        {
        }
    }

    private static async Task CheckExtractOperationAsync(FileOperations operations, OpenedArchive archive, string root,
        CancellationToken token)
    {
        var target = Directory.CreateDirectory(Path.Join(root, "scheduled")).FullName;
        var operation = operations.StartExtract([new(archive, "", ["docs", "deep"], target, ExistingFiles.Skip)], token);
        var report = (await operation.Completion).Single().Report;
        Check(report is { Stopped: false, Failure: null, Items: [_, _] } &&
              report.Items.All(item => item.Outcome is ExtractOutcome.Written) &&
              operation.ReadProgress() is { Ended: true, Progress: { Files: 2, Bytes: 6 } } &&
              File.ReadAllText(Path.Join(target, @"deep\x\y.txt")) == "y",
            "A scheduled copy out lost an entry or reported other progress than it wrote.");

        var missing = (await operations.StartExtract([new(archive, "", ["docs"], Path.Join(root, "absent"), ExistingFiles.Skip)], token)
            .Completion).Single().Report;
        Check(missing is { Failure: not null, Items.IsEmpty: true }, "A copy out into a missing folder did not report why it wrote nothing.");
        var stopped = (await operations.StartExtract([new(archive, "", ["docs"], target, ExistingFiles.Skip)],
            new CancellationToken(canceled: true)).Completion).Single().Report;
        Check(stopped is { Stopped: true, Items.IsEmpty: true }, "A copy out stopped before its start still wrote.");

        // The scheduled copy out asks: about every file under Ask, and about a read-only file under any policy.
        var asked = Directory.CreateDirectory(Path.Join(root, "asked")).FullName;
        Directory.CreateDirectory(Path.Join(asked, "docs"));
        var plain = Path.Join(asked, "b.txt");
        var held = Path.Join(asked, @"docs\a.txt");
        File.WriteAllText(plain, "kept");
        File.WriteAllText(held, "old");
        File.SetAttributes(held, FileAttributes.ReadOnly);
        var run = operations.StartExtract([new(archive, "", ["b.txt", "docs"], asked, ExistingFiles.Ask)], token);
        var questions = await QuestionsAsync(run, 2, token);
        var first = questions.Values.Single(question => question.Destination == plain);
        var second = questions.Values.Single(question => question.Destination == held);
        Check(first is { Reason: TransferConflict.Replacement, CanReplace: true, ProtectedAttributes: 0 } &&
              second.ProtectedAttributes == FileAttributes.ReadOnly && first.Source == Path.Join(archive.Path, "b.txt"),
            "Copy out did not ask about a file of the same name, or did not name the read-only attribute.");
        Check(run.Answer(first.QuestionId, TransferDecision.KeepBoth) && run.Answer(second.QuestionId, TransferDecision.Replace),
            "Copy out refused an answer to its question.");
        var answered = (await run.Completion).Single().Report;
        Check(answered.Items.Single(item => item.Path == "b.txt").Outcome is ExtractOutcome.Written { Name: "b (2).txt" } &&
              File.ReadAllText(plain) == "kept" && File.ReadAllText(Path.Join(asked, "b (2).txt")) == "bb" &&
              File.ReadAllText(held) == "alpha" && (File.GetAttributes(held) & FileAttributes.ReadOnly) == 0 &&
              run.ReadProgress().Progress.Questions.IsEmpty,
            "An answered question was not applied as Keep both or as Replace of the approved read-only file.");

        File.WriteAllText(held, "old");
        File.SetAttributes(held, FileAttributes.ReadOnly);
        run = operations.StartExtract([new(archive, "", ["docs"], asked, ExistingFiles.UpdateChanged)], token);
        questions = await QuestionsAsync(run, 1, token);
        Check(questions.Values.Single() is { ProtectedAttributes: FileAttributes.ReadOnly } only &&
              run.Answer(only.QuestionId, TransferDecision.Skip),
            "Update changed did not ask before replacing a read-only file.");
        Check((await run.Completion).Single().Report.Items is [{ Outcome: ExtractOutcome.Skipped }] && File.ReadAllText(held) == "old" &&
              !Directory.EnumerateFiles(asked, "~syco-*", SearchOption.AllDirectories).Any(),
            "A skipped question did not keep the read-only file, or left the written entry behind.");

        File.WriteAllText(plain, "kept");
        run = operations.StartExtract([new(archive, "", ["b.txt"], asked, ExistingFiles.Ask)], token);
        await QuestionsAsync(run, 1, token);
        await run.StopAsync();
        Check(await run.Completion is [{ Report.Stopped: true }] && File.ReadAllText(plain) == "kept" &&
              !Directory.EnumerateFiles(asked, "~syco-*", SearchOption.AllDirectories).Any(),
            "Stop with an open question changed the file or left the written entry behind.");
        File.SetAttributes(held, FileAttributes.Normal);
    }

    /// <summary>A mask writes only the files it takes, creates the folders that hold them, and counts what it left out.</summary>
    private static async Task CheckMaskAsync(FileOperations operations, OpenedArchive archive, string root, CancellationToken token)
    {
        var target = Directory.CreateDirectory(Path.Join(root, "masked")).FullName;
        var run = operations.StartExtract([new(archive, "", ["docs", "deep", "b.txt"], target, ExistingFiles.Skip)
        {
            Mask = NameMask.Parse("y*;b*")
        }], token);
        var report = (await run.Completion).Single().Report;
        Check(report is { Stopped: false, Failure: null, LeftOut: 1, Items: [_, _] } &&
              report.Items.All(item => item.Outcome is ExtractOutcome.Written) &&
              File.ReadAllText(Path.Join(target, @"deep\x\y.txt")) == "y" && File.ReadAllText(Path.Join(target, "b.txt")) == "bb" &&
              !Directory.Exists(Path.Join(target, "docs")),
            "Copy out by mask wrote a file the mask leaves out, missed a deep match's folders, created a folder without a " +
            "match, or miscounted what it left out.");

        // A folder part leaves out the folder's files, which count as left out.
        var folders = Directory.CreateDirectory(Path.Join(root, "masked-folders")).FullName;
        report = (await operations.StartExtract([new(archive, "", ["docs", "deep"], folders, ExistingFiles.Skip)
        {
            Mask = NameMask.Parse(@"*.*|x\")
        }], token).Completion).Single().Report;
        Check(report is { LeftOut: 1, Items: [{ Path: @"docs\a.txt", Outcome: ExtractOutcome.Written }] } &&
              !Directory.Exists(Path.Join(folders, "deep")),
            "A folder part of the mask did not leave out the folder's files.");
    }

    /// <summary>A copy out that Exit stops keeps its record; Continue finishes it and Dismiss removes what it left.</summary>
    private static async Task CheckExtractRecoveryAsync(OpenedArchive archive, string root, CancellationToken token)
    {
        var records = Path.Join(root, "records");
        var target = Directory.CreateDirectory(Path.Join(root, "recovered")).FullName;
        var plain = Path.Join(target, "b.txt");
        File.WriteAllText(plain, "kept");

        var session = (await FileOperations.OpenAsync(records, cancellationToken: token)).Operations;
        var run = session.StartExtract([new(archive, "", ["docs", "b.txt"], target, ExistingFiles.Ask)], token);
        await QuestionsAsync(run, 1, token);
        Check(session.ReadExit() is [{ Kind: FileOperationKind.Extract, HasRecoveryRecord: true }],
            "A copy out that changed a file did not list its recovery record for Exit.");
        await session.ShutdownAsync();
        Check(await run.Completion is [{ Report.Stopped: true }] && File.ReadAllText(plain) == "kept" &&
              !Directory.EnumerateFiles(target, "~syco-*", SearchOption.AllDirectories).Any(),
            "Exit with an open question changed the file or left a temporary file.");
        Check(RecordFormat(records) == 7, "A copy out without a mask no longer writes the record format that earlier versions read.");

        var reopened = await FileOperations.OpenAsync(records, cancellationToken: token);
        session = reopened.Operations;
        try
        {
            Check(reopened.Interrupted.Operations is [{ Kind: FileOperationKind.Extract } interrupted] &&
                  interrupted.Source == archive.Path && interrupted.Destination == target,
                "The interrupted copy out was not listed with its archive and destination after a restart.");
            var saved = reopened.Interrupted.Operations[0];
            var continued = session.ContinueExtract(saved, cancellationToken: token);
            var questions = await QuestionsAsync(continued, 1, token);
            Check(continued.Answer(questions.Keys.Single(), TransferDecision.Skip), "Continue refused an answer to its question.");
            var continuedParts = await continued.Completion;
            var report = continuedParts.Single().Report;
            Check(continuedParts is [{ Archive: var continuedArchive, Destination: var continuedTarget }] &&
                  continuedArchive == archive.Path && continuedTarget == target &&
                  report is { Stopped: false, Failure: null, RecoveryFailure: null } &&
                  report.Items.Single(item => item.Path == @"docs\a.txt").Outcome is ExtractOutcome.AlreadyCurrent &&
                  report.Items.Single(item => item.Path == "b.txt").Outcome is ExtractOutcome.Skipped &&
                  (await session.ReadInterruptedOperationsAsync(token)).Operations.IsEmpty,
                "Continue wrote a finished file again, lost the question, or kept the record after it ended.");

            // A crash can leave a written entry under its temporary name; Dismiss removes it with the record.
            run = session.StartExtract([new(archive, "", ["docs", "b.txt"], target, ExistingFiles.Ask)], token);
            await QuestionsAsync(run, 1, token);
            await session.ShutdownAsync();
            await run.Completion;
            session = (await FileOperations.OpenAsync(records, cancellationToken: token)).Operations;
            var left = (await session.ReadInterruptedOperationsAsync(token)).Operations.Single();
            var leftover = Path.Join(target, "docs", $"~syco-{left.Id:N}-9.part");
            File.WriteAllText(leftover, "partial");
            Check(await session.DismissOperationAsync(left.Id, token) == InterruptedDismissal.Dismissed && !File.Exists(leftover) &&
                  (await session.ReadInterruptedOperationsAsync(token)).Operations.IsEmpty,
                "Dismiss kept the copy out's temporary file or its record.");
        }
        finally
        {
            await session.ShutdownAsync();
        }
    }

    /// <summary>A masked copy out that Exit stops keeps a record with its mask, and Continue writes only the files the mask
    /// takes. Guards a Continue that unpacks what the person left out. A record of a newer format is still refused.</summary>
    private static async Task CheckMaskedRecoveryAsync(OpenedArchive archive, string root, CancellationToken token)
    {
        var records = Path.Join(root, "masked-records");
        var target = Directory.CreateDirectory(Path.Join(root, "masked-recovered")).FullName;
        var plain = Path.Join(target, "b.txt");
        File.WriteAllText(plain, "kept");

        var session = (await FileOperations.OpenAsync(records, cancellationToken: token)).Operations;
        var run = session.StartExtract([new(archive, "", ["docs", "deep", "b.txt"], target, ExistingFiles.Ask)
        {
            Mask = NameMask.Parse("a*;b*")
        }], token);
        await QuestionsAsync(run, 1, token);
        await session.ShutdownAsync();
        Check(await run.Completion is [{ Report.Stopped: true }] && RecordFormat(records) == 13,
            "A masked copy out that Exit stopped kept no record that holds its mask.");

        var newer = Path.Join(records, $"{Guid.NewGuid():N}.transfer");
        File.WriteAllBytes(newer, [14, 0, 0, 0, (byte)FileOperationKind.Extract]);
        var reopened = await FileOperations.OpenAsync(records, cancellationToken: token);
        session = reopened.Operations;
        try
        {
            Check(reopened.Interrupted.Issues is [{ Id: var refused }] && refused.ToString("N") == Path.GetFileNameWithoutExtension(newer),
                "A recovery record of an unknown newer format was not refused.");
            Check(reopened.Interrupted.Operations is [{ Kind: FileOperationKind.Extract, Filter: "a*;b*" }],
                "The interrupted masked copy out was not listed with its mask.");
            var continued = session.ContinueExtract(reopened.Interrupted.Operations[0], cancellationToken: token);
            var questions = await QuestionsAsync(continued, 1, token);
            Check(continued.Answer(questions.Keys.Single(), TransferDecision.Skip), "Continue refused an answer to its question.");
            var report = (await continued.Completion).Single().Report;
            Check(report is { Stopped: false, Failure: null, RecoveryFailure: null, LeftOut: 1, Items.Length: 2 } &&
                  report.Items.Single(item => item.Path == @"docs\a.txt").Outcome is ExtractOutcome.AlreadyCurrent &&
                  report.Items.Single(item => item.Path == "b.txt").Outcome is ExtractOutcome.Skipped &&
                  !Directory.Exists(Path.Join(target, "deep")) && File.ReadAllText(plain) == "kept",
                "Continue of a masked copy out wrote a file the mask leaves out, or lost a file it takes.");
        }
        finally
        {
            await session.ShutdownAsync();
            File.Delete(newer);
        }
    }

    /// <summary>
    /// An archive inside an archive opens from one copy in the view folder: its entries list, copy out and view under the
    /// outer archive's path, and the copy goes when its last holder lets it go. Guards a nested archive that shows wrong
    /// entries, leaves copies behind, opens without end, or makes a damaged inner archive break the outer one.
    /// </summary>
    private static async Task CheckNestedAsync(FileOperations operations, Archives archives, string tar, string root,
        CancellationToken token)
    {
        var tarBytes = await File.ReadAllBytesAsync(tar, token);
        var outerPath = Path.Join(root, "outer.zip");
        await using (var output = File.Create(outerPath))
        using (var zip = new ZipArchive(output, ZipArchiveMode.Create))
        {
            foreach (var (name, level) in new[] { ("sub/inner.tar", CompressionLevel.Optimal), ("bad.tar", CompressionLevel.NoCompression) })
            {
                await using var data = zip.CreateEntry(name, level).Open();
                await data.WriteAsync(tarBytes, token);
            }
        }
        // The stored bad.tar is the zip's last copy of the text; one changed byte breaks its CRC.
        var zipBytes = await File.ReadAllBytesAsync(outerPath, token);
        var at = zipBytes.AsSpan().LastIndexOf("alpha"u8);
        Check(at > 0, "The test ZIP does not hold bad.tar's bytes as they are.");
        zipBytes[at] ^= 0x20;
        await File.WriteAllBytesAsync(outerPath, zipBytes, token);

        var views = Path.Join(root, "nested-views");
        var outer = await OpenAsync(archives, outerPath, token);
        Check(outer.FindFileOnPath(@"sub\inner.tar\docs") == @"sub\inner.tar" && outer.FindFileOnPath("sub") is null &&
              outer.FindFileOnPath(@"gone\x") is null && outer.NearestFolder(@"sub\gone\x") == "sub",
            "The path through an archive inside an archive was not found, or a folder counted as one.");

        if (await outer.OpenInnerAsync(@"sub\inner.tar", views, cancellationToken: token) is not ArchiveOpening.Opened { Archive: var inner })
            throw new InvalidOperationException("The archive inside the ZIP did not open.");
        var kept = inner.TakeOpening();
        Check(inner is { Depth: 1, Format: ArchiveFormat.Tar, Count: 9 } && inner.Outer == outer &&
              inner.Path == Path.Join(outerPath, @"sub\inner.tar") && inner.DiskPath == outerPath,
            "The archive inside an archive lost its entries, its level or the path the person sees.");
        await using (var docs = await inner.ListAsync("docs", token))
            Check(docs.Folder == Path.Join(outerPath, @"sub\inner.tar\docs") && Names(docs.ReadPage(0, 10)).SequenceEqual(["a.txt"]),
                "A folder of the archive inside an archive did not list under the outer archive's path.");

        var target = Directory.CreateDirectory(Path.Join(root, "nested-out")).FullName;
        var parts = await operations.StartExtract([new(inner, "", ["docs", "b.txt"], target, ExistingFiles.Skip)], token).Completion;
        Check(parts is [{ Report: { Stopped: false, Failure: null } }] && parts[0].Archive == inner.Path &&
              File.ReadAllText(Path.Join(target, @"docs\a.txt")) == "alpha" && File.ReadAllText(Path.Join(target, "b.txt")) == "bb",
            "Copy out of an archive inside an archive did not write its entries.");
        var view = await inner.ExtractForViewAsync(@"deep\x\y.txt", views, cancellationToken: token);
        Check(view.File is { } viewed && File.ReadAllText(viewed) == "y", "A file of an archive inside an archive was not written for the Viewer.");
        view.Remove();

        // The outer archive changes on disk; a re-read given up before a listing keeps it, as a panel that moves on during
        // the refresh gives it up, leaves no second copy.
        await File.WriteAllBytesAsync(outerPath, zipBytes, token);
        if (await inner.ReopenAsync(token) is not ArchiveOpening.Opened { Archive: var reread } || reread == inner)
            throw new InvalidOperationException("The archive inside did not open again after the outer archive changed.");
        Check(Directory.EnumerateFileSystemEntries(views).Count() == 2, "A re-read of the archive inside wrote no new copy.");
        using (var stopped = new CancellationTokenSource())
        using (reread.TakeOpening())
        {
            stopped.Cancel();
            try
            {
                await (await reread.ListAsync("", stopped.Token)).DisposeAsync();
                Check(false, "A cancelled listing of the re-read archive ran.");
            }
            catch (OperationCanceledException)
            {
            }
        }
        Check(await EventuallyAsync(() => Directory.EnumerateFileSystemEntries(views).Count() == 1, token),
            "A re-read of an archive inside an archive, given up before a listing kept it, left its copy behind.");

        var listing = await inner.ListAsync("", token);
        kept.Dispose();
        Check(Directory.EnumerateFileSystemEntries(views).Count() == 1, "The inner archive's copy went while a listing still showed it.");
        await listing.DisposeAsync();
        Check(await EventuallyAsync(() => !Directory.EnumerateFileSystemEntries(views).Any(), token),
            "The inner archive's copy stayed after nothing showed it any more.");

        Check(await outer.OpenInnerAsync("bad.tar", views, cancellationToken: token) is ArchiveOpening.Failed { Error: InvalidDataException } &&
              !Directory.EnumerateFileSystemEntries(views).Any(),
            "A damaged archive inside an archive opened without its reason, or left its copy.");
        await using (var still = await outer.ListAsync("", token))
            Check(Names(still.ReadPage(0, 10)).SequenceEqual(["sub", "bad.tar"]), "A damaged inner archive broke the outer archive's listing.");
        var again = Directory.CreateDirectory(Path.Join(root, "nested-again")).FullName;
        Check(await operations.StartExtract([new(outer, "sub", ["inner.tar"], again, ExistingFiles.Skip)], token).Completion
                  is [{ Report: { Failure: null, Items: [{ Outcome: ExtractOutcome.Written }] } }] &&
              File.ReadAllBytes(Path.Join(again, "inner.tar")).AsSpan().SequenceEqual(tarBytes),
            "A damaged inner archive left the outer archive unable to copy out.");

        // Each TAR holds the next as n.tar, one level more than the limit opens.
        var chained = tarBytes;
        for (var level = 0; level <= OpenedArchive.NestingLimit; level++)
            chained = WrapInTar("n.tar", chained);
        var chainPath = Path.Join(root, "chain.tar");
        await File.WriteAllBytesAsync(chainPath, chained, token);
        var current = await OpenAsync(archives, chainPath, token);
        List<IDisposable> holds = [];
        ArchiveOpening deeper;
        while ((deeper = await current.OpenInnerAsync("n.tar", views, cancellationToken: token)) is ArchiveOpening.Opened { Archive: var next })
        {
            holds.Add(next.TakeOpening());
            current = next;
        }
        Check(deeper is ArchiveOpening.TooDeep { Limit: OpenedArchive.NestingLimit } && current.Depth == OpenedArchive.NestingLimit &&
              current.Path == Path.Join([chainPath, .. Enumerable.Repeat("n.tar", OpenedArchive.NestingLimit)]),
            "Archives inside archives opened past the depth limit, or stopped before it.");
        foreach (var hold in holds)
            hold.Dispose();
        Check(await EventuallyAsync(() => !Directory.EnumerateFileSystemEntries(views).Any(), token),
            "The copies of a chain of archives stayed after nothing showed them.");
    }

    private static byte[] WrapInTar(string name, byte[] data)
    {
        using var buffer = new MemoryStream();
        using (var writer = new TarWriter(buffer, TarEntryFormat.Pax, leaveOpen: true))
            writer.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, name) { DataStream = new MemoryStream(data) });
        return buffer.ToArray();
    }

    /// <summary>Waits for work that runs off the caller's thread, such as removing a copy, until the condition holds.</summary>
    private static async Task<bool> EventuallyAsync(Func<bool> condition, CancellationToken token)
    {
        while (!condition())
        {
            if (token.IsCancellationRequested)
                return false;
            await Task.Delay(10, CancellationToken.None);
        }
        return true;
    }

    /// <returns>The format number of the one recovery record in <paramref name="records"/>.</returns>
    private static int RecordFormat(string records) =>
        BitConverter.ToInt32(File.ReadAllBytes(Directory.EnumerateFiles(records, "*.transfer").Single()));

    private static async Task<ImmutableDictionary<TransferQuestionId, TransferQuestion>> QuestionsAsync(ExtractRun run, int count,
        CancellationToken token)
    {
        while (true)
        {
            var snapshot = run.ReadProgress();
            if (snapshot.Progress.Questions.Count >= count || snapshot.Ended)
                return snapshot.Progress.Questions;
            await run.WaitForProgressAsync(snapshot, token);
        }
    }

    private static async Task CheckCreationAsync(FileOperations operations, Archives archives, string root, CancellationToken token)
    {
        var work = Directory.CreateDirectory(Path.Join(root, "pack")).FullName;
        File.WriteAllText(Path.Join(work, "a.txt"), "alpha");
        File.WriteAllText(Path.Join(work, "locked.txt"), "held");
        Directory.CreateDirectory(Path.Join(work, "sub"));
        File.WriteAllText(Path.Join(work, @"sub\c.txt"), "gamma");
        ImmutableArray<FolderEntry> entries =
        [
            new("a.txt", FileAttributes.Normal, null, null), new("locked.txt", FileAttributes.Normal, null, null),
            new("sub", FileAttributes.Directory, null, null)
        ];
        var output = Directory.CreateDirectory(Path.Join(root, "packed")).FullName;
        ArchiveCreation Request(string name, ArchiveFormat format) => new(new(work), entries, Path.Join(output, name), format);

        // Another program writes locked.txt, so the archive leaves it out and reports it.
        using (new FileStream(Path.Join(work, "locked.txt"), FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite))
        {
            foreach (var (name, format) in new[] { ("set.tar", ArchiveFormat.Tar), ("set.tgz", ArchiveFormat.TarGzip), ("set.zip", ArchiveFormat.Zip),
                         ("set.7z", ArchiveFormat.SevenZip) })
            {
                var report = await operations.StartCreateArchive([Request(name, format)], token).Completion;
                Check(report is [{ Result: ArchiveWrite.Written, Files: 2, Bytes: 10, Skipped: [{ Path: var skipped }] }] &&
                      skipped == Path.Join(work, "locked.txt"),
                    $"Creating {name} lost a file, read the file another program writes, or did not report it.");
            }
        }

        foreach (var name in new[] { "set.tar", "set.tgz", "set.zip", "set.7z" })
        {
            var created = await OpenAsync(archives, Path.Join(output, name), token);
            Check(created is { Failure: null, Count: 3 }, $"{name} does not hold the selected file, the folder and its file.");
            var into = Directory.CreateDirectory(Path.Join(root, name + "-out")).FullName;
            using var destination = ((EntryOpen.Opened)EntryHandle.OpenParent(into, EntryAccess.Traverse)).Entry;
            Check(created.Extract("", ["a.txt", "sub"], destination, ExistingFiles.Skip, null, null, token) is { Stopped: false, Failure: null } &&
                  File.ReadAllText(Path.Join(into, "a.txt")) == "alpha" && File.ReadAllText(Path.Join(into, @"sub\c.txt")) == "gamma",
                $"{name} did not give back the data that was packed.");
        }
        using (var zip = ZipFile.OpenRead(Path.Join(output, "set.zip")))
        {
            Check(zip.Entries.Select(entry => entry.FullName).SequenceEqual(["a.txt", "sub/", "sub/c.txt"]) &&
                  new StreamReader(zip.GetEntry("sub/c.txt")!.Open()).ReadToEnd() == "gamma",
                "The ZIP does not hold the selection with forward-slash paths.");
        }

        var existing = Path.Join(output, "set.zip");
        var before = File.GetLastWriteTimeUtc(existing);
        Check(await operations.StartCreateArchive([Request("set.zip", ArchiveFormat.Zip)], token).Completion
                  is [{ Result: ArchiveWrite.NameInUse }] &&
              File.GetLastWriteTimeUtc(existing) == before,
            "Creating an archive replaced a file of the same name.");

        var stopped = await operations.StartCreateArchive([Request("stopped.zip", ArchiveFormat.Zip)],
            new CancellationToken(canceled: true)).Completion;
        try
        {
            operations.StartCreateArchive([Request("set.rar", ArchiveFormat.Rar)], token);
            Check(false, "A RAR archive was created.");
        }
        catch (ArgumentException)
        {
        }
        Check(stopped is [{ Result: ArchiveWrite.Stopped }] && !File.Exists(Path.Join(output, "stopped.zip")) &&
              !Directory.EnumerateFiles(output, "~syco-*").Any(),
            "A stopped Create left an archive or a temporary file.");

        // Pack with separate archives: one operation writes one archive for each entry, named after it.
        var separate = Directory.CreateDirectory(Path.Join(root, "separate")).FullName;
        var parts = await operations.StartCreateArchive([.. entries.Where(entry => entry.Name != "locked.txt").Select(entry =>
            new ArchiveCreation(new(work), [entry], Path.Join(separate, Path.ChangeExtension(entry.Name, null) + ".zip"),
                ArchiveFormat.Zip))], token).Completion;
        Check(parts is [{ Result: ArchiveWrite.Written, Files: 1 }, { Result: ArchiveWrite.Written, Files: 1 }] &&
              parts[0].Target == Path.Join(separate, "a.zip") && parts[1].Target == Path.Join(separate, "sub.zip"),
            "Separate packing did not write one archive for each entry in one operation.");
        using (var single = ZipFile.OpenRead(Path.Join(separate, "a.zip")))
        using (var folder = ZipFile.OpenRead(Path.Join(separate, "sub.zip")))
            Check(single.Entries.Select(entry => entry.FullName).SequenceEqual(["a.txt"]) &&
                  folder.Entries.Select(entry => entry.FullName).SequenceEqual(["sub/", "sub/c.txt"]) &&
                  new StreamReader(folder.GetEntry("sub/c.txt")!.Open()).ReadToEnd() == "gamma",
                "A separate archive holds another entry than the one it is named after.");

        // A link back to the folder above, which a walk that follows it never leaves.
        var link = Path.Join(work, @"sub\back");
        LinkChecks.CreateJunction(link, work);
        try
        {
            var linked = await operations.StartCreateArchive([new(new(work), [entries[2]], Path.Join(output, "linked.zip"),
                ArchiveFormat.Zip)], token).Completion;
            Check(linked is [{ Result: ArchiveWrite.Written, Files: 1, Skipped: [{ HResult: null, Path: var left }] }] && left == link,
                "Pack followed a link to a folder, or left it out without saying so.");
        }
        finally
        {
            Directory.Delete(link);
        }
    }

    /// <summary>Unpack of several archives: one operation writes each archive into the folder named after it, and an archive
    /// that can no longer be read is reported while the others unpack.</summary>
    private static async Task CheckUnpackSeveralAsync(FileOperations operations, Archives archives, string root,
        CancellationToken token)
    {
        var downloads = Directory.CreateDirectory(Path.Join(root, "downloads")).FullName;
        var target = Directory.CreateDirectory(Path.Join(root, "unpacked")).FullName;
        List<ExtractSelection> selections = [];
        foreach (var name in new[] { "one", "cut", "two", "three", "gone" })
        {
            var path = Path.Join(downloads, name + ".zip");
            await using (var output = File.Create(path))
            using (var zip = new ZipArchive(output, ZipArchiveMode.Create))
            {
                await using var data = zip.CreateEntry("readme.txt").Open();
                await data.WriteAsync(Encoding.ASCII.GetBytes(name), token);
            }
            var archive = await OpenAsync(archives, path, token);
            selections.Add(new(archive, "", ["readme.txt"], Directory.CreateDirectory(Path.Join(target, name)).FullName,
                ExistingFiles.Skip));
        }
        File.Delete(Path.Join(downloads, "gone.zip"));
        // Cut off inside its only entry, the archive can be opened but not read.
        var cut = Path.Join(downloads, "cut.zip");
        await File.WriteAllBytesAsync(cut, (await File.ReadAllBytesAsync(cut, token))[..40], token);

        var run = operations.StartExtract([.. selections], token);
        var parts = await run.Completion;
        Check(parts.Length == 5 && parts.Where((_, index) => index is 0 or 2 or 3).All(part =>
                  part.Report is { Failure: null, Stopped: false, Items: [{ Outcome: ExtractOutcome.Written }] }) &&
              parts[1].Report is { Stopped: false } damaged &&
              (damaged.Failure is not null || damaged.Items.Any(item => item.Outcome is not ExtractOutcome.Written)) &&
              parts[4] is { Archive: var gone, Report: { Failure: not null, Items.IsEmpty: true } } && gone == Path.Join(downloads, "gone.zip") &&
              new[] { "one", "two", "three" }.All(name => File.ReadAllText(Path.Join(target, name, "readme.txt")) == name) &&
              run.ReadProgress().Progress.Files == 3,
            "Unpack of several archives did not write each into its own folder, or hid the archive that could not be read.");
    }

    /// <summary>Ctrl+PgDn opens a file by its content: a ZIP under another extension opens, and a text file does not.</summary>
    private static async Task CheckContentDetectionAsync(Archives archives, string root, CancellationToken token)
    {
        var data = Path.Join(root, "data.bin");
        await using (var output = File.Create(data))
        using (var zip = new ZipArchive(output, ZipArchiveMode.Create))
        {
            await using var entry = zip.CreateEntry("inside.txt").Open();
            await entry.WriteAsync(Encoding.ASCII.GetBytes("inside"), token);
        }
        var text = Path.Join(root, "notes.txt");
        await File.WriteAllTextAsync(text, "Plain text, not an archive.\r\n", token);
        Check(await OpenAsync(archives, data, token) is { Format: ArchiveFormat.Zip, Count: 1 } &&
              await archives.OpenAsync(text, cancellationToken: token) is ArchiveOpening.NotArchive,
            "A ZIP named data.bin did not open by its content, or a text file opened as an archive.");
    }

    /// <summary>The links of the two archives that Total Commander 11.58 unpacked in its sandbox (plan, Stage 6).</summary>
    private static async Task CheckTarLinksAsync(Archives archives, string root, CancellationToken token)
    {
        var tar = Path.Join(root, "links.tar");
        using (var output = File.Create(tar))
        using (var writer = new TarWriter(output, TarEntryFormat.Pax))
        {
            void Add(TarEntryType type, string name, string? text = null, string? target = null)
            {
                var entry = new PaxTarEntry(type, name);
                if (text is not null)
                    entry.DataStream = new MemoryStream(Encoding.ASCII.GetBytes(text));
                if (target is not null)
                    entry.LinkName = target;
                writer.WriteEntry(entry);
            }
            Add(TarEntryType.Directory, "docs/");
            Add(TarEntryType.RegularFile, "docs/target.txt", "target in docs");
            Add(TarEntryType.Directory, "sub/");
            Add(TarEntryType.RegularFile, "top.txt", "top level");
            Add(TarEntryType.SymbolicLink, "docs/link-to-file", target: "target.txt");
            Add(TarEntryType.SymbolicLink, "docs/link-up-file", target: "../top.txt");
            Add(TarEntryType.SymbolicLink, "docs/link-to-dir", target: "../sub");
            Add(TarEntryType.SymbolicLink, "link-absolute", target: "/etc/hostname");
            Add(TarEntryType.SymbolicLink, "link-escape", target: "../../outside.txt");
            Add(TarEntryType.HardLink, "hard-to-target", target: "docs/target.txt");
            Add(TarEntryType.SymbolicLink, "a-link", target: "z-target.txt");
            Add(TarEntryType.SymbolicLink, "b-link-to-link", target: "a-link");
            Add(TarEntryType.RegularFile, "z-target.txt", "target stored last");
        }

        var archive = await OpenAsync(archives, tar, token);
        var target = Directory.CreateDirectory(Path.Join(root, "links")).FullName;
        using (var destination = ((EntryOpen.Opened)EntryHandle.OpenParent(target, EntryAccess.Traverse)).Entry)
        {
            var report = archive.Extract("", ["docs", "sub", "top.txt", "link-absolute", "link-escape", "hard-to-target", "a-link",
                "b-link-to-link", "z-target.txt"], destination, ExistingFiles.Skip, null, null, token);
            Check(report is { Failure: null } && report.Items.All(item => item.Outcome is ExtractOutcome.Written),
                "A TAR link was not written.");
        }
        string Read(string name) => File.ReadAllText(Path.Join(target, name));
        Check(Read(@"docs\link-to-file") == "target in docs" && Read(@"docs\link-up-file") == "top level" &&
              Read("hard-to-target") == "target in docs",
            "A link to a file written before it did not get a copy of that file.");
        Check(Read(@"docs\link-to-dir") == "Link: ../sub" && Read("link-absolute") == "Link: /etc/hostname" &&
              Read("link-escape") == "Link: ../../outside.txt" && Read("a-link") == "Link: z-target.txt" &&
              Read("b-link-to-link") == "Link: z-target.txt" &&
              File.ReadAllBytes(Path.Join(target, "a-link")).AsSpan().StartsWith((ReadOnlySpan<byte>)[0xFF, 0xFE]),
            "A link to a folder, outside the archive or to a later file was not the UTF-16 text that names its target.");
        Check(!Directory.EnumerateFileSystemEntries(target, "*", SearchOption.AllDirectories)
                  .Any(entry => File.GetAttributes(entry).HasFlag(FileAttributes.ReparsePoint)),
            "Copy out created a Windows link.");
    }

    /// <summary>A TGZ whose middle entry is 16 MB of random data, so the compressed archive is as large.</summary>
    private static async Task CheckLargeEntryAsync(Archives archives, string root, CancellationToken token)
    {
        var tgz = Path.Join(root, "large.tgz");
        await using (var output = File.Create(tgz))
        await using (var packed = new GZipStream(output, CompressionLevel.Fastest))
        await using (var writer = new TarWriter(packed, TarEntryFormat.Pax))
        {
            var random = new byte[16 << 20];
            Random.Shared.NextBytes(random);
            foreach (var (name, data) in new[] { ("first.txt", "first"u8.ToArray()), ("big.bin", random), ("after.txt", "after"u8.ToArray()) })
                await writer.WriteEntryAsync(new PaxTarEntry(TarEntryType.RegularFile, name) { DataStream = new MemoryStream(data) }, token);
        }

        // Inside gzip the next entry is reached only by decoding big.bin, which Stop must be able to end.
        await using (var file = File.OpenRead(tgz))
        {
            using var stop = new CancellationTokenSource();
            var reading = new CancelAfter(file, 1 << 20, stop);
            try
            {
                TarFormat.Gzip.Read(reading, null, withData: false, (_, _) => { }, stop.Token);
                Check(false, "Reading a TGZ ignored Stop.");
            }
            catch (OperationCanceledException)
            {
            }
            Check(file.Position < 4 << 20, "Stop did not end the skipping of a large entry inside gzip.");
        }

        // The view needs only first.txt, so it never reaches the damage at the end.
        var bytes = await File.ReadAllBytesAsync(tgz, token);
        var cut = Path.Join(root, "large-cut.tgz");
        await File.WriteAllBytesAsync(cut, bytes.AsMemory(0, bytes.Length - (1 << 20)).ToArray(), token);
        var archive = await OpenAsync(archives, cut, token);
        var view = await archive.ExtractForViewAsync("first.txt", Path.Join(root, "views"), cancellationToken: token);
        Check(view is { File: not null, Report.Failure: null } && File.ReadAllText(view.File) == "first",
            "Viewing the first file of a TGZ read on to the end of the archive.");
        view.Remove();
    }

    /// <summary>Cancels a token once the reader has read past a position.</summary>
    private sealed class CancelAfter(Stream inner, long position, CancellationTokenSource stop) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => inner.Position; set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count)
        {
            var read = inner.Read(buffer, offset, count);
            if (inner.Position > position)
                stop.Cancel();
            return read;
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void Flush() { }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private static async Task<OpenedArchive> OpenAsync(Archives archives, string path, CancellationToken token) =>
        await archives.OpenAsync(path, cancellationToken: token) is ArchiveOpening.Opened { Archive: var archive }
            ? archive : throw new InvalidOperationException($"Could not open {Path.GetFileName(path)} as an archive.");

    private static string[] Names(FolderPage page) => [.. page.Rows.ToArray().Select(row => row.Entry.Name)];

    private static void WriteSample(string path)
    {
        using var output = File.Create(path);
        using var writer = new TarWriter(output, TarEntryFormat.Pax);
        writer.WriteEntry(new PaxTarEntry(TarEntryType.Directory, "docs/"));
        foreach (var (name, data) in new[]
        {
            ("docs/a.txt", "alpha"), ("b.txt", "bb"), ("../escape.txt", "e"), ("/abs/c.txt", "c"),
            ("C:/drive.txt", "d"), ("bad?name.txt", "q"), ("deep/x/y.txt", "y")
        })
            writer.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, name)
            {
                DataStream = new MemoryStream(Encoding.UTF8.GetBytes(data)), ModificationTime = Stamp
            });
        writer.WriteEntry(new PaxTarEntry(TarEntryType.SymbolicLink, "link") { LinkName = "b.txt" });
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
