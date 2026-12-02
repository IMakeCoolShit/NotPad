namespace NotPad.Core.Recording;

/// <summary>A decided ffmpeg plan plus the live audio pieces that must outlive the process start.</summary>
/// <param name="AudioSource">The Windows loopback source feeding ffmpeg's pipe, or null. The owner disposes it.</param>
/// <param name="PulseSource">The value for <c>PULSE_SOURCE</c> on the ffmpeg process, or null.</param>
internal sealed record PreparedRecording(FfmpegRecordingPlan Plan, IDisposable? AudioSource, string? PulseSource, FfmpegFilterSupport Filters);
