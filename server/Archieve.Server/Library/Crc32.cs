using System.Buffers.Binary;

namespace Archieve.Server.Library;

/// <summary>The checksum that 7z and ZIP note for every file, eight bytes at a time.</summary>
public static class Crc32
{
    private static readonly uint[][] Tables = Build();

    /// <summary>Goes on with a checksum, which starts at 0.</summary>
    public static uint Append(uint crc, ReadOnlySpan<byte> data)
    {
        var (t, value) = (Tables, ~crc);
        for (; data.Length >= 8; data = data[8..])
        {
            var low = value ^ BinaryPrimitives.ReadUInt32LittleEndian(data);
            var high = BinaryPrimitives.ReadUInt32LittleEndian(data[4..]);
            value = t[7][low & 0xFF] ^ t[6][(low >> 8) & 0xFF] ^ t[5][(low >> 16) & 0xFF] ^ t[4][low >> 24]
                ^ t[3][high & 0xFF] ^ t[2][(high >> 8) & 0xFF] ^ t[1][(high >> 16) & 0xFF] ^ t[0][high >> 24];
        }
        foreach (var b in data)
            value = t[0][(value ^ b) & 0xFF] ^ (value >> 8);
        return ~value;
    }

    private static uint[][] Build()
    {
        var tables = new uint[8][];
        tables[0] = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            var value = i;
            for (var bit = 0; bit < 8; bit++)
                value = (value & 1) != 0 ? 0xEDB88320 ^ (value >> 1) : value >> 1;
            tables[0][i] = value;
        }
        for (var n = 1; n < 8; n++)
            tables[n] = [.. tables[n - 1].Select(v => tables[0][v & 0xFF] ^ (v >> 8))];
        return tables;
    }
}
