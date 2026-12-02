namespace NotPad.Core.Recording;

/// <summary>Whether ffmpeg is keeping up with the wall clock.</summary>
internal enum RecordingHealth
{
    /// <summary>No media written yet: the grabber and encoder are still initialising, which is not a stall.</summary>
    Starting = 0,

    Healthy = 1,

    /// <summary>The media timeline has fallen measurably behind the wall clock.</summary>
    Lagging = 2,

    /// <summary>No new frame has been encoded for a while.</summary>
    Stalled = 3
}
