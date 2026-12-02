namespace NotPad.Core.Capture;

/// <summary>What a capture backend is about to be used for.</summary>
/// <remarks>
/// <para>
/// <b>It exists because Wayland has two entirely different capture mechanisms and neither one can
/// do the other's job.</b> A screenshot goes through the XDG Screenshot portal, which writes one
/// PNG to disk per call and may show a permission dialog; asking it for eight frames a second
/// would be eight dialogs and eight files a second. A recording goes through the ScreenCast portal
/// and PipeWire, which is a persistent stream that takes seconds to negotiate and lights the
/// desktop's "your screen is being shared" indicator for its whole lifetime — not something to
/// start for a single screenshot.
/// </para>
/// <para>
/// The Windows and X11 backends ignore it, because <c>BitBlt</c> and <c>XGetImage</c> are equally
/// good at one frame and at a thousand.
/// </para>
/// <para>
/// The alternative was for the Wayland backend to guess from how often it was called, which would
/// have meant the first second of every recording coming from a different mechanism than the rest
/// of it, and a screenshot taken during a recording changing the behaviour of both.
/// </para>
/// </remarks>
internal enum CaptureIntent
{
    /// <summary>One frame, now. The default, and what the Screenshot command asks for.</summary>
    Screenshot = 0,

    /// <summary>Frames at a steady rate until the backend is disposed.</summary>
    Recording = 1
}
