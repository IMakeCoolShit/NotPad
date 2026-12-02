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
/// <para>
/// <b>These are a wire format, not tuning knobs.</b> Changing an offset or a magic value makes
/// every recording a user has ever taken unreadable, with no error that says so until they try
/// to replay one. The version fields exist precisely so that new semantics can be added without
/// touching anything here: a reader accepts a larger <see cref="VERSION_MINOR"/> and ignores
/// what it does not understand.
/// </para>
/// <para>
/// The quality and cap values are separate, and those genuinely are tuning: they decide how big
/// a minute of recording is, and the caps are what stop a forgotten recording from filling a
/// disk.
/// </para>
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
    /// <para>
    /// <b>Every individual payload length was already checked; the frame count was not.</b> A
    /// minimal valid frame is 16 header bytes plus one payload byte, so a 256 MB file — exactly
    /// the import ceiling — built entirely of them yields about 15.8 million index entries, which
    /// is roughly 380 MB of <c>List&lt;RecordingFrameInfo&gt;</c> settled and 760 MB at the peak
    /// of its doubling. That falsified the format document's own promise that a crafted file
    /// cannot cause a large allocation.
    /// </para>
    /// <para>
    /// Hitting this is handled exactly like every other overrun: the scan stops and sets
    /// <c>IsTruncated</c>, so the frames indexed before it stay playable. A recording this
    /// application produced can never reach it.
    /// </para>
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
