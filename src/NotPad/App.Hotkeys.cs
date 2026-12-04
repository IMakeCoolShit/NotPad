using System.Windows.Input;
using NotPad.Core;
using NotPad.Core.Hotkeys;
using NotPad.ViewModels;
using NotPad.Views;

namespace NotPad;

public partial class App
{
    /// <summary>A chord that could not be taken system-wide is said on the status strip, never silently.</summary>
    private static void ShowHotkeyProblem(AppServices services, StatusBarViewModel statusBar)
    {
        if (services.Hotkeys.Problem is { } problem)
        {
            statusBar.ShowStickyMessage(problem);
        }
    }

    /// <summary>Takes the chords system-wide, once the shell is ready to act on them.</summary>
    /// <remarks>
    /// Uses the same command objects as the key bindings, so a hotkey and a keystroke share one <c>CanExecute</c>
    /// guard. Without screen capture only the capture chords are skipped; quick capture is still taken system-wide.
    /// </remarks>
    private static void AttachGlobalHotkeys(
        AppServices services,
        MainWindow window,
        CaptureOptionsViewModel captureOptions,
        AttachmentsPanelViewModel attachments,
        StatusBarViewModel statusBar,
        ICommand quickCaptureCommand)
    {
        if (!captureOptions.IsSupported)
        {
            services.Log.Info(
                $"App - capture chords skipped because capture is unavailable - Reason={captureOptions.UnsupportedReason}");
            statusBar.ShowStickyMessage(
                $"Screenshot and recording shortcuts work only inside {AppConstants.APP_NAME} in this session because "
                + $"screen capture is unavailable. {AppConstants.SHORTCUT_QUICK_CAPTURE} still opens quick capture from anywhere.");
        }

        services.Hotkeys.Attach(
            window,
            BuildHotkeyCommands(
                captureOptions.IsSupported,
                attachments.TakeScreenshotCommand,
                attachments.ToggleRecordingCommand,
                quickCaptureCommand),
            statusBar.ShowStickyMessage);
    }

    /// <summary>The command behind each chord this session should take system-wide.</summary>
    /// <remarks>
    /// Quick capture is always present; the chords that need screen capture are present only when
    /// it is supported.
    /// </remarks>
    internal static IReadOnlyDictionary<GlobalHotkey, ICommand> BuildHotkeyCommands(
        bool captureSupported,
        ICommand screenshot,
        ICommand recording,
        ICommand quickCapture)
    {
        Dictionary<GlobalHotkey, ICommand> commands = new() { [GlobalHotkey.QuickCapture] = quickCapture };

        if (!captureSupported)
        {
            return commands;
        }

        commands[GlobalHotkey.Screenshot] = screenshot;
        commands[GlobalHotkey.ToggleRecording] = recording;

        return commands;
    }
}
