using System.Globalization;
using System.Text;

namespace Syno.Files;

public sealed partial class RenameRule
{
    private readonly record struct CounterPattern(long? Start, string? Letters, long? Step, int Every, int? Digits)
    {
        internal static CounterPattern? Parse(ReadOnlySpan<char> text)
        {
            long? start = null;
            string? letters = null;
            long? step = null;
            int? digits = null;
            var every = 1;
            var size = DigitsAtStart(text);
            if (size > 0)
            {
                if (!long.TryParse(text[..size], NumberStyles.None, CultureInfo.InvariantCulture, out var number))
                    return null;
                start = number;
            }
            else
            {
                while (size < text.Length && char.IsAsciiLetter(text[size]))
                    size++;
                if (size > 0)
                    letters = text[..size].ToString();
            }
            text = text[size..];
            if (!text.IsEmpty && text[0] is '+' or '-')
            {
                size = DigitsAtStart(text[1..]) + 1;
                if (!long.TryParse(text[..size], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var delta))
                    return null;
                step = delta;
                text = text[size..];
            }
            if (!text.IsEmpty && text[0] == '/')
            {
                size = DigitsAtStart(text[1..]) + 1;
                if (!Positive(text[1..size], out every))
                    return null;
                text = text[size..];
            }
            if (!text.IsEmpty && text[0] == ':')
            {
                if (text[1..].SequenceEqual("a"))
                    digits = 0;
                else if (Positive(text[1..], out var width) && width <= 10)
                    digits = width;
                else
                    return null;
                text = [];
            }
            return text.IsEmpty ? new(start, letters, step, every, digits) : null;
        }
    }

    private readonly record struct CounterPosition(int Index, int Count, RenameCounter Fields)
    {
        internal void Append(StringBuilder output, CounterPattern pattern)
        {
            var step = pattern.Step ?? Fields.Step;
            var delta = Saturate((Int128)step * (Index / pattern.Every));
            if (pattern.Letters is { } letters)
            {
                AppendLetters(output, letters, delta);
                return;
            }

            var start = pattern.Start ?? Fields.Start;
            var value = Saturate((Int128)start + delta);
            var digits = pattern.Digits ?? Fields.Digits ?? 0;
            if (digits == 0)
            {
                var end = Saturate((Int128)start + Saturate((Int128)step * ((Count - 1) / pattern.Every)));
                digits = Math.Max(Width(start), Width(end));
            }
            AppendNumber(output, value, digits);
        }

        internal void AppendCount(StringBuilder output, char kind)
        {
            if (kind == '3')
                (this with { Index = Count - 1 }).Append(output, new(null, null, null, 1, null));
            else
                AppendNumber(output, Count, kind == '2' ? Fields.Digits ?? 0 : 0);
        }

        private static void AppendLetters(StringBuilder output, string start, long delta)
        {
            var value = 0L;
            foreach (var letter in start)
                value = Saturate((Int128)value * 26 + char.ToLowerInvariant(letter) - 'a');
            value = Math.Max(0, Saturate((Int128)value + delta));
            var length = start.Length;
            var digits = 1;
            for (var left = value; left >= 26; left /= 26)
                digits++;
            length = Math.Max(length, digits);
            var first = char.IsAsciiLetterUpper(start[0]) ? 'A' : 'a';
            var offset = output.Length;
            output.Append(first, length);
            for (var at = offset + length - 1; value > 0; at--, value /= 26)
                output[at] = (char)(first + value % 26);
        }

        private static void AppendNumber(StringBuilder output, long value, int width)
        {
            if (value < 0)
                output.Append('-');
            var digits = Abs(value).ToString(CultureInfo.InvariantCulture);
            output.Append('0', Math.Max(0, width - digits.Length)).Append(digits);
        }

        private static int Width(long value)
        {
            var width = 1;
            for (var number = Abs(value); number >= 10; number /= 10)
                width++;
            return width;
        }

        private static ulong Abs(long value) => value < 0 ? (ulong)(-(Int128)value) : (ulong)value;

        private static long Saturate(Int128 value) => (long)Int128.Clamp(value, long.MinValue, long.MaxValue);
    }
}
