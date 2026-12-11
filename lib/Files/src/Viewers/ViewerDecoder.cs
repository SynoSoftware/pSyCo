using System.Buffers;
using System.Text;

namespace Syno.Files;

internal sealed class ViewerDecoder
{
    private readonly Encoding _encoding;
    private readonly Rune[]? _singleBytes;
    private readonly bool[]? _leadBytes;

    public ViewerDecoder(Encoding encoding)
    {
        _encoding = encoding;
        if (IsUtf8 || UnitWidth == 2)
            return;

        _singleBytes = new Rune[256];
        _leadBytes = encoding.IsSingleByte ? null : new bool[256];
        var decoder = _leadBytes is null ? null : encoding.GetDecoder();
        Span<byte> input = stackalloc byte[1];
        Span<char> chars = stackalloc char[2];
        for (var value = 0; value < _singleBytes.Length; value++)
        {
            input[0] = (byte)value;
            var count = encoding.GetChars(input, chars);
            Rune.DecodeFromUtf16(chars[..count], out _singleBytes[value], out _);
            if (decoder is not null)
            {
                decoder.Convert(input, chars, false, out _, out var used, out _);
                _leadBytes![value] = used == 0;
                decoder.Reset();
            }
        }
    }

    public int CodePage => _encoding.CodePage;
    public bool IsUtf8 => CodePage == (int)ViewerEncoding.Utf8;
    public bool BigEndian => CodePage == (int)ViewerEncoding.Utf16BigEndian;
    public int UnitWidth => CodePage is (int)ViewerEncoding.Utf16LittleEndian or (int)ViewerEncoding.Utf16BigEndian ? 2 : 1;
    public bool IsSingleByte => _encoding.IsSingleByte;
    public int LookBehind => _leadBytes is null ? 4 : 256;

    internal Encoding GetStrictEncoder()
    {
        var encoding = (Encoding)_encoding.Clone();
        encoding.EncoderFallback = EncoderFallback.ExceptionFallback;
        return encoding;
    }

    public Rune Read(ReadOnlySpan<byte> bytes, out int consumed)
    {
        if (IsUtf8)
        {
            Rune.DecodeFromUtf8(bytes, out var value, out consumed);
            return value;
        }
        if (UnitWidth == 2)
            return ViewerFormat.DecodeUtf16(bytes, BigEndian, out consumed);

        consumed = 1;
        var first = bytes[0];
        if (_leadBytes is null || !_leadBytes[first] || bytes.Length == 1 || bytes[1] is 0x09 or 0x0d or 0x0a)
            return _singleBytes![first];

        Span<char> chars = stackalloc char[2];
        var count = _encoding.GetChars(bytes[..2], chars);
        Rune.DecodeFromUtf16(chars[..count], out var rune, out var used);
        if (used == count)
            consumed = 2;
        return rune;
    }

    public int StartBefore(ReadOnlySpan<byte> bytes, int from)
    {
        if (_leadBytes is null)
            return 0;
        // A byte that cannot lead ends a character whether it stood alone or was a trail byte.
        for (var at = from - 2; at >= 0; at--)
        {
            if (!_leadBytes[bytes[at]])
                return at + 1;
        }
        return 0;
    }

    public string GetFixedWidthString(ReadOnlySpan<byte> bytes) => _encoding.GetString(bytes);

    public string GetString(ReadOnlySpan<byte> bytes, CancellationToken token = default) =>
        _leadBytes is null || Ascii.IsValid(bytes) ? _encoding.GetString(bytes) : DecodeScalars(bytes, [], token);

    public string DecodeScalars(ReadOnlySpan<byte> bytes, Span<ushort> offsets, CancellationToken token = default)
    {
        var chars = ArrayPool<char>.Shared.Rent(bytes.Length);
        try
        {
            var written = 0;
            var nextCheck = 0;
            for (var at = 0; at < bytes.Length;)
            {
                if (at >= nextCheck)
                {
                    token.ThrowIfCancellationRequested();
                    nextCheck = at + ViewerFile.BlockSize;
                }
                var rune = Read(bytes[at..], out var consumed);
                var count = rune.EncodeToUtf16(chars.AsSpan(written));
                if (!offsets.IsEmpty)
                    offsets.Slice(written, count).Fill((ushort)at);
                at += consumed;
                written += count;
            }
            return new string(chars, 0, written);
        }
        finally
        {
            ArrayPool<char>.Shared.Return(chars);
        }
    }
}
