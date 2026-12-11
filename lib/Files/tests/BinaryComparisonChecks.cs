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

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
