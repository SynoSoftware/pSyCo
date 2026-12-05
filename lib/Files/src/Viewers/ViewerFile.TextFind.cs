using System.Text;

namespace Syno.Files;

public sealed partial class ViewerFile
{
    public const int MaxFindTextLength = 4 * 1024;

    /// <summary>Searches decoded text by byte position in the selected encoding.</summary>
    /// <remarks>Forward includes the requested start. Backward finds the last match that starts before it.</remarks>
    public Task<ViewerMatch?> FindTextAsync(string text, long offset, ViewerFindDirection direction,
        bool matchCase = false, bool wholeWords = false, ViewerEncoding? encoding = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(text);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(text.Length, MaxFindTextLength);
        ValidateFind(offset, direction);
        return Task.Run(() =>
        {
            var decoder = ViewerFormat.DecodeWith(encoding ?? Format.Encoding);
            var pattern = new TextFind(text, matchCase, wholeWords, GetTextStart(encoding), decoder);
            return FindCoreAsync(pattern, offset, direction, cancellationToken);
        }, cancellationToken);
    }

    private sealed class TextFind : FindPattern
    {
        private readonly Rune[] _needle;
        private readonly int[] _prefix;
        private readonly Encoding _encoding;
        private readonly bool _matchCase;
        private readonly bool _wholeWords;
        private readonly Rune[]? _singleBytes;
        private readonly bool[]? _leadBytes;

        public TextFind(string text, bool matchCase, bool wholeWords, int start, Encoding encoding)
            : base(start, IsDoubleByte(encoding) ? 256 : 4, 4 * text.Length + 4, ViewerTextLine.UnitWidth(encoding), 1)
        {
            _matchCase = matchCase;
            _wholeWords = wholeWords;
            _encoding = encoding;
            _needle = text.EnumerateRunes().Select(Fold).ToArray();
            _prefix = PrefixLengths();

            if (encoding.IsSingleByte)
            {
                _singleBytes = new Rune[256];
                Span<byte> input = stackalloc byte[1];
                Span<char> chars = stackalloc char[2];
                for (var value = 0; value < _singleBytes.Length; value++)
                {
                    input[0] = (byte)value;
                    var count = encoding.GetChars(input, chars);
                    Rune.DecodeFromUtf16(chars[..count], out _singleBytes[value], out _);
                }
            }
            else if (IsDoubleByte(encoding))
                _leadBytes = GetLeadBytes(encoding);
        }

        public override ViewerMatch? Match(ReadOnlySpan<byte> window, int from, int to, bool backward, bool atStart)
        {
            Span<int> starts = stackalloc int[_needle.Length];
            Span<bool> previousWord = stackalloc bool[_needle.Length];
            var previousIsWord = false;
            var matched = 0;
            var slot = 0;
            ViewerMatch? last = null;
            var at = _leadBytes is not null && !atStart ? CharacterBoundary(window, from, _leadBytes) : 0;
            while (at < window.Length && (at < to || matched != 0))
            {
                var current = Decode(window[at..], out var size);
                var end = at + size;
                if (at >= from)
                {
                    starts[slot] = at;
                    previousWord[slot] = previousIsWord;
                    if (++slot == starts.Length)
                        slot = 0;

                    var folded = Fold(current);
                    while (matched > 0 && folded != _needle[matched])
                        matched = _prefix[matched - 1];
                    if (folded == _needle[matched])
                        matched++;
                    if (matched == _needle.Length)
                    {
                        var start = starts[slot];
                        if (start < to && (!_wholeWords || (!previousWord[slot] &&
                            (end == window.Length || !IsWord(Decode(window[end..], out _))))))
                        {
                            last = new(start, end);
                            if (!backward)
                                return last;
                        }
                        matched = _prefix[matched - 1];
                    }
                }
                previousIsWord = _wholeWords && IsWord(current);
                at = end;
            }
            return last;
        }

        private int[] PrefixLengths()
        {
            var lengths = new int[_needle.Length];
            var matched = 0;
            // After a mismatch, retain the longest suffix that is also a prefix of the query.
            for (var at = 1; at < _needle.Length; at++)
            {
                while (matched > 0 && _needle[at] != _needle[matched])
                    matched = lengths[matched - 1];
                if (_needle[at] == _needle[matched])
                    matched++;
                lengths[at] = matched;
            }
            return lengths;
        }

        private Rune Fold(Rune value) => _matchCase ? value : Rune.ToUpperInvariant(value);

        private static bool IsWord(Rune value) => Rune.IsLetterOrDigit(value) || value.Value == '_';

        private static bool IsDoubleByte(Encoding encoding) => !encoding.IsSingleByte && encoding.CodePage is not (65001 or 1200 or 1201);

        private Rune Decode(ReadOnlySpan<byte> bytes, out int consumed)
        {
            if (UnitWidth == 2)
                return ViewerFormat.DecodeUtf16(bytes, _encoding.CodePage == 1201, out consumed);
            if (_encoding.CodePage == 65001)
            {
                Rune.DecodeFromUtf8(bytes, out var value, out consumed);
                return value;
            }
            consumed = 1;
            if (_singleBytes is not null)
                return _singleBytes[bytes[0]];

            var width = _leadBytes![bytes[0]] && bytes.Length > 1 ? 2 : 1;
            Span<char> chars = stackalloc char[2];
            var count = _encoding.GetChars(bytes[..width], chars);
            Rune.DecodeFromUtf16(chars[..count], out var rune, out var used);
            if (used == count)
                consumed = width;
            return rune;
        }

        private static bool[] GetLeadBytes(Encoding encoding)
        {
            var leads = new bool[256];
            var decoder = encoding.GetDecoder();
            Span<byte> input = stackalloc byte[1];
            Span<char> chars = stackalloc char[2];
            for (var value = 0; value < leads.Length; value++)
            {
                input[0] = (byte)value;
                decoder.Convert(input, chars, false, out _, out var used, out _);
                leads[value] = used == 0;
                decoder.Reset();
            }
            return leads;
        }

        private static int CharacterBoundary(ReadOnlySpan<byte> window, int from, bool[] leadBytes)
        {
            // A byte that cannot be a lead ends a character even if it was a trail byte.
            for (var at = from - 2; at >= 0; at--)
            {
                if (!leadBytes[window[at]])
                    return at + 1;
            }
            return 0;
        }
    }
}
