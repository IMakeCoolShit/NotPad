namespace NotPad.Core.Capture;

/// <summary>What a capture backend is about to be used for.</summary>
/// <remarks>
/// Wayland has two capture mechanisms that cannot stand in for each other: the Screenshot portal writes
/// one PNG per call and may show a dialog, while the ScreenCast portal is a persistent PipeWire stream that
/// takes seconds to start and lights the screen-sharing indicator. The Windows and X11 backends ignore it.
/// </remarks>
internal enum CaptureIntent
{
    /// <summary>One frame, now. The default, and what the Screenshot command asks for.</summary>
    Screenshot = 0,

    /// <summary>Frames at a steady rate until the backend is disposed.</summary>
    Recording = 1
}
