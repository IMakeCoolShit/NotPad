namespace NotPad.Core.Recording;

/// <summary>One entry in the in-memory frame index built by <see cref="RecordingReader"/>.</summary>
/// <remarks>
/// <para>
/// Sixteen bytes of index per frame, no payload. Opening a 400 MB recording therefore reads
/// roughly 16 bytes per frame rather than 400 MB, and seeking afterwards is a binary search
/// over this list. The CRC is carried here and checked only when the frame is actually read, so
/// scrubbing through a recording never has to hash data it is not going to display.
/// </para>
/// </remarks>
internal readonly record struct RecordingFrameInfo(
    long PayloadOffset,
    int PayloadLength,
    int TimestampMs,
    uint Crc32);
