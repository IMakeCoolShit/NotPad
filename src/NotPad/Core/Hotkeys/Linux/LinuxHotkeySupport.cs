namespace NotPad.Core.Hotkeys.Linux;

/// <summary>What a Linux session's display variables say about system-wide chords.</summary>
/// <remarks>
/// <para>
/// Two pure functions over two strings, so the whole "is this Wayland" decision is testable without
/// a display, a display server, or an environment variable a test has to set and put back. The
/// factory reads the real variables and passes them in; nothing here reads the environment.
/// </para>
/// <para>
/// <b>No platform attribute, for the same reason as <see cref="X11HotkeyChords"/>.</b> It calls
/// nothing, and annotating it would make <c>CA1416</c> — a build error here — fire on every test
/// that exercises it on the Windows build machine.
/// </para>
/// <para>
/// The four cases mirror how <c>X11ScreenCapture.EnsureConnectionAttempted</c> distinguishes the
/// same session shapes, so a Wayland user is told the same thing about their shortcuts that they
/// are already told about their screenshots.
/// </para>
/// </remarks>
internal static class LinuxHotkeySupport
{
    /// <summary>The way round a missing global shortcut: the desktop's own shortcut settings can run the command line.</summary>
    internal static string QuickNoteShortcutHint =>
        $"To jot from anywhere, bind a desktop shortcut to \"{AppConstants.QUICK_NOTE_COMMAND_LINE_HINT}\".";

    /// <summary>The reason there can be no system-wide chords at all, or null when there can be.</summary>
    /// <remarks>
    /// A set <c>$DISPLAY</c> is the whole test, XWayland included: an X server that will answer
    /// <c>XGrabKey</c> is exactly what makes the feature possible, and whether it is a real one or
    /// XWayland's is the caveat <see cref="DescribeLimitation"/> carries rather than a refusal.
    /// </remarks>
    internal static string? DescribeUnsupported(string? displayVariable, string? waylandVariable)
    {
        if (!string.IsNullOrEmpty(displayVariable))
        {
            return null;
        }

        return string.IsNullOrEmpty(waylandVariable)
            ? $"There is no X11 display ($DISPLAY is not set), so {AppConstants.SHORTCUT_SCREENSHOT}, "
              + $"{AppConstants.SHORTCUT_TOGGLE_RECORDING} and {AppConstants.SHORTCUT_QUICK_CAPTURE} only work "
              + $"while {AppConstants.APP_NAME} has focus. {QuickNoteShortcutHint}"
            : $"This is a Wayland session. Wayland does not let an application register a system-wide shortcut, so "
              + $"{AppConstants.SHORTCUT_SCREENSHOT}, {AppConstants.SHORTCUT_TOGGLE_RECORDING} and "
              + $"{AppConstants.SHORTCUT_QUICK_CAPTURE} only work while "
              + $"{AppConstants.APP_NAME} has focus. {QuickNoteShortcutHint}";
    }

    /// <summary>The caveat that applies to a registration that will work, or null when there is none.</summary>
    /// <remarks>
    /// Both variables set means XWayland. The grab succeeds and the chord genuinely fires — but only
    /// while an X11 window has focus, because a native Wayland client's keystrokes never reach the X
    /// server at all. Saying so is the difference between a user who knows the boundary and one who
    /// concludes the feature is broken the first time they press it inside a Wayland-native browser.
    /// </remarks>
    internal static string? DescribeLimitation(string? displayVariable, string? waylandVariable)
    {
        if (string.IsNullOrEmpty(displayVariable) || string.IsNullOrEmpty(waylandVariable))
        {
            return null;
        }

        return "This is a Wayland session reached through XWayland. Wayland does not let an application register a "
            + $"system-wide shortcut, so {AppConstants.SHORTCUT_SCREENSHOT}, {AppConstants.SHORTCUT_TOGGLE_RECORDING} "
            + $"and {AppConstants.SHORTCUT_QUICK_CAPTURE} only fire while an X11 window has focus. They always work "
            + $"while {AppConstants.APP_NAME} is focused. {QuickNoteShortcutHint}";
    }
}
