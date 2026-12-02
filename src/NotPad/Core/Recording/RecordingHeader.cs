using System.Buffers.Binary;

namespace NotPad.Core.Recording;

/// <summary>The 32-byte file header at offset 0. All integers little-endian.</summary>
/// <remarks>
/// <para>
/// The header is written and flushed before the first frame, so a recording that dies one
/// millisecond in still produces a file that identifies itself. That is what lets the reader
/// treat "no frames" and "not a recording" as different outcomes.
/// </para>
/// </remarks>
internal readonly record struct RecordingHeader(
    ushort VersionMajor,
    ushort VersionMinor,
    int Width,
    int Height,
    RecordingCodec Codec,
    ushort Flags,
    long StartedUtcTicks)
{
    private const int VERSION_MAJOR_OFFSET = 8;
    private const int VERSION_MINOR_OFFSET = 10;
    private const int WIDTH_OFFSET = 12;
    private const int HEIGHT_OFFSET = 16;
    private const int CODEC_OFFSET = 20;
    private const int STARTED_TICKS_OFFSET = 24;

    public bool IsFinalized => (Flags & RecordingFormat.FLAG_FINALIZED) != 0;

    public DateTime StartedUtc => new(StartedUtcTicks, DateTimeKind.Utc);

    /// <summary>Builds the header a new recording starts with: current version, flags clear.</summary>
    internal static RecordingHeader Create(int width, int height, RecordingCodec codec, DateTime startedUtc) =>
        new(RecordingFormat.VERSION_MAJOR,
            RecordingFormat.VERSION_MINOR,
            width,
            height,
            codec,
            Flags: 0,
            startedUtc.ToUniversalTime().Ticks);

    public void WriteTo(Span<byte> destination)
    {
        if (destination.Length < RecordingFormat.HEADER_LENGTH)
        {
            throw new ArgumentException(
                $"A recording header needs {RecordingFormat.HEADER_LENGTH} bytes but only {destination.Length} were given.",
                nameof(destination));
        }

        destination.Slice(0, RecordingFormat.HEADER_LENGTH).Clear();
        RecordingFormat.FileMagic.CopyTo(destination);

        BinaryPrimitives.WriteUInt16LittleEndian(destination.Slice(VERSION_MAJOR_OFFSET, 2), VersionMajor);
        BinaryPrimitives.WriteUInt16LittleEndian(destination.Slice(VERSION_MINOR_OFFSET, 2), VersionMinor);
        BinaryPrimitives.WriteInt32LittleEndian(destination.Slice(WIDTH_OFFSET, 4), Width);
        BinaryPrimitives.WriteInt32LittleEndian(destination.Slice(HEIGHT_OFFSET, 4), Height);
        BinaryPrimitives.WriteUInt16LittleEndian(destination.Slice(CODEC_OFFSET, 2), (ushort)Codec);
        BinaryPrimitives.WriteUInt16LittleEndian(destination.Slice(RecordingFormat.HEADER_FLAGS_OFFSET, 2), Flags);
        BinaryPrimitives.WriteInt64LittleEndian(destination.Slice(STARTED_TICKS_OFFSET, 8), StartedUtcTicks);
    }

    /// <summary>
    /// Reads a header. Returns false for a wrong magic or an unreadable length; a newer
    /// <c>versionMinor</c> is accepted, because that is what forward compatibility means.
    /// </summary>
    internal static bool TryRead(ReadOnlySpan<byte> source, out RecordingHeader header)
    {
        header = default;

        if (source.Length < RecordingFormat.HEADER_LENGTH)
        {
            return false;
        }

        if (!source.Slice(0, RecordingFormat.FILE_MAGIC_LENGTH).SequenceEqual(RecordingFormat.FileMagic))
        {
            return false;
        }

        var startedTicks = BinaryPrimitives.ReadInt64LittleEndian(source.Slice(STARTED_TICKS_OFFSET, 8));

        // A tick count outside DateTime's range would throw from the StartedUtc property later,
        // in the player, rather than here where the file is being validated.
        if (startedTicks < DateTime.MinValue.Ticks || startedTicks > DateTime.MaxValue.Ticks)
        {
            startedTicks = 0;
        }

        header = new RecordingHeader(
            BinaryPrimitives.ReadUInt16LittleEndian(source.Slice(VERSION_MAJOR_OFFSET, 2)),
            BinaryPrimitives.ReadUInt16LittleEndian(source.Slice(VERSION_MINOR_OFFSET, 2)),
            BinaryPrimitives.ReadInt32LittleEndian(source.Slice(WIDTH_OFFSET, 4)),
            BinaryPrimitives.ReadInt32LittleEndian(source.Slice(HEIGHT_OFFSET, 4)),
            (RecordingCodec)BinaryPrimitives.ReadUInt16LittleEndian(source.Slice(CODEC_OFFSET, 2)),
            BinaryPrimitives.ReadUInt16LittleEndian(source.Slice(RecordingFormat.HEADER_FLAGS_OFFSET, 2)),
            startedTicks);

        return true;
    }
}
