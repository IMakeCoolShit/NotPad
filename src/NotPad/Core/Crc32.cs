using System.Buffers.Binary;

namespace NotPad.Core;

/// <summary>Standard IEEE 802.3 CRC-32.</summary>
/// <remarks>
/// <para>
/// This carries two unrelated jobs. It is the integrity check on every <c>.nxrec</c> frame
/// payload, and it is the duplicate-frame detector in the recorder: a frame whose CRC matches
/// the previous frame's is dropped without ever being encoded, which removes 60-90% of frames
/// during real bug triage and skips the expensive JPEG encode for all of them.
/// </para>
/// <para>
/// <b>A cryptographic hash was rejected for the second job.</b> SHA-256 over a 5.8 MB frame at
/// 8 fps is real CPU for a comparison whose only failure mode is a missed elision. A collision
/// means one duplicate frame is written — a wasted 40 KB, not a correctness problem.
/// </para>
/// <para>
/// <b><see cref="Compute"/> delegates to the vectorised <see cref="System.IO.Hashing.Crc32"/></b>
/// (0.42 ms against 12.2 ms for a table loop on an 8 MB frame, on the recorder's tick thread). The
/// output is bit-for-bit standard CRC-32; <c>Crc32Tests</c> pins it against the IEEE vectors.
/// </para>
/// <para>
/// <b><see cref="Append"/> keeps the table loop</b> because the BCL type cannot be seeded with a
/// running state. Only tests call it.
/// </para>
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
