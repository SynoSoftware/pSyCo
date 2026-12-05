using System.Runtime.Versioning;
using System.Text;
using Syno.Files;

[SupportedOSPlatform("windows")]
internal static class ViewerChecks
{
    internal static async Task RunAsync()
    {
        CheckFormat();
        var root = Directory.CreateTempSubdirectory("pSyCo-viewer-");
        try
        {
            var path = Path.Join(root.FullName, "log.txt");
            var moved = Path.Join(root.FullName, "old-log.txt");
            var bytes = new byte[3 * ViewerFile.BlockSize + 13];
            for (var at = 0; at < bytes.Length; at++)
                bytes[at] = (byte)('a' + at % 26);
            await File.WriteAllBytesAsync(path, bytes);

            await using var file = await ViewerFile.OpenAsync(path);
            Require(file.Length == bytes.Length && file.Format is { Mode: ViewerMode.Text, Encoding: ViewerEncoding.Utf8 },
                "Opening a file must publish its captured extent and detected format.");
            var buffer = new byte[11];
            var offset = ViewerFile.BlockSize - 4;
            Require(await file.ReadAsync(offset, buffer) == buffer.Length &&
                buffer.AsSpan().SequenceEqual(bytes.AsSpan(offset, buffer.Length)), "A positioned read must cross a cache block exactly.");

            await File.AppendAllTextAsync(path, "new");
            Require(await file.ReadAsync(bytes.Length, buffer) == 0 && file.Length == bytes.Length,
                "A growing file stays at its original extent until reload.");
            await using (var reload = await ViewerFile.OpenAsync(path))
                Require(reload.Length == bytes.Length + 3 &&
                    await reload.ReadAsync(bytes.Length, buffer) == 3 && buffer.AsSpan(0, 3).SequenceEqual("new"u8),
                    "Reopening sees growth without disturbing the original session.");

            File.Move(path, moved);
            await File.WriteAllTextAsync(path, "replacement");
            offset = 2 * ViewerFile.BlockSize + 3;
            Require(await file.ReadAsync(offset, buffer) == buffer.Length &&
                buffer.AsSpan().SequenceEqual(bytes.AsSpan(offset, buffer.Length)),
                "After a rename and replacement, uncached reads must still use the opened file.");

            using (var writer = File.OpenHandle(moved, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
                RandomAccess.SetLength(writer, 31);
            Require(await file.ReadAsync(bytes.Length - 1, buffer) == 0 && file.Length == 31 &&
                await file.ReadAsync(30, buffer) == 1 && buffer[0] == bytes[30],
                "An uncached read past a truncated file must discover the real end.");

            using var cancel = new CancellationTokenSource();
            cancel.Cancel();
            try
            {
                await file.ReadAsync(0, buffer, cancel.Token);
                throw new InvalidOperationException("The read accepted a cancelled request.");
            }
            catch (OperationCanceledException)
            {
            }
            await Task.WhenAll(file.DisposeAsync().AsTask(), file.DisposeAsync().AsTask());
            try
            {
                await file.ReadAsync(0, buffer);
                throw new InvalidOperationException("The closed file accepted a new read.");
            }
            catch (ObjectDisposedException)
            {
            }

            await CheckPagesAsync(path);
            await CheckHexFindAsync(path);
            await CheckTextFindAsync(path);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    private static async Task CheckTextFindAsync(string path)
    {
        var bytes = new byte[2 * ViewerFile.BlockSize + 17];
        bytes.AsSpan().Fill((byte)' ');
        ReadOnlySpan<byte> bom = [0xef, 0xbb, 0xbf];
        bom.CopyTo(bytes);
        "érror_"u8.CopyTo(bytes.AsSpan(3));
        var crossing = ViewerFile.BlockSize - 1;
        "éRrOR"u8.CopyTo(bytes.AsSpan(crossing));
        var final = bytes.Length - 8;
        "Érror"u8.CopyTo(bytes.AsSpan(final));
        await File.WriteAllBytesAsync(path, bytes);
        await using (var file = await ViewerFile.OpenAsync(path))
        {
            var forward = await file.FindTextAsync("Érror", 0, ViewerFindDirection.Forward, wholeWords: true);
            var backward = await file.FindTextAsync("Érror", final, ViewerFindDirection.Backward, wholeWords: true);
            Require(forward == new ViewerMatch(crossing, crossing + 6) && backward == forward,
                "Whole-word Find rejects an underscore edge and matches an accented word across a read boundary in both directions.");
            Require(await file.FindTextAsync("Érror", 0, ViewerFindDirection.Forward, matchCase: true) == new ViewerMatch(final, final + 6) &&
                await file.FindTextAsync("Érror", crossing + 1, ViewerFindDirection.Forward) == new ViewerMatch(final, final + 6) &&
                await file.FindTextAsync("\uFEFF", 0, ViewerFindDirection.Forward) is null,
                "Find honors match case and skips a match before the cursor or inside the BOM.");
        }

        await File.WriteAllTextAsync(path, "x😀Ab\r\n😀ab aaaab", Encoding.BigEndianUnicode);
        await using (var file = await ViewerFile.OpenAsync(path))
        {
            Require(await file.FindTextAsync("😀AB", 0, ViewerFindDirection.Forward) == new ViewerMatch(4, 12) &&
                await file.FindTextAsync("😀AB", 5, ViewerFindDirection.Forward) == new ViewerMatch(16, 24) &&
                await file.FindTextAsync("aab", 25, ViewerFindDirection.Forward) == new ViewerMatch(30, 36),
                "UTF-16 Find preserves surrogate pairs, exact byte ranges, and overlapping query prefixes.");
        }
    }

    private static async Task CheckHexFindAsync(string path)
    {
        var all = new byte[2 * ViewerFile.BlockSize + 9];
        byte[] match = [0x41, 0x42, 0x41];
        var crossing = ViewerFile.BlockSize - 1;
        match.CopyTo(all.AsSpan(crossing));
        "ABABA"u8.CopyTo(all.AsSpan(all.Length - 5));
        await File.WriteAllBytesAsync(path, all);
        await using var file = await ViewerFile.OpenAsync(path);

        if (!ViewerHexPattern.TryParse("41 42\t41", out var pattern))
            throw new InvalidOperationException("Hex Find must accept complete, whitespace-separated byte pairs.");
        Require(!ViewerHexPattern.TryParse("  ", out _) && !ViewerHexPattern.TryParse("0x41", out _) &&
            !ViewerHexPattern.TryParse("414", out _) && !ViewerHexPattern.TryParse(new string('A', 2 * ViewerHexPattern.MaxBytes + 2), out _),
            "Empty, malformed, or oversized hex patterns must be rejected before scanning.");

        Require(await file.FindHexAsync(pattern, 0, ViewerFindDirection.Forward) == new ViewerMatch(crossing, crossing + match.Length),
            "Hex Find must see a byte sequence across a read boundary.");
        Require(await file.FindHexAsync(pattern, crossing, ViewerFindDirection.Forward) == new ViewerMatch(crossing, crossing + match.Length) &&
            await file.FindHexAsync(pattern, crossing, ViewerFindDirection.Backward) is null,
            "Forward includes the requested start and backward excludes it.");
        Require(await file.FindHexAsync(pattern, long.MaxValue, ViewerFindDirection.Backward) == new ViewerMatch(all.Length - 3, all.Length) &&
            await file.FindHexAsync(pattern, all.Length - 3, ViewerFindDirection.Backward) == new ViewerMatch(all.Length - 5, all.Length - 2),
            "Backward Find must return the nearest match, including overlapping matches before the cursor.");
        Require(await file.FindHexAsync(pattern, all.Length, ViewerFindDirection.Forward) is null,
            "Find past the final valid start must finish without reading more data.");
    }

    private static async Task CheckPagesAsync(string path)
    {
        var input = new string('a', ViewerFile.BlockSize - 1) + "\r\nb\rc\n";
        await File.WriteAllTextAsync(path, input, Encoding.ASCII);
        await using (var file = await ViewerFile.OpenAsync(path))
        {
            var first = await file.ReadTextPageAsync(0, ViewerFile.MaxPageRows);
            Require(first.Count == 6 && first[^1].End == 60_000, "A page must stop before a CR at its read boundary.");
            var rest = await file.ReadTextPageAsync(first[^1].End, ViewerFile.MaxPageRows);
            Require(rest.Count == 3 && rest[0].ContentEnd == ViewerFile.BlockSize - 1 && rest[0].End == ViewerFile.BlockSize + 1 &&
                rest[1].Text == "b" && rest[1].End == rest[1].ContentEnd + 1 && rest[2].Text == "c" && rest[2].End == file.Length,
                "Continuing at the supplied byte offset must preserve CRLF, CR, and LF without adding an empty row.");
            var hex = await file.ReadHexPageAsync(input.Length - 1, 2);
            Require(hex is [{ Offset: ViewerFile.BlockSize, ByteCount: 5 }] && hex[0].Text.EndsWith(".b.c.", StringComparison.Ordinal),
                "Hex aligns to a row and shows exactly the remaining bytes as ASCII or dots.");
            Require(await file.TextStartAtOrAfterAsync(1_200) == 10_000 &&
                await file.TextStartAtOrAfterAsync(ViewerFile.BlockSize) == ViewerFile.BlockSize + 1 &&
                await file.PreviousTextStartAsync(file.Length) == ViewerFile.BlockSize + 3 &&
                await file.PreviousTextStartAsync(ViewerFile.BlockSize + 3) == ViewerFile.BlockSize + 1,
                "Text jumps use the page's long-line pieces and backward navigation treats CRLF as one terminator.");
        }

        var longLine = new string('x', 9_999) + "😀";
        await File.WriteAllTextAsync(path, longLine + "z\r\n\t", new UTF8Encoding(true));
        await using (var file = await ViewerFile.OpenAsync(path))
        {
            var text = await file.ReadTextPageAsync(0, 3);
            Require(text.Count == 3 && text[0] == new ViewerTextLine(3, 10_006, 10_006, longLine) &&
                text[1] == new ViewerTextLine(10_006, 10_007, 10_009, "z") && text[2].Text == "\t",
                "A UTF-8 BOM, a supplementary scalar, and a tab must retain their exact byte positions.");
        }

        await File.WriteAllTextAsync(path, longLine + "\r\nq", Encoding.BigEndianUnicode);
        await using (var file = await ViewerFile.OpenAsync(path))
        {
            var text = await file.ReadTextPageAsync(0, 2);
            Require(text.Count == 2 && text[0] == new ViewerTextLine(2, 20_004, 20_008, longLine) && text[1].Text == "q",
                "A big-endian surrogate pair and the following CRLF stay in one row at the scalar limit.");
            var other = await file.ReadTextPageAsync(0, 1, ViewerEncoding.Utf8);
            Require(other[0].Start == 0 && other[0].Text.StartsWith("\uFFFD\uFFFD", StringComparison.Ordinal),
                "Selecting UTF-8 must decode the bytes of a mismatched BOM and replace malformed input.");
            Require(await file.TextStartAtOrAfterAsync(20_001) == 20_008 &&
                await file.TextStartAtOrAfterAsync(20_007) == 20_008 &&
                await file.PreviousTextStartAsync(20_008) == 2,
                "A jump inside a UTF-16 surrogate pair or CRLF reaches the next row, with the BOM outside that row.");
        }

        await File.WriteAllTextAsync(path, string.Concat(Enumerable.Repeat("😀", 30_001)), new UTF8Encoding(false));
        await using (var file = await ViewerFile.OpenAsync(path))
        {
            var start = await file.TextStartAtOrAfterAsync(80_001);
            var previous = await file.PreviousTextStartAsync(start);
            var text = await file.ReadTextPageAsync(previous, 1);
            Require(start == 80_004 && previous == 40_004 && text is [{ End: 80_004 }] && text[0].Text.Length == 20_000,
                "A jump inside a very long UTF-8 line must land on a scalar and remain reachable by scrolling backward and forward.");
        }

        var row = ViewerHexRow.Create((1L << 32) + 1, 1L << 32, [0x41]);
        Require(row.Text.StartsWith("0000000100000000  41", StringComparison.Ordinal) && row.Text[68..] == "A",
            "A large file uses the full address and keeps the short row's ASCII in the normal column.");
    }

    private static void CheckFormat()
    {
        Require(ViewerFormat.Detect([0xff, 0xfe, 0x41, 0]) == new ViewerFormat(ViewerMode.Text, ViewerEncoding.Utf16LittleEndian, 2),
            "A UTF-16 BOM takes precedence over zero bytes.");
        Require(ViewerFormat.Detect([0, 0x41]).Mode == ViewerMode.Hex, "Zero bytes without a UTF-16 BOM select Hex.");
        Require(ViewerFormat.Detect([0xef, 0xbb, 0xbf, 0x41]).TextStart == 3, "Text starts after a UTF-8 BOM.");
        Require(ViewerFormat.Detect([0xc3]).Encoding == ViewerEncoding.Ansi, "An incomplete short file is not valid UTF-8.");

        var prefix = new byte[ViewerFile.BlockSize];
        prefix.AsSpan().Fill((byte)'a');
        Encoding.UTF8.GetBytes("€").AsSpan(0, 2).CopyTo(prefix.AsSpan(prefix.Length - 2));
        Require(ViewerFormat.Detect(prefix).Encoding == ViewerEncoding.Utf8, "A UTF-8 character may cross the first block boundary.");
        prefix[0] = 0xff;
        Require(ViewerFormat.Detect(prefix).Encoding == ViewerEncoding.Ansi, "An invalid prefix cannot be rescued by a partial character.");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
