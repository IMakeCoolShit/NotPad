namespace NotPad.Core.Recording;

/// <summary>What an attachment row needs to know about a recording, read without indexing it.</summary>
/// <remarks>
/// <para>
/// Produced by <c>RecordingReader.ReadMetadata</c>. Every field lives in the file header or the
/// trailer, which is why reading them does not require the O(n) frame scan that
/// <c>RecordingReader.Open</c> performs — importing a recording and rendering its first-frame
/// thumbnail both used to build the whole index to learn four numbers.
/// </para>
/// <para>
/// <see cref="DurationMs"/> and <see cref="FrameCount"/> are already clamped to zero or more, so
/// a crafted file cannot put a negative duration on an attachment row where it would be
/// displayed for ever.
/// </para>
/// </remarks>
internal readonly record struct RecordingMetadata(
    int Width,
    int Height,
    int DurationMs,
    int FrameCount,
    bool IsFinalized);
