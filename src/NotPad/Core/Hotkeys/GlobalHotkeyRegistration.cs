namespace NotPad.Core.Hotkeys;

/// <summary>Whether the chords were taken, and what to tell the user when they were not.</summary>
/// <remarks>
/// <para>
/// <b>Three states, one record.</b> <c>(true, null)</c> is a clean registration.
/// <c>(true, reason)</c> is a registration that works with a limitation the user has to be told
/// about — one of the two chords was already owned, or the session is XWayland and the chord only
/// fires while an X11 window has focus. <c>(false, reason)</c> is no registration at all, and the
/// in-window key binding is then the only path.
/// </para>
/// <para>
/// It is a value rather than an exception because a chord another application already owns is an
/// ordinary situation on a real desktop, not a broken invariant, the same
/// shape <c>ScreenCaptureFactory</c> uses. A throwing registration would mean the application
/// fails to start over a convenience feature.
/// </para>
/// </remarks>
internal sealed record GlobalHotkeyRegistration(bool IsRegistered, string? Reason)
{
    /// <summary>Both chords taken, nothing to report.</summary>
    public static readonly GlobalHotkeyRegistration Complete = new(true, null);
}
