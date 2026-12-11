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
            await CheckCodePagesAsync(path);
            await CheckCopyAsync(path);
            await CheckCaretOffsetsAsync(path);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    private static async Task CheckCaretOffsetsAsync(string path)
    {
        await File.WriteAllBytesAsync(path, [0xef, 0xbb, 0xbf, 0x61, 0x09, 0xf0, 0x9f, 0x98, 0x80, 0xe2, 0x82, 0x40, 0x0d, 0x0a]);
        await using (var file = await ViewerFile.OpenAsync(path))
        {
            var row = (await file.ReadTextPageAsync(0, 1))[0];
            Require(row.Text == "a\t😀\uFFFD@" && row.GetByteOffset(1) == 4 && row.GetByteOffset(3) == 5 &&
                row.GetByteOffset(4) == 9 && row.GetByteOffset(6) == 12 && row.GetTextOffset(13) == 6,
                "The caret maps to raw byte offsets without counting the BOM, tabs, surrogate halves or the line ending twice.");
            Require(row.GetTextOffset(6) == 2 && row.GetTextOffset(6, roundUp: true) == 4 &&
                row.GetTextOffset(10) == 4 && row.GetTextOffset(10, roundUp: true) == 5 &&
                await file.FindTextAsync("\uFFFD", 0, ViewerFindDirection.Forward) == new ViewerMatch(9, 11) &&
                await file.ReadCopyAsync(ViewerMode.Text, row.GetByteOffset(1), row.GetByteOffset(5)) is ViewerCopy.Ready { Text: "\t😀\uFFFD" },
                "A partial byte match highlights the whole displayed scalar, and copying the caret selection decodes the same bytes.");
        }

        await File.WriteAllBytesAsync(path, [0x83, 0x41, 0x83, 0x09, 0x83, 0x0d, 0x0a, 0x41]);
        await using (var file = await ViewerFile.OpenAsync(path))
        {
            const ViewerEncoding encoding = ViewerEncoding.ShiftJis;
            var rows = await file.ReadTextPageAsync(0, 2, encoding);
            Require(rows is [{ Text: "ア\uFFFD\t\uFFFD", ContentEnd: 5, End: 7 }, { Text: "A", Start: 7 }] &&
                rows[0].GetTextOffset(1, roundUp: true) == 1 && rows[0].GetByteOffset(2) == 3 &&
                await file.FindTextAsync("\t\uFFFD\r\n", 0, ViewerFindDirection.Forward, encoding: encoding) == new ViewerMatch(3, 7) &&
                await file.ReadCopyAsync(ViewerMode.Text, encoding) is ViewerCopy.Ready { Text: "ア\uFFFD\t\uFFFD\r\nA" },
                "A malformed Shift_JIS lead must leave tabs and CRLF intact in display, byte mapping, Find and Copy.");
        }
    }

    private static async Task CheckCopyAsync(string path)
    {
        const string first = "before\tvalue\r\n";
        const string text = first + "é \rnext\n";
        await File.WriteAllTextAsync(path, text, new UTF8Encoding(true));
        await using (var file = await ViewerFile.OpenAsync(path))
        {
            var start = file.GetTextStart() + Encoding.UTF8.GetByteCount(first);
            Require(await file.ReadCopyAsync(ViewerMode.Text) is ViewerCopy.Ready { Text: text } &&
                await file.ReadCopyAsync(ViewerMode.Text, start, start + 2) is ViewerCopy.Ready { Text: "é" },
                "Text copy strips the matched BOM, keeps the file's original line endings and tabs, and honors byte selection.");
            Require(await file.ReadCopyAsync(ViewerMode.Hex, 0, 3) is ViewerCopy.Ready { Text: "EF BB BF" },
                "A hex selection copies the raw byte pairs, including a BOM when selected.");
            var rows = await file.ReadHexPageAsync(0, 2);
            Require(await file.ReadCopyAsync(ViewerMode.Hex) is ViewerCopy.Ready hex &&
                hex.Text == string.Join("\r\n", rows.Select(row => row.Text)),
                "Whole-file hex copy uses the displayed rows and a CRLF separator without a trailing line ending.");
            Require(await file.ReadCopyAsync(ViewerMode.Text, 0, file.Length + 1) is ViewerCopy.FileChanged,
                "An unavailable byte range must not turn into a partial copy.");
        }

        using (var handle = File.OpenHandle(path, FileMode.Create, FileAccess.Write))
            RandomAccess.SetLength(handle, ViewerFile.MaxCopyCharacters + 1L);
        await using (var file = await ViewerFile.OpenAsync(path))
        {
            var hexLength = (ViewerFile.MaxCopyCharacters + 1L) / 3 + 1;
            Require(await file.ReadCopyAsync(ViewerMode.Text) is ViewerCopy.TooLarge &&
                await file.ReadCopyAsync(ViewerMode.Hex) is ViewerCopy.TooLarge &&
                await file.ReadCopyAsync(ViewerMode.Hex, 0, hexLength) is ViewerCopy.TooLarge,
                "Whole-file and selection copy must reject input or rendered text beyond the size limit.");
        }
    }

    private static async Task CheckCodePagesAsync(string path)
    {
        foreach (var page in ViewerEncodings.OtherCodePages)
            Require(ViewerEncodings.Resolve(page.Encoding).CodePage == (int)page.Encoding,
                $"The Viewer must be able to open the offered {page.Name} encoding.");
        Require(ViewerEncodings.Resolve(ViewerEncoding.Oem).CodePage != 0, "Windows supplies an OEM code page.");

        await File.WriteAllBytesAsync(path, [0xcf, 0xf0, 0xe8, 0xe2, 0xe5, 0xf2, 0x0d, 0x0a, 0xcc, 0xe8, 0xf0]);
        await using (var file = await ViewerFile.OpenAsync(path))
        {
            const ViewerEncoding cyrillic = ViewerEncoding.Windows1251;
            var rows = await file.ReadTextPageAsync(0, 2, cyrillic);
            Require(rows is [{ Text: "Привет", End: 8 }, { Text: "Мир", End: 11 }] &&
                await file.TextStartAtOrAfterAsync(1, cyrillic) == 8 && await file.PreviousTextStartAsync(8, cyrillic) == 0 &&
                await file.FindTextAsync("мир", 0, ViewerFindDirection.Forward, encoding: cyrillic) == new ViewerMatch(8, 11),
                "An explicit Windows-1251 choice must apply to page display, navigation and Find.");
        }

        var bytes = new byte[ViewerFile.BlockSize + 3];
        bytes.AsSpan().Fill((byte)' ');
        var split = ViewerFile.BlockSize - 1;
        new byte[] { 0x83, 0x41, 0x0a, 0x41 }.CopyTo(bytes.AsSpan(split));
        await File.WriteAllBytesAsync(path, bytes);
        await using (var file = await ViewerFile.OpenAsync(path))
        {
            const ViewerEncoding japanese = ViewerEncoding.ShiftJis;
            Require(await file.FindTextAsync("ア", 0, ViewerFindDirection.Forward, encoding: japanese) == new ViewerMatch(split, split + 2) &&
                await file.FindTextAsync("A", 0, ViewerFindDirection.Forward, encoding: japanese) == new ViewerMatch(split + 3, split + 4),
                "Shift_JIS Find must decode a boundary-spanning character and skip its ASCII-looking trail byte.");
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
            Require(text.Count == 3 && text[0] is { Start: 3, ContentEnd: 10_006, End: 10_006 } && text[0].Text == longLine &&
                text[1] is { Start: 10_006, ContentEnd: 10_007, End: 10_009, Text: "z" } && text[2].Text == "\t",
                "A UTF-8 BOM, a supplementary scalar, and a tab must retain their exact byte positions.");
        }

        await File.WriteAllTextAsync(path, longLine + "\r\nq", Encoding.BigEndianUnicode);
        await using (var file = await ViewerFile.OpenAsync(path))
        {
            var text = await file.ReadTextPageAsync(0, 2);
            Require(text.Count == 2 && text[0] is { Start: 2, ContentEnd: 20_004, End: 20_008 } && text[0].Text == longLine && text[1].Text == "q",
                "A big-endian surrogate pair and the following CRLF stay in one row at the scalar limit.");
            var other = await file.ReadTextPageAsync(0, 1, ViewerEncoding.Utf8);
            Require(other[0].Start == 0 && other[0].Text.StartsWith("\uFFFD\uFFFD", StringComparison.Ordinal),
                "Selecting UTF-8 must decode the bytes of a mismatched BOM and replace malformed input.");
            Require(await file.TextStartAtOrAfterAsync(20_001) == 20_008 &&
                await file.TextStartAtOrAfterAsync(20_007) == 20_008 &&
                await file.PreviousTextStartAsync(20_008) == 2 && text[0].GetByteOffset(10_000) == 20_000 &&
                text[0].GetTextOffset(20_001, roundUp: true) == 10_001,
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
