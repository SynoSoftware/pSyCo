using System.Runtime.Versioning;
using Syno.Files;

[SupportedOSPlatform("windows")]
internal static class BinaryComparisonChecks
{
    internal static async Task RunAsync()
    {
        var root = Directory.CreateTempSubdirectory("pSyCo-BinaryComparison-");
        try
        {
            var leftPath = Path.Join(root.FullName, "left.bin");
            var rightPath = Path.Join(root.FullName, "right.bin");
            const int width = ViewerHexRow.Width;
            const int boundary = ViewerFile.BlockSize;
            const int row = boundary / width;
            var a = new byte[boundary + 4 * width + 5];
            var b = new byte[a.Length + 2 * width + 3];
            b[boundary - 2] = 1;
            b[boundary + 3] = 2;
            b[boundary + 2 * width + 1] = 3;
            await File.WriteAllBytesAsync(leftPath, a);
            await File.WriteAllBytesAsync(rightPath, b);

            await using var left = await ViewerFile.OpenAsync(leftPath);
            await using var right = await ViewerFile.OpenAsync(rightPath);
            var comparison = await BinaryComparison.ScanAsync(left, right);
            Require(comparison.DifferenceCount == 3 && comparison.RowCount == row + 7 && comparison.Differences is
                [{ FirstRow: row - 1, RowCount: 2 }, { FirstRow: row + 2, RowCount: 1 }, { FirstRow: row + 4, RowCount: 3 }],
                "Binary comparison must merge differences across a read boundary and count a longer tail once.");

            var identical = await BinaryComparison.ScanAsync(left, left);
            Require(identical.IsIdentical && identical.Differences.IsEmpty,
                "Identical contents have no differing rows.");

            var page = await comparison.ReadPageAsync(row - 1, 3);
            Require(page is [{ ChangedBytes: 0x4000 }, { ChangedBytes: 0x0008 }, { ChangedBytes: 0 }],
                "Comparison pages mark only the differing bytes at the same offsets on each side.");

            var tail = await comparison.ReadPageAsync(row + 4, 3);
            Require(tail is [{ Left: { ByteCount: 5 }, Right: { ByteCount: 16 }, ChangedBytes: 0xffe0 },
                { Left: null, Right: { ByteCount: 16 }, ChangedBytes: 0xffff },
                { Left: null, Right: { ByteCount: 8 }, ChangedBytes: 0x00ff }],
                "An absent side and a short row must stay distinct from real zero bytes.");

            await CheckFindAsync(root.FullName);

            await using var beforeTruncation = await ViewerFile.OpenAsync(rightPath);
            var stale = await BinaryComparison.ScanAsync(left, beforeTruncation);
            using (var writer = File.OpenHandle(rightPath, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
                RandomAccess.SetLength(writer, 5);
            try
            {
                await stale.ReadPageAsync(row, 1);
                throw new InvalidOperationException("A newly missing region must not be displayed as a valid comparison row.");
            }
            catch (ComparisonReadException error) when (error.Path == rightPath && error.InnerException is EndOfStreamException)
            {
            }
            await using var shortened = await ViewerFile.OpenAsync(rightPath);
            var extra = await BinaryComparison.ScanAsync(shortened, left);
            Require(extra.Differences is [{ FirstRow: 0, RowCount: row + 5 }],
                "A partial first row and its longer tail form one difference even when the shared bytes match.");
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    /// <summary>Find in a Hex comparison searches from the caret in its side, then the whole other side, and finds a
    /// match that crosses the border between two blocks the Viewer reads.</summary>
    private static async Task CheckFindAsync(string folder)
    {
        const int boundary = ViewerFile.BlockSize;
        byte[] pattern = [0xde, 0xad, 0xbe, 0xef];
        var a = new byte[2 * boundary];
        var b = new byte[2 * boundary];
        pattern.CopyTo(a, boundary - 2);
        pattern.CopyTo(b, 10);
        "needle"u8.CopyTo(b.AsSpan(boundary - 3));
        var leftPath = Path.Join(folder, "find-left.bin");
        var rightPath = Path.Join(folder, "find-right.bin");
        await File.WriteAllBytesAsync(leftPath, a);
        await File.WriteAllBytesAsync(rightPath, b);
        await using var left = await ViewerFile.OpenAsync(leftPath);
        await using var right = await ViewerFile.OpenAsync(rightPath);
        var comparison = await BinaryComparison.ScanAsync(left, right);
        if (!ViewerHexPattern.TryParse("DE AD be ef", out var bytes))
            throw new InvalidOperationException("Hex pairs with spaces must parse.");

        var forward = ViewerFindDirection.Forward;
        var backward = ViewerFindDirection.Backward;
        var acrossBorder = new BinaryComparisonMatch(CompareSide.Left, boundary - 2, boundary + 2);
        Require(await comparison.FindAsync(bytes, CompareSide.Left, 0, forward) == acrossBorder &&
            acrossBorder.Row == (boundary - 2) / ViewerHexRow.Width,
            "Hex Find must find bytes that cross the border between two blocks.");
        Require(await comparison.FindAsync(bytes, CompareSide.Left, a.Length, backward) == acrossBorder,
            "Hex Find backward must find bytes that cross a block border.");
        Require(await comparison.FindAsync(bytes, CompareSide.Left, boundary - 1, forward) ==
            new BinaryComparisonMatch(CompareSide.Right, 10, 14),
            "After the caret's side, Hex Find must search the other side from its start.");
        Require(await comparison.FindAsync(bytes, CompareSide.Right, 10, backward) == acrossBorder,
            "Backward, Hex Find must search the other side from its end.");
        Require(await comparison.FindAsync(new TextFindQuery("NEEDLE"), CompareSide.Left, 0, forward) ==
            new BinaryComparisonMatch(CompareSide.Right, boundary - 3, boundary + 3),
            "Text Find in a Hex comparison must match the file's text across a block border, ignoring case.");
        Require(await comparison.FindAsync(new TextFindQuery("NEEDLE", MatchCase: true), CompareSide.Left, 0, forward) is null,
            "Text Find in a Hex comparison must honour Match case.");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
