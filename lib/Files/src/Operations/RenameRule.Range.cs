using System.Globalization;
using System.Text;

namespace Syno.Files;

public sealed partial class RenameRule
{
    private readonly record struct CharacterRange(int Start, int End, int Count, char Pad)
    {
        internal static CharacterRange? Parse(ReadOnlySpan<char> text)
        {
            if (text.IsEmpty)
                return default(CharacterRange);
            var pad = text[0] == ' ' || (text[0] == '0' && text.Length > 1) ? text[0] : '\0';
            if (pad != '\0')
                text = text[1..];
            var negative = text.StartsWith("-");
            if (negative)
                text = text[1..];
            var startLength = DigitsAtStart(text);
            if (!Positive(text[..startLength], out var position))
                return null;
            var start = negative ? -position : position;
            var rest = text[startLength..];
            if (rest.IsEmpty)
                return new(start, start, 0, pad);
            if (rest[0] == ',')
                return Positive(rest[1..], out var count) ? new(start, 0, count, pad) : null;
            if (rest[0] != '-')
                return null;

            var end = rest[1..];
            if (end.IsEmpty)
                return new(start, 0, 0, pad);
            var fromEnd = end[0] == '-';
            if (fromEnd && negative)
                return null;
            if (fromEnd)
                end = end[1..];
            return Positive(end, out var last) ? new(start, negative || fromEnd ? -last : last, 0, pad) : null;
        }

        internal bool Append(StringBuilder output, ReadOnlySpan<char> source)
        {
            if (Start == 0)
            {
                output.Append(source);
                return true;
            }

            var length = 0;
            foreach (var _ in source.EnumerateRunes())
                length++;
            var from = Start > 0 ? Start : (long)length + Start + 1;
            var to = Count > 0 ? from + Count - 1 : End == 0 ? length : End > 0 ? End : (long)length + End + 1;
            var first = Math.Max(1, from);
            var last = Math.Min(length, to);
            var available = Math.Max(0, last - first + 1);
            if (Pad != '\0')
            {
                var width = Count > 0 ? Count : End != 0 && Math.Sign(Start) == Math.Sign(End) ? (long)End - Start + 1 : 0;
                var missing = Math.Max(0, width - available);
                if (missing > MaxPathLength - output.Length)
                    return false;
                output.Append(Pad, (int)missing);
            }
            if (available == 0)
                return true;

            var at = 0;
            var offset = 0;
            var begin = 0;
            foreach (var rune in source.EnumerateRunes())
            {
                if (++at == first)
                    begin = offset;
                offset += rune.Utf16SequenceLength;
                if (at == last)
                    break;
            }
            output.Append(source[begin..offset]);
            return true;
        }
    }

    private static int DigitsAtStart(ReadOnlySpan<char> text)
    {
        var at = 0;
        while (at < text.Length && char.IsAsciiDigit(text[at]))
            at++;
        return at;
    }

    private static bool Positive(ReadOnlySpan<char> text, out int value) =>
        int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out value) && value > 0;
}
