namespace NotPad.Core.Capture;

/// <summary>Chooses a capture backend for the current platform and session.</summary>
/// <remarks>
/// <see cref="Create"/> never throws: a missing backend is ordinary for a portable app, and an
/// <see cref="UnsupportedScreenCapture"/> with a reason says everything an exception would.
/// </remarks>
internal interface IScreenCaptureFactory
{
    /// <summary>Returns a backend. Check <c>IsSupported</c> on it; it is never null and never throws.</summary>
    /// <param name="intent">
    /// What the backend is about to be used for. Only the Wayland backend acts on it, and it has
    /// to: screenshots and recordings go through two different XDG portals with entirely different
    /// costs. See <see cref="CaptureIntent"/>.
    /// </param>
    public IScreenCapture Create(CaptureIntent intent = CaptureIntent.Screenshot);
}
