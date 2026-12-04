using System.Runtime.Versioning;
using NotPad.Core.Hotkeys.Linux;
using NotPad.Core.Hotkeys.Windows;

namespace NotPad.Core.Hotkeys;

/// <summary>Picks the hotkey backend for the running platform and session. Never throws.</summary>
/// <remarks>
/// The Wayland decision is made before any backend is built, because a Wayland session without X cannot
/// have system-wide chords and deserves a sentence rather than a silent listener. Every failure (no
/// <c>libX11</c>, Wayland-only, unsupported OS) becomes an <see cref="UnsupportedGlobalHotkeys"/> with a
/// reason, so nothing here throws on the startup path.
/// </remarks>
internal sealed class GlobalHotkeyBackendFactory(ILogSink log) : IGlobalHotkeyBackendFactory
{
    public IGlobalHotkeyBackend Create()
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                return new WindowsGlobalHotkeys(log);
            }

            if (OperatingSystem.IsLinux())
            {
                return CreateLinuxBackend();
            }

            return new UnsupportedGlobalHotkeys(
                $"System-wide shortcuts are not implemented for {Environment.OSVersion.Platform}. The "
                + $"{AppConstants.SHORTCUT_SCREENSHOT} and {AppConstants.SHORTCUT_TOGGLE_RECORDING} shortcuts still "
                + $"work while {AppConstants.APP_NAME} has focus. {LinuxHotkeySupport.QuickNoteShortcutHint}");
        }
        catch (Exception ex)
        {
            // A last-resort boundary, and one of the few places a bare Exception catch is right:
            // the contract is that this method never throws, and honouring that is worth more than
            // propagating a failure whose only possible handling is the message below.
            log.Error("GlobalHotkeyBackendFactory - could not create a hotkey backend, system-wide shortcuts are disabled for this session", ex);

            return new UnsupportedGlobalHotkeys(
                $"System-wide shortcuts could not be initialised: {ex.GetType().Name}. "
                + $"{AppConstants.SHORTCUT_SCREENSHOT} and {AppConstants.SHORTCUT_TOGGLE_RECORDING} still work while "
                + $"{AppConstants.APP_NAME} has focus. {LinuxHotkeySupport.QuickNoteShortcutHint}");
        }
    }

    /// <summary>
    /// The X11 backend, or a refusal carrying the reason this session cannot have one.
    /// </summary>
    /// <remarks>
    /// Split out and attributed so the analyser can prove the call is guarded by the
    /// <c>OperatingSystem.IsLinux()</c> test above it, the way
    /// <c>ScreenCaptureFactory.CreateLinuxCapture</c> is. <c>CA1416</c> is a warning here and a
    /// warning is a build error.
    /// </remarks>
    [SupportedOSPlatform("linux")]
    private IGlobalHotkeyBackend CreateLinuxBackend()
    {
        var x11Display = Environment.GetEnvironmentVariable(Capture.Linux.NativeMethodsX11.DISPLAY_ENVIRONMENT_VARIABLE);
        var waylandDisplay = Environment.GetEnvironmentVariable(Capture.Linux.NativeMethodsX11.WAYLAND_DISPLAY_ENVIRONMENT_VARIABLE);

        var unsupported = LinuxHotkeySupport.DescribeUnsupported(x11Display, waylandDisplay);

        if (unsupported == null)
        {
            return new X11GlobalHotkeys(log);
        }

        log.Info($"GlobalHotkeyBackendFactory - No system-wide shortcuts in this session. Reason={unsupported}");
        return new UnsupportedGlobalHotkeys(unsupported);
    }
}
