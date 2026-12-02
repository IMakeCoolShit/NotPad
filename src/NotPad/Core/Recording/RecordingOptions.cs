namespace NotPad.Core.Recording;

/// <summary>What the user chose in the Capture menu, plus the format's fixed limits.</summary>
/// <remarks>
/// <para>
/// <see cref="FramesPerSecond"/> clamps on assignment rather than validating and throwing.
/// The value arrives from a persisted preference that a previous build may have written with a
/// different range, and refusing to start a recording because a stored number is out of date
/// would be a worse outcome than recording at 30 fps instead of 40.
/// </para>
/// </remarks>
internal sealed record RecordingOptions
{
    private readonly int _framesPerSecond = RecordingFormat.DEFAULT_FPS;

    /// <summary>Capture rate. Always between 1 and 30 once assigned.</summary>
    public int FramesPerSecond
    {
        get => _framesPerSecond;
        init => _framesPerSecond = Math.Clamp(value, RecordingFormat.MIN_FPS, RecordingFormat.MAX_FPS);
    }

    public int JpegQuality { get; init; } = RecordingFormat.DEFAULT_JPEG_QUALITY;

    public int MaxLongEdge { get; init; } = RecordingFormat.MAX_FRAME_LONG_EDGE;

    /// <summary>The display to record, or null for the whole virtual screen.</summary>
    public string? DisplayId { get; init; }

    public RecordingCodec Codec { get; init; } = RecordingCodec.Jpeg;

    /// <summary>Capture the default microphone into the recording. Only the ffmpeg engine can.</summary>
    public bool RecordMicrophone { get; init; }

    /// <summary>The chosen microphone's device name, or null for the first one found.</summary>
    public string? MicrophoneDevice { get; init; }

    /// <summary>Capture what the computer is playing (the default output device). Only the ffmpeg engine can.</summary>
    public bool RecordSystemAudio { get; init; }

    /// <summary>Milliseconds between capture ticks, derived from <see cref="FramesPerSecond"/>.</summary>
    public int FrameIntervalMs => RecordingFormat.GetFrameIntervalMs(FramesPerSecond);
}
