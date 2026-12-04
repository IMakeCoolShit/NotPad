namespace NotPad.Core.Recording;

/// <summary>One entry in the in-memory frame index built by <see cref="RecordingReader"/>.</summary>
/// <remarks>
/// Sixteen bytes of index per frame, no payload, so opening a large recording reads only the index
/// and seeking is a binary search. The CRC is checked only when the frame is actually read.
/// </remarks>
internal readonly record struct RecordingFrameInfo(
    long PayloadOffset,
    int PayloadLength,
    int TimestampMs,
    uint Crc32);
