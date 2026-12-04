namespace NotPad.Core.Recording;

/// <summary>What an attachment row needs to know about a recording, read without indexing it.</summary>
/// <remarks>
/// Produced by <c>RecordingReader.ReadMetadata</c> from the header and trailer alone, without the
/// frame scan. <see cref="DurationMs"/> and <see cref="FrameCount"/> are clamped to zero or more so a
/// crafted file cannot store a negative duration.
/// </remarks>
internal readonly record struct RecordingMetadata(
    int Width,
    int Height,
    int DurationMs,
    int FrameCount,
    bool IsFinalized);
