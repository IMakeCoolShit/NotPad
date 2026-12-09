using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using CommunityToolkit.Mvvm.Input;
using NotPad.Core;
using NotPad.Core.Models;
using NotPad.Core.Services;

namespace NotPad.ViewModels;

internal sealed partial class AttachmentsPanelViewModel
{
    private const string SCREENSHOT_NAME_PREFIX = "Screenshot";

    /// <summary>What a capture says when there is nothing for it to attach to; a chord pressed from another app must not fail silently.</summary>
    private const string NO_NOTE_OPEN_MESSAGE = "There is no note open to attach a capture to. Open or create one first.";

    /// <summary>Why a screenshot is refused while a recording is being set up: both would hide and restore the window.</summary>
    private const string RECORDING_STARTING_MESSAGE = "A recording is starting. Take the screenshot once it is running.";

    /// <summary>Added to a screenshot's outcome once it is on the clipboard.</summary>
    private const string COPIED_SUFFIX = " and copied to the clipboard";

    /// <summary>Added to a recording's outcome once its video file is on the clipboard.</summary>
    private const string RECORDING_COPIED_MESSAGE = "Copied to the clipboard.";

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
            var copied = await CopyCaptureToClipboardAsync(() => _clipboard.SetImageAsync(shot.PngBytes), attachment);

            ReportCaptureOutcome(string.Create(
                CultureInfo.InvariantCulture,
                $"Screenshot attached ({shot.Width}x{shot.Height}){(copied ? COPIED_SUFFIX : string.Empty)}. Click the pencil on it to mark it up."));
        },
        nameof(TakeScreenshotAsync));

    /// <summary>Puts a picture whose marks were just saved on the clipboard in place of the unmarked capture, when the setting is on.</summary>
    /// <remarks>Called by the viewer; says so in the status strip, since the viewer window has none of its own.</remarks>
    internal async Task CopyMarkedUpImageAsync(Attachment image, ReadOnlyMemory<byte> png)
    {
        if (await CopyCaptureToClipboardAsync(() => _clipboard.SetImageAsync(png), image))
        {
            _statusBar.ShowTransientMessage("Marks saved and the marked-up picture copied to the clipboard.");
        }
    }

    /// <summary>Copies a recording as a file under its display name, so a paste into a folder, chat or email gets the video.</summary>
    /// <remarks>Stored names are GUIDs, so the clipboard gets a staged copy, exactly as Copy does for any attachment.</remarks>
    private Task<bool> CopyRecordingToClipboardAsync(Attachment recording) =>
        CopyCaptureToClipboardAsync(
            async () =>
            {
                var stagingDirectory = Path.Combine(_paths.TempDirectory, AppConstants.CLIPBOARD_STAGING_DIRECTORY_NAME);
                var staged = await Task.Run(() => StageCopies([recording], stagingDirectory));
                return staged.Count > 0 && await _clipboard.SetFilesAsync(staged);
            },
            recording);

    /// <summary>Runs one clipboard copy of a finished capture, unless the user turned copying off in Settings.</summary>
    /// <returns>True when the capture is on the clipboard.</returns>
    /// <remarks>
    /// The capture is already saved when this runs, so nothing here may fail it: a clipboard that is missing, refuses
    /// or throws is logged and the capture is reported as saved, just not copied.
    /// </remarks>
    private async Task<bool> CopyCaptureToClipboardAsync(Func<Task<bool>> copy, Attachment capture)
    {
        if (!_captureOptions.CopyCapturesToClipboard)
        {
            return false;
        }

        if (!_clipboard.IsAvailable)
        {
            Log.Warn($"AttachmentsPanel - A capture was not copied because there is no clipboard. AttachmentId={capture.Id}");
            return false;
        }

        try
        {
            var copied = await copy();
            if (!copied)
            {
                Log.Warn($"AttachmentsPanel - The clipboard refused a capture. AttachmentId={capture.Id}");
            }

            return copied;
        }
        catch (Exception exception)
        {
            Log.Error($"AttachmentsPanel - Could not copy the capture to the clipboard. AttachmentId={capture.Id}", exception);
            return false;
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
