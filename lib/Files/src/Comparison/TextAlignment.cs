using System.Buffers;
using System.Collections.Immutable;

namespace Syno.Files;

/// <summary>A changed range in each input. An empty range represents an insertion on the other side.</summary>
public readonly record struct TextDifference(int LeftStart, int LeftCount, int RightStart, int RightCount)
{
    internal int LeftEnd => LeftStart + LeftCount;
    internal int RightEnd => RightStart + RightCount;
}

internal static partial class TextAlignment
{
    private const int MaxOccurrences = 64;
    private const int WorkLimit = 64 * 1024 * 1024;

    internal static (ImmutableArray<TextDifference> Changes, bool ReachedLimit) Compare(int[] left, int[] right,
        CancellationToken token, int workLimit = WorkLimit)
    {
        var run = new Run(left, right, token, workLimit);
        var changes = run.Compare(new(0, left.Length, 0, right.Length));
        return (changes, run.ReachedLimit);
    }

    internal sealed class Run(int[] left, int[] right, CancellationToken token, int workLimit = WorkLimit)
    {
        private readonly Stack<TextDifference> _pending = new();
        private readonly Work _work = new(token, workLimit);

        internal bool ReachedLimit { get; private set; }

        internal ImmutableArray<TextDifference> Compare(TextDifference range)
        {
            var changes = ImmutableArray.CreateBuilder<TextDifference>();
            _pending.Push(range);
            while (_pending.TryPop(out var part))
            {
                token.ThrowIfCancellationRequested();
                part = Trim(left, right, part, token);
                if (part.LeftCount == 0 || part.RightCount == 0)
                {
                    if (part.LeftCount != 0 || part.RightCount != 0)
                        Add(changes, part);
                    continue;
                }

                var anchor = FindAnchor(left, right, part, _work, out var hasCommon);
                if (anchor is { } match)
                    Split(_pending, part, match);
                else if (hasCommon && FindMiddle(left, right, part, _work) is { } middle)
                    Split(_pending, part, middle);
                else
                {
                    ReachedLimit |= hasCommon || _work.Exhausted;
                    Add(changes, part);
                }
            }
            return changes.ToImmutable();
        }
    }

    private static TextDifference Trim(int[] left, int[] right, TextDifference part, CancellationToken token)
    {
        var a = part.LeftStart;
        var b = part.RightStart;
        var endA = part.LeftEnd;
        var endB = part.RightEnd;
        while (a < endA && b < endB && left[a] == right[b])
        {
            if (a % 4096 == 0)
                token.ThrowIfCancellationRequested();
            a++;
            b++;
        }
        while (a < endA && b < endB && left[endA - 1] == right[endB - 1])
        {
            if (endA % 4096 == 0)
                token.ThrowIfCancellationRequested();
            endA--;
            endB--;
        }
        return new(a, endA - a, b, endB - b);
    }

    private static void Split(Stack<TextDifference> pending, TextDifference part, TextDifference anchor)
    {
        pending.Push(new(anchor.LeftEnd, part.LeftEnd - anchor.LeftEnd, anchor.RightEnd, part.RightEnd - anchor.RightEnd));
        pending.Push(new(part.LeftStart, anchor.LeftStart - part.LeftStart, part.RightStart, anchor.RightStart - part.RightStart));
    }

    private static void Add(ImmutableArray<TextDifference>.Builder changes, TextDifference part)
    {
        if (changes.Count > 0 && changes[^1].LeftEnd == part.LeftStart && changes[^1].RightEnd == part.RightStart)
        {
            var last = changes[^1];
            changes[^1] = new(last.LeftStart, last.LeftCount + part.LeftCount, last.RightStart, last.RightCount + part.RightCount);
        }
        else
            changes.Add(part);
    }

    private static TextDifference? FindAnchor(int[] left, int[] right, TextDifference part, Work work, out bool hasCommon)
    {
        hasCommon = false;
        if (!work.Take(part.LeftCount))
            return null;

        Dictionary<int, (int Head, int Count)> occurrences = new(Math.Min(part.LeftCount, 4096));
        var previous = ArrayPool<int>.Shared.Rent(part.LeftCount);
        try
        {
            for (var i = part.LeftStart; i < part.LeftEnd; i++)
            {
                if (i % 4096 == 0)
                    work.CheckCancellation();
                var key = left[i];
                var known = occurrences.TryGetValue(key, out var where);
                previous[i - part.LeftStart] = known ? where.Head : -1;
                occurrences[key] = (i, where.Count + 1);
            }

            TextDifference? best = null;
            var bestRank = (Count: int.MaxValue, NegativeLength: 0, Distance: int.MaxValue);
            for (var j = part.RightStart; j < part.RightEnd;)
            {
                if (!work.Take())
                    return best;
                if (!occurrences.TryGetValue(right[j], out var where))
                {
                    j++;
                    continue;
                }
                hasCommon = true;
                if (where.Count > MaxOccurrences)
                {
                    j++;
                    continue;
                }
                var next = j + 1;
                for (var i = where.Head; i >= 0; i = previous[i - part.LeftStart])
                {
                    if (!work.Take())
                        return best;
                    var startA = i;
                    var startB = j;
                    var endA = i + 1;
                    var endB = j + 1;
                    var least = where.Count;
                    while (startA > part.LeftStart && startB > part.RightStart && left[startA - 1] == right[startB - 1])
                    {
                        if (!work.Take())
                            return best;
                        startA--;
                        startB--;
                        least = Math.Min(least, occurrences[left[startA]].Count);
                    }
                    while (endA < part.LeftEnd && endB < part.RightEnd && left[endA] == right[endB])
                    {
                        if (!work.Take())
                            return best;
                        least = Math.Min(least, occurrences[left[endA]].Count);
                        endA++;
                        endB++;
                    }
                    var length = endA - startA;
                    // Central ties keep repeated equal-length anchors from splitting off one line at a time.
                    var rank = (least, -length, Math.Abs(startA + endA - part.LeftStart - part.LeftEnd) +
                        Math.Abs(startB + endB - part.RightStart - part.RightEnd));
                    if (rank.CompareTo(bestRank) < 0)
                    {
                        bestRank = rank;
                        best = new(startA, length, startB, length);
                    }
                    next = Math.Max(next, endB);
                }
                j = next;
            }
            return best;
        }
        finally
        {
            ArrayPool<int>.Shared.Return(previous);
        }
    }

    private sealed class Work(CancellationToken token, int limit)
    {
        private int _remaining = limit;
        private int _nextCheck = limit - 4096;

        public bool Exhausted => _remaining < 0;

        public bool Take(int count = 1)
        {
            _remaining -= count;
            if (_remaining <= _nextCheck)
            {
                token.ThrowIfCancellationRequested();
                _nextCheck = _remaining - 4096;
            }
            return !Exhausted;
        }

        public void CheckCancellation() => token.ThrowIfCancellationRequested();
    }
}
