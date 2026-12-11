using System.Collections.Immutable;
using System.Text;

namespace Syno.Files;

public sealed partial record TextComparison
{
    private const int MaxHighlightLength = 64 * 1024;
    private const int HighlightWorkLimit = 32 * 1024;

    private TextComparisonRow Highlight(TextComparisonLine? left, TextComparisonLine? right, CancellationToken token)
    {
        if (left is not { } a || right is not { } b || Math.Max(a.Text.Length, b.Text.Length) > MaxHighlightLength)
            return new(MarkWhole(left), MarkWhole(right), true);

        var keys = new Dictionary<string, int>(Comparer(_options));
        var leftEnds = new List<int>();
        var rightEnds = new List<int>();
        var leftKeys = WordKeys(a.Text.Span, keys, leftEnds, token);
        var rightKeys = WordKeys(b.Text.Span, keys, rightEnds, token);
        var (changes, _) = TextAlignment.Compare(leftKeys, rightKeys, token, HighlightWorkLimit);
        var leftMarks = ImmutableArray.CreateBuilder<TextMark>();
        var rightMarks = ImmutableArray.CreateBuilder<TextMark>();
        foreach (var change in changes)
        {
            AddMark(leftMarks, leftEnds, change.LeftStart, change.LeftCount);
            AddMark(rightMarks, rightEnds, change.RightStart, change.RightCount);
        }
        return new(a with { Marks = leftMarks.ToImmutable() }, b with { Marks = rightMarks.ToImmutable() }, true);
    }

    private int[] WordKeys(ReadOnlySpan<char> text, Dictionary<string, int> keys, List<int> ends, CancellationToken token)
    {
        var result = new List<int>();
        var lookup = keys.GetAlternateLookup<ReadOnlySpan<char>>();
        for (var at = 0; at < text.Length;)
        {
            if (result.Count % 4096 == 0)
                token.ThrowIfCancellationRequested();
            var kind = ReadKind(text[at..], out var width);
            var end = at + width;
            if (kind != WordKind.Other)
            {
                while (end < text.Length && ReadKind(text[end..], out width) == kind)
                    end += width;
            }
            var word = kind == WordKind.Space && _options.IgnoreRepeatedSpaces ? " ".AsSpan() : text[at..end];
            result.Add(Intern(word, lookup));
            ends.Add(end);
            at = end;
        }
        return result.ToArray();
    }

    private static WordKind ReadKind(ReadOnlySpan<char> text, out int width)
    {
        Rune.DecodeFromUtf16(text, out var rune, out width);
        if (rune.Value is ' ' or '\t')
            return WordKind.Space;
        return rune.Value == '_' || Rune.IsLetterOrDigit(rune) ? WordKind.Word : WordKind.Other;
    }

    private static TextComparisonLine? MarkWhole(TextComparisonLine? line) =>
        line is { } present && present.Text.Length > 0 ? present with { Marks = [new(0, present.Text.Length)] } : line;

    private static void AddMark(ImmutableArray<TextMark>.Builder marks, List<int> ends, int start, int count)
    {
        if (count == 0)
            return;
        var first = start == 0 ? 0 : ends[start - 1];
        var end = ends[start + count - 1];
        if (marks.Count > 0 && marks[^1].Start + marks[^1].Length == first)
            marks[^1] = new(marks[^1].Start, end - marks[^1].Start);
        else
            marks.Add(new(first, end - first));
    }

    private enum WordKind { Word, Space, Other }
}
