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
/// Separate from <see cref="ScreenCaptureException"/> because cancelling the portal's picker is a decision:
/// the retry logic must not show the dialog again, and the message should say what the user did.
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
