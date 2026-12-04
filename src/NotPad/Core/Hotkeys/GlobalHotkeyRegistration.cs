namespace NotPad.Core.Hotkeys;

/// <summary>Whether the chords were taken, and what to tell the user when they were not.</summary>
/// <remarks>
/// <c>(true, null)</c> is a clean registration; <c>(true, reason)</c> works with a limitation the user must
/// be told about (one chord owned elsewhere, or XWayland); <c>(false, reason)</c> means only the in-window
/// key bindings work. A value, not an exception, because a chord owned by another application is normal.
/// </remarks>
internal sealed record GlobalHotkeyRegistration(bool IsRegistered, string? Reason)
{
    /// <summary>Both chords taken, nothing to report.</summary>
    public static readonly GlobalHotkeyRegistration Complete = new(true, null);
}
