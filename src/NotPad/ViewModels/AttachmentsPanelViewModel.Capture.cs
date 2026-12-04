using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using CommunityToolkit.Mvvm.Input;
using NotPad.Core.Services;

namespace NotPad.ViewModels;

internal sealed partial class AttachmentsPanelViewModel
{
    private const string SCREENSHOT_NAME_PREFIX = "Screenshot";

    /// <summary>What a capture says when there is nothing for it to attach to; a chord pressed from another app must not fail silently.</summary>
    private const string NO_NOTE_OPEN_MESSAGE = "There is no note open to attach a capture to. Open or create one first.";

    /// <summary>Why a screenshot is refused while a recording is being set up: both would hide and restore the window.</summary>
    private const string RECORDING_STARTING_MESSAGE = "A recording is starting. Take the screenshot once it is running.";

    [RelayCommand]
    private Task TakeScreenshotAsync() => ExecuteGuardedAsync(
        async () =>
        {
            if (_startTask != null)
            {
                ReportCaptureOutcome(RECORDING_STARTING_MESSAGE);
                return;
            }

            await EnsureCaptureNoteAsync();
            if (!TryBeginCapture(out var noteId, out var host) || !EnsureCaptureSupported())
            {
                return;
            }

            // A running recording already has the window out of the way and restores it when it stops; hiding and
            // restoring it here too would overwrite what that restore has to put back. A window in view (never hidden,
            // or restored by the user mid-recording, focused or always on top) is in the shot, so this capture hides it.
            var ownsWindow = !_recordingHoldsWindow || host.IsWindowInTheShot;
            void FinishOwnCapture()
            {
                if (ownsWindow)
                {
                    host.FinishCapture();
                }
            }

            await host.FlushPendingEditsAsync(CancellationToken.None);
            if (ownsWindow)
            {
                await host.PrepareForCaptureAsync(_captureOptions.HideMainWindow);
            }

            var selection = await host.SelectCaptureRegionAsync();
            if (selection.Cancelled)
            {
                FinishOwnCapture();
                _statusBar.ShowTransientMessage("Screenshot cancelled.");
                return;
            }

            AnnounceCaptureDelay();

            ScreenshotResult shot;
            try
            {
                shot = await _capture.CaptureScreenshotAsync(
                    _captureOptions.BuildRequest() with { Region = selection.Region },
                    CancellationToken.None);
            }
            finally
            {
                // The window has to come back even when the capture threw.
                FinishOwnCapture();
            }

            var attachment = await _attachments.AddImageAsync(
                noteId,
                BuildSequentialName(SCREENSHOT_NAME_PREFIX),
                shot.PngBytes,
                CancellationToken.None);

            await AppendAndPreviewAsync(attachment, noteId);
            await MaybeAutoCopyCaptureAsync(isImage: true, shot.PngBytes, filePath: null);

            ReportCaptureOutcome($"Screenshot attached ({shot.Width}x{shot.Height}). Click the pencil on it to mark it up.");
        },
        nameof(TakeScreenshotAsync));

    /// <summary>
    /// After a capture completes: the first time, ask once whether captures should auto-copy to the
    /// clipboard and remember the answer; thereafter copy silently when enabled. Never throws into the
    /// capture path — a clipboard failure is logged and ignored.
    /// </summary>
    /// <remarks>
    /// The prompt waits for a capture that finishes with the shell in view: a modal cannot be shown over a window
    /// hidden to the tray, and one the user cannot see would be answered by nobody.
    /// </remarks>
    private async Task MaybeAutoCopyCaptureAsync(bool isImage, ReadOnlyMemory<byte>? png, string? filePath)
    {
        if (!_captureOptions.ClipboardPromptShown && Host?.IsStatusVisibleToUser == true)
        {
            var auto = await Dialogs.ConfirmAsync(
                "Copy captures to the clipboard?",
                "Automatically copy screenshots and recordings to the clipboard, so you can paste them straight into another app? You can change this later in Settings.",
                confirmText: "Yes",
                cancelText: "No");
            await _captureOptions.SetClipboardPromptResultAsync(auto);
        }

        if (!_captureOptions.AutoAddCapturesToClipboard || !_clipboard.IsAvailable)
        {
            return;
        }

        try
        {
            if (isImage && png is { } bytes)
            {
                await _clipboard.SetImageAsync(bytes);
            }
            else if (!isImage && !string.IsNullOrEmpty(filePath))
            {
                await _clipboard.SetFilesAsync([filePath]);
            }
        }
        catch (Exception exception)
        {
            Log.Error("AttachmentsPanel - Could not copy the capture to the clipboard.", exception);
        }
    }

    /// <summary>With no note active, asks the shell for one in the folder being looked at; <see cref="TryBeginCapture"/> still refuses if none came.</summary>
    private Task EnsureCaptureNoteAsync() =>
        NoteId == null && Host is { } host ? host.OpenNoteForCaptureAsync() : Task.CompletedTask;

    /// <summary>Checks the two things every capture needs, and says so when one is missing.</summary>
    /// <remarks>
    /// A missing note is reported, since a chord pressed from another app must not fail silently. A missing host is
    /// only logged: it happens only while the shell is still being constructed, and the user can do nothing about it.
    /// </remarks>
    private bool TryBeginCapture(out Guid noteId, [NotNullWhen(true)] out IShellHost? host)
    {
        noteId = Guid.Empty;
        host = Host;

        if (NoteId == null)
        {
            ReportCaptureOutcome(NO_NOTE_OPEN_MESSAGE);
            return false;
        }

        if (host == null)
        {
            Log.Warn("AttachmentsPanel - A capture was skipped because the shell host is not attached yet.");
            return false;
        }

        noteId = NoteId.Value;
        return true;
    }

    /// <summary>Says a capture result, and leaves it on screen when the user is not looking at it.</summary>
    /// <remarks>
    /// A capture started by a global chord often finishes with the shell minimised or unfocused, where a transient
    /// message would expire unseen. A wrongly sticky message costs nothing: the next one replaces it.
    /// </remarks>
    private void ReportCaptureOutcome(string message)
    {
        if (Host?.IsStatusVisibleToUser == true)
        {
            _statusBar.ShowTransientMessage(message);
            return;
        }

        _statusBar.ShowStickyMessage(message);
    }

    /// <summary>A failure from the background becomes a sticky message, never a modal.</summary>
    /// <remarks>
    /// These commands can run with the shell out of sight, where a modal would be owned by a hidden window and steal
    /// focus. <c>details</c> is dropped on this path: <c>ExecuteGuardedAsync</c> has already logged it.
    /// </remarks>
    protected override Task ReportFailureAsync(string message, string details)
    {
        if (Host?.IsStatusVisibleToUser == true)
        {
            return base.ReportFailureAsync(message, details);
        }

        _statusBar.ShowStickyMessage(message);
        return Task.CompletedTask;
    }

    private bool EnsureCaptureSupported()
    {
        if (_captureOptions.IsSupported)
        {
            return true;
        }

        _statusBar.ShowTransientMessage(
            _captureOptions.UnsupportedReason ?? "Screen capture is not available in this session.");
        return false;
    }

    /// <summary>Explains the pause before a delayed capture, so the app does not look hung.</summary>
    /// <remarks>Sticky, so it is still there when a window hidden for the capture comes back.</remarks>
    private void AnnounceCaptureDelay()
    {
        var delaySeconds = _captureOptions.DelaySeconds;
        if (delaySeconds <= 0)
        {
            return;
        }

        _statusBar.ShowStickyMessage(
            string.Create(CultureInfo.InvariantCulture, $"Capturing in {delaySeconds} second(s)..."));
    }
}
