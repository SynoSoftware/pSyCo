using System.Text;
using static Syno.Files.ViewerFormat;

namespace Syno.Files;

/// <summary>A line or a bounded part of a long line. End includes any line ending.</summary>
public readonly partial struct ViewerTextLine
{
    private const int MaxScalars = 10_000;
    internal const int Lookahead = MaxScalars * 4 + 4;

    private readonly ushort[]? _offsets;
    private readonly int _unitWidth;

    private ViewerTextLine(long start, long contentEnd, long end, string text, int unitWidth, ushort[]? offsets)
    {
        Start = start;
        ContentEnd = contentEnd;
        End = end;
        Text = text;
        _unitWidth = unitWidth;
        _offsets = offsets;
    }

    public long Start { get; }
    public long ContentEnd { get; }
    public long End { get; }
    public string Text { get; }

    /// <summary>Maps a UTF-16 caret index to its byte offset, snapping inside a scalar to its start.</summary>
    public long GetByteOffset(int textOffset)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(textOffset);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(textOffset, Text.Length);
        if (textOffset == Text.Length)
            return ContentEnd;
        var index = ScalarStart(textOffset);
        return Start + (_offsets is null ? index * _unitWidth : _offsets[index]);
    }

    /// <summary>Maps a file offset to a UTF-16 index in the visible text, with line endings outside the text.</summary>
    /// <remarks>Round up the end of a byte match to highlight a partly matched scalar.</remarks>
    public int GetTextOffset(long byteOffset, bool roundUp = false)
    {
        if (byteOffset <= Start)
            return 0;
        if (byteOffset >= ContentEnd)
            return Text.Length;

        var relative = (int)(byteOffset - Start);
        var index = _offsets is null
            ? Math.Min(relative / _unitWidth, Text.Length - 1)
            : Array.BinarySearch(_offsets, 0, Text.Length, (ushort)relative);
        if (index < 0)
            index = ~index - 1;
        index = ScalarStart(index);
        if (roundUp && byteOffset > GetByteOffset(index))
            return index + (char.IsHighSurrogate(Text[index]) ? 2 : 1);
        return index;
    }

    private int ScalarStart(int index) => index > 0 && char.IsLowSurrogate(Text[index]) ? index - 1 : index;

    internal static ViewerTextLine? Read(ReadOnlySpan<byte> bytes, bool atEnd, long start, ViewerDecoder decoder)
    {
        var range = Measure(bytes, atEnd, decoder);
        if (range is not { } line)
            return null;
        var content = bytes[..line.Content];
        if (decoder.UnitWidth == 2 || decoder.IsSingleByte || Ascii.IsValid(content))
            return new(start, start + line.Content, start + line.End, decoder.GetFixedWidthString(content), decoder.UnitWidth, null);

        var offsets = GC.AllocateUninitializedArray<ushort>(content.Length);
        var text = decoder.DecodeScalars(content, offsets);
        return new(start, start + line.Content, start + line.End, text, 1, offsets);
    }

    private static (int Content, int End)? Measure(ReadOnlySpan<byte> bytes, bool atEnd, ViewerDecoder decoder)
    {
        if (bytes.Length > Lookahead)
        {
            bytes = bytes[..Lookahead];
            atEnd = false;
        }
        var bigEndian = decoder.BigEndian;
        var unit = decoder.UnitWidth;
        var utf16 = unit == 2;
        var separator = utf16 ? FindUtf16Separator(bytes, bigEndian) : bytes.IndexOfAny((byte)'\r', (byte)'\n');
        var content = bytes[..(separator < 0 ? bytes.Length : separator)];
        var count = PieceLength(content, decoder);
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

    private static int PieceLength(ReadOnlySpan<byte> bytes, ViewerDecoder decoder)
    {
        if (bytes.Length <= MaxScalars * decoder.UnitWidth)
            return bytes.Length;
        if (decoder.IsSingleByte)
            return MaxScalars;

        var at = 0;
        for (var scalar = 0; scalar < MaxScalars && at < bytes.Length; scalar++)
        {
            decoder.Read(bytes[at..], out var consumed);
            at += consumed;
        }
        return at;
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
