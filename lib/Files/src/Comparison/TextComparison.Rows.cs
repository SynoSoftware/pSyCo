using System.Collections.Immutable;

namespace Syno.Files;

public sealed partial record TextComparison
{
    private readonly record struct RowSpan(TextRowRange Rows, TextDifference Lines);

    private (ImmutableArray<TextDifference> Changes, bool ReachedLimit) AlignParts(
        int[] left, int[] right, int keyCount, CancellationToken token)
    {
        var run = new TextAlignment.Run(left, right, token);
        bool[]? frequent = null;
        if (Anchors.IsEmpty)
            return (Compare(new(0, left.Length, 0, right.Length)), run.ReachedLimit);

        var changes = ImmutableArray.CreateBuilder<TextDifference>();
        var a = 0;
        var b = 0;
        foreach (var anchor in Anchors)
        {
            var x = anchor.Left - 1;
            var y = anchor.Right - 1;
            changes.AddRange(Compare(new(a, x - a, b, y - b)));
            if (left[x] != right[y])
                changes.Add(new(x, 1, y, 1));
            a = x + 1;
            b = y + 1;
        }
        changes.AddRange(Compare(new(a, left.Length - a, b, right.Length - b)));
        return (changes.ToImmutable(), run.ReachedLimit);

        ImmutableArray<TextDifference> Compare(TextDifference part)
        {
            var aligned = run.Compare(part);
            return aligned.Length < 2 ? aligned
                : FoldFrequentLines(aligned, left, frequent ??= FrequentLines(left, right, keyCount, token), token);
        }
    }

    private static (ImmutableArray<RowSpan> Spans, int RowCount, ImmutableArray<TextRowRange> Differences) AlignRows(
        ImmutableArray<TextDifference> changes, int[] left, int[] right, CancellationToken token)
    {
        var spans = ImmutableArray.CreateBuilder<RowSpan>();
        var differences = ImmutableArray.CreateBuilder<TextRowRange>();
        var row = 0;
        var leftEnd = 0;
        var rightEnd = 0;
        for (var i = 0; i <= changes.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            var change = i < changes.Length ? changes[i] : new(left.Length, 0, right.Length, 0);
            var gap = change.LeftStart - leftEnd;
            if (gap > 0)
            {
                spans.Add(new(new(row, gap), new(leftEnd, gap, rightEnd, gap)));
                row += gap;
            }
            var count = Size(change);
            if (count == 0)
                break;

            spans.Add(new(new(row, count), change));
            var run = -1;
            for (var at = 0; at < Math.Min(change.LeftCount, change.RightCount); at++)
            {
                if (at % 4096 == 0)
                    token.ThrowIfCancellationRequested();
                if (left[change.LeftStart + at] != right[change.RightStart + at])
                {
                    if (run < 0)
                        run = at;
                }
                else if (run >= 0)
                {
                    AddDifference(row + run, row + at);
                    run = -1;
                }
            }
            if (run < 0)
                run = Math.Min(change.LeftCount, change.RightCount);
            if (run < count)
                AddDifference(row + run, row + count);
            row += count;
            leftEnd = change.LeftEnd;
            rightEnd = change.RightEnd;
        }
        return (spans.ToImmutable(), row, differences.ToImmutable());

        void AddDifference(int first, int end)
        {
            if (differences.Count > 0 && differences[^1].End == first)
                differences[^1] = new(differences[^1].FirstRow, end - differences[^1].FirstRow);
            else
                differences.Add(new(first, end - first));
        }
    }

    private static bool[] FrequentLines(int[] left, int[] right, int keyCount, CancellationToken token)
    {
        var frequent = new bool[keyCount];
        var counts = new int[keyCount];
        Count(left);
        Array.Clear(counts);
        Count(right);
        return frequent;

        void Count(int[] keys)
        {
            var minimum = Math.Max(3, (keys.Length + 49) / 50);
            for (var at = 0; at < keys.Length; at++)
            {
                if (at % 4096 == 0)
                    token.ThrowIfCancellationRequested();
                var key = keys[at];
                if (++counts[key] == minimum)
                    frequent[key] = true;
            }
        }
    }

    private static ImmutableArray<TextDifference> FoldFrequentLines(ImmutableArray<TextDifference> changes,
        int[] left, bool[] frequent, CancellationToken token)
    {
        var folded = ImmutableArray.CreateBuilder<TextDifference>();
        var last = changes[0];
        foreach (var next in changes.AsSpan()[1..])
        {
            token.ThrowIfCancellationRequested();
            var gap = next.LeftStart - last.LeftEnd;
            if (gap <= Math.Min(Size(last), Size(next)) && AllFrequent(left.AsSpan(last.LeftEnd, gap)))
                last = new(last.LeftStart, next.LeftEnd - last.LeftStart, last.RightStart, next.RightEnd - last.RightStart);
            else
            {
                folded.Add(last);
                last = next;
            }
        }
        folded.Add(last);
        return folded.ToImmutable();

        bool AllFrequent(ReadOnlySpan<int> gap)
        {
            for (var i = 0; i < gap.Length; i++)
            {
                if (i % 4096 == 0)
                    token.ThrowIfCancellationRequested();
                if (!frequent[gap[i]])
                    return false;
            }
            return true;
        }
    }

    private static int Size(TextDifference change) => Math.Max(change.LeftCount, change.RightCount);
}
