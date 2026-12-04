using System.Buffers.Binary;

namespace NotPad.Core;

/// <summary>Standard IEEE 802.3 CRC-32.</summary>
/// <remarks>
/// Two jobs: the integrity check on every <c>.nxrec</c> frame, and the recorder's duplicate-frame detector, where a
/// collision only costs one redundant frame (so a cryptographic hash is not needed).
/// <see cref="Compute"/> uses the vectorised <see cref="System.IO.Hashing.Crc32"/>; <see cref="Append"/> keeps a table
/// loop because the BCL type cannot be seeded with a running state. <c>Crc32Tests</c> pins both to the IEEE vectors.
/// </remarks>
internal static class Crc32
{
    private const uint POLYNOMIAL = 0xEDB88320u;
    private const int TABLE_LENGTH = 256;

    private static readonly uint[] _table = BuildTable();

    /// <summary>CRC-32 of <paramref name="data"/>. Zero for an empty input.</summary>
    internal static uint Compute(ReadOnlySpan<byte> data)
    {
        Span<byte> hash = stackalloc byte[sizeof(uint)];
        System.IO.Hashing.Crc32.Hash(data, hash);

        // The BCL writes the digest in the little-endian byte order the CRC-32 wire format uses;
        // every consumer here wants the numeric value.
        return BinaryPrimitives.ReadUInt32LittleEndian(hash);
    }

    /// <summary>
    /// Continues a CRC. <paramref name="seed"/> is the finalised CRC of everything before
    /// <paramref name="data"/>, so <c>Append(Compute(a), b) == Compute(a + b)</c>.
    /// </summary>
    internal static uint Append(uint seed, ReadOnlySpan<byte> data)
    {
        var crc = ~seed;
        var table = _table;

        foreach (var value in data)
        {
            crc = (crc >> 8) ^ table[(byte)(crc ^ value)];
        }

        return ~crc;
    }

    private static uint[] BuildTable()
    {
        var table = new uint[TABLE_LENGTH];

        for (var index = 0; index < TABLE_LENGTH; index++)
        {
            var entry = (uint)index;

            for (var bit = 0; bit < 8; bit++)
            {
                entry = (entry & 1) != 0 ? (entry >> 1) ^ POLYNOMIAL : entry >> 1;
            }

            table[index] = entry;
        }

        return table;
    }
}
