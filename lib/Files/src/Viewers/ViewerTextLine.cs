using System.Buffers;
using System.Text;
using static Syno.Files.ViewerFormat;

namespace Syno.Files;

/// <summary>A line or a bounded part of a long line. End includes any line ending.</summary>
public readonly partial record struct ViewerTextLine(long Start, long ContentEnd, long End, string Text)
{
    private const int MaxScalars = 10_000;
    internal const int Lookahead = MaxScalars * 4 + 4;

    internal static ViewerTextLine? Read(ReadOnlySpan<byte> bytes, bool atEnd, long start, Encoding encoding)
    {
        var range = Measure(bytes, atEnd, encoding);
        if (range is not { } line)
            return null;
        return new(start, start + line.Content, start + line.End, encoding.GetString(bytes[..line.Content]));
    }

    private static (int Content, int End)? Measure(ReadOnlySpan<byte> bytes, bool atEnd, Encoding encoding)
    {
        if (bytes.Length > Lookahead)
        {
            bytes = bytes[..Lookahead];
            atEnd = false;
        }
        var bigEndian = encoding.CodePage == 1201;
        var unit = UnitWidth(encoding);
        var utf16 = unit == 2;
        var separator = utf16 ? FindUtf16Separator(bytes, bigEndian) : bytes.IndexOfAny((byte)'\r', (byte)'\n');
        var content = bytes[..(separator < 0 ? bytes.Length : separator)];
        var count = PieceLength(content, encoding, utf16, bigEndian);
        var end = count;
        if (count == content.Length)
        {
            if (separator < 0)
            {
                if (!atEnd)
                    return null;
            }
            else
            {
                end += unit;
                var value = utf16 ? ReadUtf16Unit(bytes[separator..], bigEndian) : (char)bytes[separator];
                if (value == '\r')
                {
                    if (bytes.Length - end < unit && !atEnd)
                        return null;
                    if (bytes.Length - end >= unit && (utf16 ? ReadUtf16Unit(bytes[end..], bigEndian) : (char)bytes[end]) == '\n')
                        end += unit;
                }
            }
        }
        return (count, end);
    }

    private static int PieceLength(ReadOnlySpan<byte> bytes, Encoding encoding, bool utf16, bool bigEndian)
    {
        if (bytes.Length <= MaxScalars * (utf16 ? 2 : 1))
            return bytes.Length;
        if (encoding.IsSingleByte)
            return MaxScalars;

        if (utf16 || encoding.CodePage == 65001)
        {
            var at = 0;
            for (var scalar = 0; scalar < MaxScalars && at < bytes.Length; scalar++)
            {
                int consumed;
                if (utf16)
                    DecodeUtf16(bytes[at..], bigEndian, out consumed);
                else
                    Rune.DecodeFromUtf8(bytes[at..], out _, out consumed);
                at += consumed;
            }
            return at;
        }

        var chars = ArrayPool<char>.Shared.Rent(MaxScalars);
        try
        {
            encoding.GetDecoder().Convert(bytes, chars.AsSpan(0, MaxScalars), true, out var consumed, out _, out _);
            return consumed;
        }
        finally
        {
            ArrayPool<char>.Shared.Return(chars);
        }
    }

    private static int FindUtf16Separator(ReadOnlySpan<byte> bytes, bool bigEndian)
    {
        for (var at = 0; at + 1 < bytes.Length; at += 2)
        {
            if (ReadUtf16Unit(bytes[at..], bigEndian) is '\r' or '\n')
                return at;
        }
        return -1;
    }
}
