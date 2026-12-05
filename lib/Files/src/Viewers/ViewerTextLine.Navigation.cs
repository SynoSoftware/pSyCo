using System.Text;
using static Syno.Files.ViewerFormat;

namespace Syno.Files;

public readonly partial record struct ViewerTextLine
{
    internal static int UnitWidth(Encoding encoding) => encoding.CodePage is 1200 or 1201 ? 2 : 1;

    internal static int Locate(ReadOnlySpan<byte> bytes, int position, bool atStart, bool atEnd, bool previous, Encoding encoding)
    {
        if (position == 0 || (!previous && position == bytes.Length))
            return position;

        var unit = UnitWidth(encoding);
        var bigEndian = encoding.CodePage == 1201;
        var aligned = position - position % unit;
        if (previous)
        {
            if (position == aligned && position >= unit)
            {
                var before = UnitAt(bytes, position - unit, unit, bigEndian);
                if (before is '\r' or '\n')
                    position -= unit;
                if (before == '\n' && position >= unit && UnitAt(bytes, position - unit, unit, bigEndian) == '\r')
                    position -= unit;
            }
            bytes = bytes[..position];
            atEnd = true;
        }
        else if (aligned >= unit && bytes.Length - aligned >= unit && UnitAt(bytes, aligned, unit, bigEndian) == '\n' &&
            UnitAt(bytes, aligned - unit, unit, bigEndian) == '\r')
        {
            return aligned + unit;
        }

        var anchor = AfterLastSeparator(bytes[..position], unit, bigEndian);
        // A run with no separator inside the window has no known global piece grid.
        if (anchor == 0 && !atStart)
        {
            if (encoding.IsSingleByte)
                return previous ? Math.Max(0, position - MaxScalars) : position;
            if (unit == 2 || encoding.CodePage == 65001)
                return previous ? BackOnePiece(bytes, unit, bigEndian) : AlignForward(bytes, position, unit, bigEndian);
        }

        while (anchor < position && Measure(bytes[anchor..], atEnd, encoding) is { } line)
        {
            var end = anchor + line.End;
            if (previous && end >= position)
                break;
            anchor = end;
        }
        return anchor;
    }

    private static int AfterLastSeparator(ReadOnlySpan<byte> bytes, int unit, bool bigEndian)
    {
        if (unit == 1)
            return bytes.LastIndexOfAny((byte)'\r', (byte)'\n') + 1;
        for (var at = bytes.Length - bytes.Length % unit - unit; at >= 0; at -= unit)
        {
            if (ReadUtf16Unit(bytes[at..], bigEndian) is '\r' or '\n')
                return at + unit;
        }
        return 0;
    }

    private static int BackOnePiece(ReadOnlySpan<byte> before, int unit, bool bigEndian)
    {
        var at = before.Length;
        for (var count = 0; count < MaxScalars && at > 0; count++)
        {
            if (unit == 1)
            {
                Rune.DecodeLastFromUtf8(before[..at], out _, out var consumed);
                at -= consumed;
            }
            else if (at % unit != 0)
                at--;
            else
                at -= at >= 4 && Utf16ScalarLength(before[(at - 4)..at], bigEndian) == 4 ? 4 : 2;
        }
        return at;
    }

    private static int AlignForward(ReadOnlySpan<byte> bytes, int position, int unit, bool bigEndian)
    {
        if (unit == 2)
        {
            var at = position - position % unit;
            if (at >= unit && bytes.Length - at >= unit && Utf16ScalarLength(bytes[(at - unit)..], bigEndian) == 4)
                return at + unit;
            return position == at ? at : at + Utf16ScalarLength(bytes[at..], bigEndian);
        }

        for (var at = Math.Max(0, position - 3); at < position; at++)
        {
            Rune.DecodeFromUtf8(bytes[at..], out _, out var consumed);
            if (at + consumed > position)
                return at + consumed;
        }
        return position;
    }

    private static char UnitAt(ReadOnlySpan<byte> bytes, int offset, int unit, bool bigEndian) =>
        unit == 2 ? ReadUtf16Unit(bytes[offset..], bigEndian) : (char)bytes[offset];

    private static int Utf16ScalarLength(ReadOnlySpan<byte> bytes, bool bigEndian)
    {
        DecodeUtf16(bytes, bigEndian, out var consumed);
        return consumed;
    }
}
