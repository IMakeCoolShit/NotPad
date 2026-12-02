using NotPad.Core.Capture;
using NotPad.Core.Capture.Windows;

namespace NotPad.Core.Recording;

/// <summary>Every decision behind one recording's ffmpeg command line, made before the line is built.</summary>
/// <remarks>
/// <see cref="Region"/> is the even, normalised capture rectangle; <see cref="Encoded"/> is the
/// size actually encoded, smaller only when a software encoder could not sustain the region.
/// <see cref="Output"/> is set exactly when <see cref="Grabber"/> is Desktop Duplication.
/// </remarks>
internal sealed record FfmpegRecordingPlan(
    string Encoder,
    int FramesPerSecond,
    CaptureRegion Region,
    CaptureRegion Encoded,
    VideoGrabber Grabber,
    DxgiOutput? Output,
    bool GpuFrames,
    bool UseD3d11Scale,
    IReadOnlyList<AudioInput> Audio,
    string X11Display,
    string OutputPath);
