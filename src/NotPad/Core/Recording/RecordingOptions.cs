namespace NotPad.Core.Recording;

/// <summary>What the user chose in the Capture menu, plus the format's fixed limits.</summary>
/// <remarks>
/// <see cref="FramesPerSecond"/> clamps instead of throwing: it comes from a stored preference, and
/// an out-of-range value must not stop a recording from starting.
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
