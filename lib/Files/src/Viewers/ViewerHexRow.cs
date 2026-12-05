namespace Syno.Files;

public readonly record struct ViewerHexRow(long Offset, int ByteCount, string Text)
{
    public const int Width = 16;

    internal static ViewerHexRow Create(long length, long offset, ReadOnlySpan<byte> bytes)
    {
        const string digits = "0123456789ABCDEF";
        const int hexWidth = 3 * Width;
        var addressWidth = length >= 1L << 32 ? 16 : 8;
        var hexStart = addressWidth + 2;
        var asciiStart = hexStart + hexWidth + 2;
        Span<char> text = stackalloc char[asciiStart + bytes.Length];
        text.Fill(' ');
        offset.TryFormat(text[..addressWidth], out _, addressWidth == 16 ? "X16" : "X8");
        for (var column = 0; column < bytes.Length; column++)
        {
            var value = bytes[column];
            var hex = hexStart + 3 * column + column / 8;
            text[hex] = digits[value >> 4];
            text[hex + 1] = digits[value & 15];
            text[asciiStart + column] = value is >= 0x20 and <= 0x7e ? (char)value : '.';
        }
        return new(offset, bytes.Length, new string(text));
    }
}
