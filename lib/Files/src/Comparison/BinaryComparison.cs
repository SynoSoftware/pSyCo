using System.Buffers;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Runtime.Versioning;
using static Syno.Files.ComparisonRead;

namespace Syno.Files;

public readonly record struct BinaryDifference(long FirstRow, long RowCount);

/// <summary>Differences between the captured lengths of two open files, grouped by adjacent hex rows.</summary>
[SupportedOSPlatform("windows")]
public sealed partial class BinaryComparison
{
    private const int MaxStoredDifferences = 200_000;

    private readonly ViewerFile _left;
    private readonly ViewerFile _right;

    private BinaryComparison(ViewerFile left, ViewerFile right, long leftLength, long rightLength,
        long differenceCount, ImmutableArray<BinaryDifference> differences)
    {
        _left = left;
        _right = right;
        LeftLength = leftLength;
        RightLength = rightLength;
        DifferenceCount = differenceCount;
        Differences = differences;
    }

    public long LeftLength { get; }
    public long RightLength { get; }
    public long RowCount => RowsForBytes(Math.Max(LeftLength, RightLength));
    public long DifferenceCount { get; }
    public bool IsIdentical => DifferenceCount == 0;

    /// <summary>The first groups of differences. DifferenceCount includes those beyond this bounded list.</summary>
    public ImmutableArray<BinaryDifference> Differences { get; }

    /// <summary>Compares the open files at matching byte offsets and reports bytes compared in their shared extent.</summary>
    /// <remarks>The caller keeps both files open while scanning or reading comparison pages.</remarks>
    public static Task<BinaryComparison> ScanAsync(ViewerFile left, ViewerFile right, IProgress<long>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(left);
        ArgumentNullException.ThrowIfNull(right);
        return Task.Run(() => ScanCoreAsync(left, right, progress, cancellationToken), cancellationToken);
    }

    private static async Task<BinaryComparison> ScanCoreAsync(ViewerFile left, ViewerFile right, IProgress<long>? progress,
        CancellationToken token)
    {
        var leftLength = left.Length;
        var rightLength = right.Length;
        var common = Math.Min(leftLength, rightLength);
        var groups = new DifferencesBuilder();
        if (common > 0)
        {
            var capacity = (int)Math.Min(common, ViewerFile.MaxReadSize);
            var leftBytes = ArrayPool<byte>.Shared.Rent(capacity);
            var rightBytes = ArrayPool<byte>.Shared.Rent(capacity);
            var clock = progress is null ? null : Stopwatch.StartNew();
            try
            {
                for (long offset = 0; offset < common;)
                {
                    token.ThrowIfCancellationRequested();
                    var scan = offset != 0;
                    var size = (int)Math.Min(common - offset, scan ? capacity : ViewerFile.BlockSize);
                    await Task.WhenAll(ReadAsync(left, offset, leftBytes.AsMemory(0, size), token, scan),
                        ReadAsync(right, offset, rightBytes.AsMemory(0, size), token, scan)).ConfigureAwait(false);
                    CompareWindow(leftBytes.AsSpan(0, size), rightBytes.AsSpan(0, size), offset / ViewerHexRow.Width, groups);
                    offset += size;
                    if (offset < common && clock is { ElapsedMilliseconds: >= 100 })
                    {
                        progress!.Report(offset);
                        clock.Restart();
                    }
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(leftBytes);
                ArrayPool<byte>.Shared.Return(rightBytes);
            }
        }

        RequireLength(left, leftLength);
        RequireLength(right, rightLength);
        if (leftLength != rightLength)
            groups.Add(common / ViewerHexRow.Width, RowsForBytes(Math.Max(leftLength, rightLength)));
        token.ThrowIfCancellationRequested();
        progress?.Report(common);
        return new(left, right, leftLength, rightLength, groups.Count, groups.Finish());
    }

    private static void CompareWindow(ReadOnlySpan<byte> left, ReadOnlySpan<byte> right, long firstRow, DifferencesBuilder groups)
    {
        if (left.SequenceEqual(right))
            return;
        for (var at = 0; at < left.Length; at += ViewerHexRow.Width)
        {
            var count = Math.Min(ViewerHexRow.Width, left.Length - at);
            if (!left.Slice(at, count).SequenceEqual(right.Slice(at, count)))
            {
                var row = firstRow + at / ViewerHexRow.Width;
                groups.Add(row, row + 1);
            }
        }
    }

    private static long RowsForBytes(long length) => length == 0 ? 0 : (length - 1) / ViewerHexRow.Width + 1;

    private sealed class DifferencesBuilder
    {
        private readonly ImmutableArray<BinaryDifference>.Builder _first = ImmutableArray.CreateBuilder<BinaryDifference>();
        private long _start;
        private long _end;

        public long Count { get; private set; }

        public void Add(long start, long end)
        {
            if (Count > 0 && start <= _end)
            {
                _end = Math.Max(_end, end);
                return;
            }
            StoreCurrent();
            _start = start;
            _end = end;
            Count++;
        }

        public ImmutableArray<BinaryDifference> Finish()
        {
            StoreCurrent();
            return _first.ToImmutable();
        }

        private void StoreCurrent()
        {
            if (Count > 0 && _first.Count < MaxStoredDifferences)
                _first.Add(new(_start, _end - _start));
        }
    }
}
