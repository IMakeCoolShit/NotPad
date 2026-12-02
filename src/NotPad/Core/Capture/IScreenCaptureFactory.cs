namespace NotPad.Core.Capture;

/// <summary>Chooses a capture backend for the current platform and session.</summary>
/// <remarks>
/// <para>
/// <b><see cref="Create"/> never throws.</b> Everything it might fail at — a missing
/// <c>libX11</c>, a Wayland session with no XWayland, a platform with no backend at all — is a
/// perfectly ordinary situation for a portable desktop app, and the correct response is an
/// <see cref="UnsupportedScreenCapture"/> carrying a sentence the user can read. Throwing would
/// mean the app has to guard every menu build and every startup path against an exception that
/// says nothing more than the returned object already does.
/// </para>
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
