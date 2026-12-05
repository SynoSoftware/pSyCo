using System.Buffers;
using System.Globalization;
using System.Text;

namespace Syno.Index;

internal static class SearchText
{
    internal static bool IsDiacritic(int value) => value is >= 0x0300 and <= 0x036f;

    internal static string Fold(string text)
    {
        if (Ascii.IsValid(text.AsSpan()))
            return text;

        var result = new StringBuilder(text.Length);
        var run = new StringBuilder(text.Length);
        var hasStarter = false;
        for (var offset = 0; offset < text.Length;)
        {
            if (!Rune.TryGetRuneAt(text, offset, out var rune))
            {
                Flush();
                result.Append(text[offset++]);
                hasStarter = false;
                continue;
            }

            offset += rune.Utf16SequenceLength;
            if (rune.IsAscii)
            {
                run.Append(char.ToLowerInvariant((char)rune.Value));
                hasStarter = true;
                continue;
            }

            foreach (var part in Decompose(rune).EnumerateRunes())
                foreach (var letter in Decompose(Rune.ToLowerInvariant(part)).EnumerateRunes())
                {
                    if (hasStarter && IsDiacritic(letter.Value))
                        continue;
                    hasStarter |= Rune.GetUnicodeCategory(letter) is not
                        (UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark);
                    run.Append(letter.Value switch
                    {
                        'ß' => "ss", 'æ' => "ae", 'œ' => "oe", 'ø' => "o", 'ł' => "l", 'đ' => "d",
                        'þ' => "th", 'ħ' => "h", 'ŧ' => "t", 'ŋ' => "n", 'ı' => "i", 'ς' => "σ",
                        _ => letter.ToString()
                    });
                }
        }
        Flush();
        return result.ToString();

        void Flush()
        {
            if (run.Length == 0)
                return;
            result.Append(run.ToString().Normalize(NormalizationForm.FormC));
            run.Clear();
        }
    }

    private static string Decompose(Rune rune)
    {
        var text = rune.ToString();
        if (rune.IsAscii)
            return text;
        var expanded = text.Normalize(NormalizationForm.FormKD);
        // A compatibility character must not turn into a path separator, drive colon or extension dot.
        return expanded.AsSpan().IndexOfAny("\\/:.") >= 0 ? text.Normalize(NormalizationForm.FormD) : expanded;
    }

    internal static bool StartsWithWord(ReadOnlySpan<char> text) =>
        Rune.DecodeFromUtf16(text, out var rune, out _) == OperationStatus.Done && IsWord(rune);

    private static bool EndsWithWord(ReadOnlySpan<char> text) =>
        Rune.DecodeLastFromUtf16(text, out var rune, out _) == OperationStatus.Done && IsWord(rune);

    private static bool IsWord(Rune rune) =>
        Rune.IsLetterOrDigit(rune) || Rune.GetUnicodeCategory(rune) is UnicodeCategory.LetterNumber or UnicodeCategory.OtherNumber;

    internal static int Find(string text, string needle, int from, StringComparison comparison, QueryMatch mode)
    {
        if (mode == QueryMatch.NameStart)
            return from == 0 && text.StartsWith(needle, comparison) ? 0 : -1;
        while (from <= text.Length)
        {
            var at = text.IndexOf(needle, from, comparison);
            if (at < 0)
                return -1;
            if (mode == QueryMatch.Anywhere || !EndsWithWord(text.AsSpan(0, at)) &&
                (mode != QueryMatch.WholeWords || !StartsWithWord(text.AsSpan(at + needle.Length))))
                return at;
            from = at + 1;
        }
        return -1;
    }

    internal static bool Glob(string text, string pattern, bool matchCase)
    {
        var comparison = matchCase ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        var at = 0;
        var part = 0;
        var afterStar = -1;
        var consumedByStar = 0;
        while (at < text.Length)
        {
            var width = Width(text, at);
            if (part < pattern.Length)
            {
                if (pattern[part] == '*')
                {
                    afterStar = ++part;
                    consumedByStar = at;
                    if (part == pattern.Length)
                        return true;
                    continue;
                }
                var tokenWidth = Width(pattern, part);
                if (pattern[part] == '?' ||
                    text.AsSpan(at, width).Equals(pattern.AsSpan(part, tokenWidth), comparison))
                {
                    part += tokenWidth;
                    at += width;
                    continue;
                }
            }
            if (afterStar < 0)
                return false;
            consumedByStar += Width(text, consumedByStar);
            at = consumedByStar;
            part = afterStar;
        }

        while (part < pattern.Length && pattern[part] == '*')
            part++;
        return part == pattern.Length;
    }

    private static int Width(string text, int index) => char.IsSurrogatePair(text, index) ? 2 : 1;
}
