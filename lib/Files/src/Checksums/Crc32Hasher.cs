using System.Buffers.Binary;

namespace Syno.Files;

/// <summary>The CRC32 of SFV files and ZIP: polynomial 0xEDB88320, reflected, eight bytes per step.</summary>
internal sealed class Crc32Hasher : ChecksumHasher
{
    private static readonly uint[] Table = BuildTable();
    private uint _crc = uint.MaxValue;

    internal override void Append(ReadOnlySpan<byte> data)
    {
        var crc = _crc;
        var table = Table.AsSpan();
        while (data.Length >= 8)
        {
            var one = BinaryPrimitives.ReadUInt32LittleEndian(data) ^ crc;
            var two = BinaryPrimitives.ReadUInt32LittleEndian(data[4..]);
            crc = table[7 * 256 + (int)(one & 0xFF)] ^ table[6 * 256 + (int)((one >> 8) & 0xFF)] ^
                table[5 * 256 + (int)((one >> 16) & 0xFF)] ^ table[4 * 256 + (int)(one >> 24)] ^
                table[3 * 256 + (int)(two & 0xFF)] ^ table[2 * 256 + (int)((two >> 8) & 0xFF)] ^
                table[256 + (int)((two >> 16) & 0xFF)] ^ table[(int)(two >> 24)];
            data = data[8..];
        }
        foreach (var value in data)
            crc = table[(int)((crc ^ value) & 0xFF)] ^ (crc >> 8);
        _crc = crc;
    }

    internal override byte[] Finish()
    {
        var result = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(result, ~_crc);
        _crc = uint.MaxValue;
        return result;
    }

    private static uint[] BuildTable()
    {
        var table = new uint[8 * 256];
        for (uint index = 0; index < 256; index++)
        {
            var value = index;
            for (var bit = 0; bit < 8; bit++)
                value = (value & 1) != 0 ? 0xEDB88320 ^ (value >> 1) : value >> 1;
            table[index] = value;
        }
        for (var slice = 1; slice < 8; slice++)
        {
            for (var index = 0; index < 256; index++)
            {
                var previous = table[(slice - 1) * 256 + index];
                table[slice * 256 + index] = (previous >> 8) ^ table[(int)(previous & 0xFF)];
            }
        }
        return table;
    }
}
