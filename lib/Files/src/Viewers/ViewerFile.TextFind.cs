using System.Text;

namespace Syno.Files;

public sealed record TextFindQuery(string Text, bool MatchCase = false, bool WholeWords = false)
{
    internal static bool IsWord(Rune value) => Rune.IsLetterOrDigit(value) || value.Value == '_';
}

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
            var decoder = ViewerEncodings.Resolve(encoding ?? Format.Encoding);
            var pattern = new TextFind(new(text, matchCase, wholeWords), GetTextStart(encoding), decoder);
            return FindCoreAsync(pattern, offset, direction, cancellationToken);
        }, cancellationToken);
    }

    private sealed class TextFind : FindPattern
    {
        private readonly Rune[] _needle;
        private readonly int[] _prefix;
        private readonly ViewerDecoder _decoder;
        private readonly bool _matchCase;
        private readonly bool _wholeWords;
        public TextFind(TextFindQuery query, int start, ViewerDecoder decoder)
            : base(start, decoder.LookBehind, 4 * query.Text.Length + 4, decoder.UnitWidth, 1)
        {
            _matchCase = query.MatchCase;
            _wholeWords = query.WholeWords;
            _decoder = decoder;
            _needle = query.Text.EnumerateRunes().Select(Fold).ToArray();
            _prefix = PrefixLengths();
        }

        public override ViewerMatch? Match(ReadOnlySpan<byte> window, int from, int to, bool backward, bool atStart)
        {
            Span<int> starts = stackalloc int[_needle.Length];
            Span<bool> previousWord = stackalloc bool[_needle.Length];
            var previousIsWord = false;
            var matched = 0;
            var slot = 0;
            ViewerMatch? last = null;
            var at = atStart ? 0 : _decoder.StartBefore(window, from);
            while (at < window.Length && (at < to || matched != 0))
            {
                var current = _decoder.Read(window[at..], out var size);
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
                            (end == window.Length || !TextFindQuery.IsWord(_decoder.Read(window[end..], out _))))))
                        {
                            last = new(start, end);
                            if (!backward)
                                return last;
                        }
                        matched = _prefix[matched - 1];
                    }
                }
                previousIsWord = _wholeWords && TextFindQuery.IsWord(current);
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
    }
}
