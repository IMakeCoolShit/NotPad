namespace NotPad.Core.Recording;

/// <summary>How the frames inside an <c>.nxrec</c> are encoded.</summary>
/// <remarks>
/// Persisted in the file header, so the numeric values are fixed forever. JPEG is what the
/// recorder writes; PNG exists because a lossless recording of a rendering bug is occasionally
/// worth its size, and because leaving room for it now is free.
/// </remarks>
internal enum RecordingCodec
{
    Jpeg = 1,
    Png = 2
}

/// <summary>The normative constants of the <c>.nxrec</c> container.</summary>
/// <remarks>
/// The offsets and magic values are a wire format: changing one makes every existing recording
/// unreadable. New semantics go behind a larger <see cref="VERSION_MINOR"/>, which readers accept.
/// The quality values and caps are tuning; the caps stop a forgotten recording filling a disk.
/// </remarks>
internal static class RecordingFormat
{
    // ---- Container layout: normative, never change ----

    /// <summary>ASCII <c>NXREC</c> followed by three zero bytes.</summary>
    internal static ReadOnlySpan<byte> FileMagic => [0x4E, 0x58, 0x52, 0x45, 0x43, 0x00, 0x00, 0x00];

    /// <summary>ASCII <c>FRM0</c>.</summary>
    internal static ReadOnlySpan<byte> FrameMagic => [0x46, 0x52, 0x4D, 0x30];

    /// <summary>ASCII <c>NXTR</c>.</summary>
    internal static ReadOnlySpan<byte> TrailerMagic => [0x4E, 0x58, 0x54, 0x52];

    internal const int FILE_MAGIC_LENGTH = 8;
    internal const int FRAME_MAGIC_LENGTH = 4;
    internal const int TRAILER_MAGIC_LENGTH = 4;

    internal const int HEADER_LENGTH = 32;
    internal const int FRAME_HEADER_LENGTH = 16;
    internal const int TRAILER_LENGTH = 24;

    /// <summary>Byte offsets of the fields inside a frame header, from the start of the header.</summary>
    /// <remarks>
    /// These live here rather than privately on the reader and the writer because the reader and
    /// the writer are the two halves of one wire format. Two private copies is exactly the shape
    /// that lets one be changed and the other not, and the result is a file this application
    /// writes and cannot read.
    /// </remarks>
    internal const int FRAME_TIMESTAMP_OFFSET = 4;

    internal const int FRAME_LENGTH_OFFSET = 8;

    internal const int FRAME_CRC_OFFSET = 12;

    /// <summary>Width of each field in a frame header. All four are 32 bits.</summary>
    internal const int FRAME_FIELD_LENGTH = 4;

    internal const ushort VERSION_MAJOR = 1;
    internal const ushort VERSION_MINOR = 0;

    /// <summary>Bit 0 of the header <c>flags</c> field: a valid trailer is present.</summary>
    internal const ushort FLAG_FINALIZED = 0x0001;

    /// <summary>Byte offset of the <c>flags</c> field, which is the writer's only backward seek.</summary>
    internal const int HEADER_FLAGS_OFFSET = 22;

    /// <summary>Where the first frame record begins. Recorded in the trailer for a future index.</summary>
    internal const long FIRST_FRAME_OFFSET = HEADER_LENGTH;

    /// <summary>
    /// 32 MB. A hard ceiling checked before any allocation, so a crafted or corrupted length
    /// field cannot make the reader try to allocate an arbitrary amount of memory.
    /// </summary>
    internal const int MAX_FRAME_PAYLOAD_BYTES = 32 * 1024 * 1024;

    /// <summary>
    /// Ceiling on the number of frames a reader will index: <see cref="MAX_RECORDING_SECONDS"/>
    /// at <see cref="MAX_FPS"/>, doubled for headroom.
    /// </summary>
    /// <remarks>
    /// Bounds the index a crafted file can make the reader allocate (millions of minimal frames would
    /// cost hundreds of MB). Hitting it stops the scan and sets <c>IsTruncated</c>, like any other
    /// overrun; a recording this application produced never reaches it.
    /// </remarks>
    internal const int MAX_FRAME_COUNT = MAX_RECORDING_SECONDS * MAX_FPS * 2;

    // ---- Recording quality and caps: tuning ----

    /// <summary>Longest edge a frame is downscaled to before encoding.</summary>
    internal const int MAX_FRAME_LONG_EDGE = 1920;

    internal const int DEFAULT_JPEG_QUALITY = 70;

    internal const int DEFAULT_FPS = 8;
    internal const int MIN_FPS = 1;
    internal const int MAX_FPS = 60;

    /// <summary>The three frame rates the Capture menu offers.</summary>
    internal const int FPS_30 = 30;
    internal const int FPS_45 = 45;
    internal const int FPS_60 = 60;

    internal const int LOW_QUALITY_FPS = 4;
    internal const int HIGH_QUALITY_FPS = 15;

    /// <summary>Ten minutes. The recording auto-stops and keeps everything written so far.</summary>
    internal const int MAX_RECORDING_SECONDS = 600;

    /// <summary>Two gigabytes, whichever cap is reached first.</summary>
    internal const long MAX_RECORDING_BYTES = 2L * 1024 * 1024 * 1024;

    /// <summary>Five minutes. A status-bar warning only; recording continues.</summary>
    internal const int SOFT_WARNING_SECONDS = 300;

    /// <summary>
    /// How often the writer flushes to the OS. Every frame would cost a syscall per frame for no
    /// benefit; never would put the last second of a crashed recording in a buffer that dies with
    /// the process, which is precisely the case this format exists to survive.
    /// </summary>
    internal const int FLUSH_EVERY_FRAMES = 8;

    /// <summary>Frame interval in milliseconds for a given rate, rounded down.</summary>
    internal static int GetFrameIntervalMs(int framesPerSecond) =>
        1000 / Math.Clamp(framesPerSecond, MIN_FPS, MAX_FPS);
}
