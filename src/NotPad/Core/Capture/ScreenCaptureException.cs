namespace NotPad.Core.Capture;

/// <summary>A native capture call failed.</summary>
/// <remarks>
/// This is a broken invariant, not an expected outcome: the backend said it was supported and
/// then could not produce a frame. It is distinct from
/// <see cref="ScreenCaptureUnsupportedException"/>, which is the entirely expected case of a
/// platform that cannot capture at all.
/// </remarks>
internal class ScreenCaptureException(string message, Exception? innerException = null)
    : Exception(message, innerException);

/// <summary>The user declined the capture at the desktop's own permission dialog.</summary>
/// <remarks>
/// <para>
/// Distinct from <see cref="ScreenCaptureException"/> because nothing went wrong: on Wayland the
/// XDG portal asks the user which monitor to share, and pressing Cancel is a decision, not a
/// fault. It matters at two points. The retry logic must not put the same dialog back in front of
/// someone who has just dismissed it, and the message the user sees should say what they did
/// rather than implying the application is broken.
/// </para>
/// </remarks>
internal sealed class ScreenCaptureCancelledException(string message)
    : ScreenCaptureException(message);

/// <summary>Capture was attempted on a platform or session that cannot do it.</summary>
/// <remarks>
/// The UI is supposed to prevent this from ever being thrown by disabling the capture commands
/// when <c>IScreenCapture.IsSupported</c> is false. It exists so that a code path which forgets
/// to check fails loudly instead of returning a black frame that looks like a driver bug.
/// </remarks>
internal sealed class ScreenCaptureUnsupportedException(string message)
    : ScreenCaptureException(message);
