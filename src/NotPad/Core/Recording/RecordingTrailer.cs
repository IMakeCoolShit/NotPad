using System.Buffers.Binary;

namespace NotPad.Core.Recording;

/// <summary>The optional 24-byte trailer, present only on a cleanly finished recording.</summary>
/// <remarks>
/// <para>
/// <b><see cref="DurationMs"/> is wall-clock elapsed time at Stop, not the last frame's
/// timestamp.</b> Duplicate frames are elided, so a recording that ends on ten motionless
/// seconds has no frames in those ten seconds — and must still report them, or the player would
/// cut the recording short exactly where the user was staring at the frozen UI they were trying
/// to demonstrate.
/// </para>
/// <para>
/// The trailer carries its own CRC because it sits at the end of a file that may have been
/// truncated mid-write. Checking it is how the reader distinguishes "finished" from "the last
/// 24 bytes happen to start with NXTR".
/// </para>
/// </remarks>
internal readonly record struct RecordingTrailer(int FrameCount, int DurationMs, long FirstFrameOffset)
{
    private const int FRAME_COUNT_OFFSET = 4;
    private const int DURATION_OFFSET = 8;
    private const int FIRST_FRAME_OFFSET_OFFSET = 12;
    private const int CRC_OFFSET = 20;

    /// <summary>Bytes covered by the trailer CRC: everything before the CRC field itself.</summary>
    private const int CRC_COVERED_LENGTH = 20;

    internal static RecordingTrailer Create(int frameCount, int durationMs) =>
        new(frameCount, durationMs, RecordingFormat.FIRST_FRAME_OFFSET);

    public void WriteTo(Span<byte> destination)
    {
        if (destination.Length < RecordingFormat.TRAILER_LENGTH)
        {
            throw new ArgumentException(
                $"A recording trailer needs {RecordingFormat.TRAILER_LENGTH} bytes but only {destination.Length} were given.",
                nameof(destination));
        }

        destination.Slice(0, RecordingFormat.TRAILER_LENGTH).Clear();
        RecordingFormat.TrailerMagic.CopyTo(destination);

        BinaryPrimitives.WriteInt32LittleEndian(destination.Slice(FRAME_COUNT_OFFSET, 4), FrameCount);
        BinaryPrimitives.WriteInt32LittleEndian(destination.Slice(DURATION_OFFSET, 4), DurationMs);
        BinaryPrimitives.WriteInt64LittleEndian(destination.Slice(FIRST_FRAME_OFFSET_OFFSET, 8), FirstFrameOffset);

        var crc = Crc32.Compute(destination.Slice(0, CRC_COVERED_LENGTH));
        BinaryPrimitives.WriteUInt32LittleEndian(destination.Slice(CRC_OFFSET, 4), crc);
    }

    /// <summary>Reads and CRC-verifies a trailer. False means the file simply is not finalized.</summary>
    internal static bool TryRead(ReadOnlySpan<byte> source, out RecordingTrailer trailer)
    {
        trailer = default;

        if (source.Length < RecordingFormat.TRAILER_LENGTH)
        {
            return false;
        }

        if (!source.Slice(0, RecordingFormat.TRAILER_MAGIC_LENGTH).SequenceEqual(RecordingFormat.TrailerMagic))
        {
            return false;
        }

        var storedCrc = BinaryPrimitives.ReadUInt32LittleEndian(source.Slice(CRC_OFFSET, 4));
        if (storedCrc != Crc32.Compute(source.Slice(0, CRC_COVERED_LENGTH)))
        {
            return false;
        }

        trailer = new RecordingTrailer(
            BinaryPrimitives.ReadInt32LittleEndian(source.Slice(FRAME_COUNT_OFFSET, 4)),
            BinaryPrimitives.ReadInt32LittleEndian(source.Slice(DURATION_OFFSET, 4)),
            BinaryPrimitives.ReadInt64LittleEndian(source.Slice(FIRST_FRAME_OFFSET_OFFSET, 8)));

        return true;
    }
}
