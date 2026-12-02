namespace NotPad.Core.Hotkeys;

/// <summary>The actions a system-wide chord can start.</summary>
/// <remarks>
/// The values are the Windows hotkey ids as well as the enum ordinals, which is why they are
/// written out rather than left implicit: <c>RegisterHotKey</c> takes an <c>int</c> id and returns
/// it in the <c>wParam</c> of every <c>WM_HOTKEY</c>, and one number for both means there is no
/// second table to keep in step. Zero is skipped so that an uninitialised id is not a valid one.
/// </remarks>
internal enum GlobalHotkey
{
    /// <summary>Take a screenshot and attach it to the active note.</summary>
    Screenshot = 1,

    /// <summary>Start a recording, or stop the one that is already running.</summary>
    ToggleRecording = 2,

    /// <summary>Open or hide the floating quick-capture box. Needs no screen capture, so it is taken even without it.</summary>
    QuickCapture = 3
}

/// <summary>How each chord is spelled when it has to appear in a sentence.</summary>
/// <remarks>
/// A companion type in the same file: it is two lookups over the
/// enum directly above it and has nothing to say on its own. Both are total over the enum with a
/// discard arm, so a third hotkey added later produces a readable name rather than an exception
/// from a message-formatting path.
/// </remarks>
internal static class GlobalHotkeyChords
{
    private static readonly GlobalHotkey[] _all = Enum.GetValues<GlobalHotkey>();

    /// <summary>Every chord the enum defines.</summary>
    /// <remarks>
    /// Read from the enum rather than written out a second time, so a hotkey added to
    /// <see cref="GlobalHotkey"/> and forgotten here is not one the tests miss. The backends no
    /// longer iterate this: they take only the chords <c>GlobalHotkeyService</c> has a command for.
    /// </remarks>
    internal static ReadOnlySpan<GlobalHotkey> All => _all;

    /// <summary>The chord's label, for a message that has to name the shortcut that failed.</summary>
    internal static string Describe(GlobalHotkey hotkey) => hotkey switch
    {
        GlobalHotkey.Screenshot => AppConstants.SHORTCUT_SCREENSHOT,
        GlobalHotkey.ToggleRecording => AppConstants.SHORTCUT_TOGGLE_RECORDING,
        GlobalHotkey.QuickCapture => AppConstants.SHORTCUT_QUICK_CAPTURE,
        _ => hotkey.ToString()
    };

    /// <summary>The action's name, for the same sentence.</summary>
    internal static string DescribeAction(GlobalHotkey hotkey) => hotkey switch
    {
        GlobalHotkey.Screenshot => "Screenshot",
        GlobalHotkey.ToggleRecording => "Start/Stop Recording",
        GlobalHotkey.QuickCapture => "Quick Note",
        _ => hotkey.ToString()
    };

    /// <summary>True for the chords whose command needs a working screen-capture backend.</summary>
    internal static bool NeedsScreenCapture(GlobalHotkey hotkey) =>
        hotkey is GlobalHotkey.Screenshot or GlobalHotkey.ToggleRecording;
}
