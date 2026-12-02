namespace NotPad.Core.Recording;

/// <summary>One <c>-progress</c> block from ffmpeg: what it has encoded and how fast.</summary>
/// <remarks><see cref="OutTimeUs"/> is the media time written so far, in microseconds; <see cref="Speed"/> is 0 when ffmpeg says N/A.</remarks>
internal readonly record struct FfmpegProgress(long Frame, long OutTimeUs, long DupFrames, long DropFrames, double Speed, bool IsEnd);
