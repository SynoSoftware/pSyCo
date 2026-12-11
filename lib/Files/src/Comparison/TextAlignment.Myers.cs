using System.Buffers;

namespace Syno.Files;

internal static partial class TextAlignment
{
    private const int MaxEdits = 16 * 1024;

    // Linear-space Myers fallback. The paths keep the farthest x on each diagonal from each end.
    private static TextDifference? FindMiddle(int[] left, int[] right, TextDifference part, Work work)
    {
        var n = part.LeftCount;
        var m = part.RightCount;
        var delta = n - m;
        var odd = delta % 2 != 0;
        var center = Math.Min((n + m + 1) / 2, MaxEdits);
        var size = 2 * center + 2;
        var forward = ArrayPool<int>.Shared.Rent(size);
        var backward = ArrayPool<int>.Shared.Rent(size);
        try
        {
            forward.AsSpan(0, size).Fill(-1);
            backward.AsSpan(0, size).Fill(-1);
            forward[center + 1] = 0;
            backward[center + 1] = 0;
            Span<int> start = stackalloc int[2] { 0, 0 };
            Span<int> end = stackalloc int[2] { 0, 0 };
            for (var depth = 0; depth < center; depth++)
            {
                for (var direction = 0; direction < 2; direction++)
                {
                    var reverse = direction == 1;
                    var here = reverse ? backward : forward;
                    var other = reverse ? forward : backward;
                    for (var k = start[direction] - depth; k <= depth - end[direction]; k += 2)
                    {
                        if (!work.Take())
                            return null;
                        var diagonal = center + k;
                        var x = k == -depth || (k != depth && here[diagonal - 1] < here[diagonal + 1])
                            ? here[diagonal + 1]
                            : here[diagonal - 1] + 1;
                        var y = x - k;
                        while (x >= 0 && x < n && y >= 0 && y < m &&
                            left[reverse ? part.LeftEnd - x - 1 : part.LeftStart + x] ==
                            right[reverse ? part.RightEnd - y - 1 : part.RightStart + y])
                        {
                            if (!work.Take())
                                return null;
                            x++;
                            y++;
                        }
                        here[diagonal] = x;
                        if (x > n)
                            end[direction] += 2;
                        else if (y > m)
                            start[direction] += 2;
                        else if (reverse != odd)
                        {
                            var opposite = center + delta - k;
                            if (opposite < 0 || opposite >= size || other[opposite] < 0 || x + other[opposite] < n)
                                continue;
                            var splitX = reverse ? other[opposite] : x;
                            var splitY = reverse ? splitX - (delta - k) : y;
                            if (splitX < 0 || splitX > n || splitY < 0 || splitY > m ||
                                (splitX == 0 && splitY == 0) || (splitX == n && splitY == m))
                                return null;
                            return new(part.LeftStart + splitX, 0, part.RightStart + splitY, 0);
                        }
                    }
                }
            }
            return null;
        }
        finally
        {
            ArrayPool<int>.Shared.Return(forward);
            ArrayPool<int>.Shared.Return(backward);
        }
    }
}
