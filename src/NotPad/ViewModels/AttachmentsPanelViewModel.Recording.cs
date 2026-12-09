using System.Globalization;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.Input;
using NotPad.Converters;
using NotPad.Core;
using NotPad.Core.Models;
using NotPad.Core.Recording;
using NotPad.Core.Storage;

namespace NotPad.ViewModels;

internal sealed partial class AttachmentsPanelViewModel
{
    /// <summary>
    /// The session stops itself at the cap; the tick stops it this much later only if it did not,
    /// so a stuck ffmpeg cannot run past the limit the warning promised.
    /// </summary>
    private const int CAP_BACKSTOP_GRACE_MS = 5_000;
    private const string HEALTH_WARNING_MESSAGE =
        "The recording is falling behind; the saved video may be shorter than the timer. The log has details.";
    private const string RECORDING_NAME_PREFIX = "Recording";

    /// <summary>Dropped-frame share above which the user is told to lower the quality setting.</summary>
    private const double DROP_WARNING_FRACTION = 0.25d;

    private IRecordingSession? _session;
    private Task? _startTask;

    /// <summary>Non-null while a stopped recording is being finalized and attached; nothing may start meanwhile.</summary>
    private Task? _stopTask;

    /// <summary>True from a successful start until its stop has drained: the recording hid the shell and puts it back.</summary>
    private bool _recordingHoldsWindow;
    private bool _healthWarningShown;
    private Guid _recordingNoteId;
    private RecordingIndicatorOwner _indicatorOwner;
    private bool _softWarningShown;
    private bool _ffmpegWarningShown;
    private bool _dropWarningShown;

    /// <summary>True while a recording is running against, or starting on, that note.</summary>
    /// <remarks>
    /// The shell refuses to delete such a note, or the stop would fail on the missing note and lose the recording.
    /// The start window counts too, because during a configured delay the session does not exist yet.
    /// </remarks>
    public bool IsRecordingNote(Guid noteId) =>
        (_session != null || _startTask != null || _stopTask != null) && _recordingNoteId == noteId;

    /// <summary>Stops a running recording and keeps whatever it captured. Used on shutdown.</summary>
    /// <remarks>
    /// A start still inside its configured delay is waited out first, or its session would be assigned after
    /// shutdown had looked, leaving a live capture behind an exiting process.
    /// </remarks>
    public async Task StopRecordingIfRunningAsync()
    {
        var startTask = _startTask;
        if (startTask != null)
        {
            try
            {
                await startTask;
            }
            catch (Exception exception)
            {
                // The start has already reported itself through its own guarded command. Rethrowing
                // here would stop the note buffers below it from ever being written.
                Log.Error("AttachmentsPanel - A recording that was starting could not be completed.", exception);
            }
        }

        if (_session != null)
        {
            await StopRecordingAsync(CancellationToken.None);
        }

        // A save already under way (the pill, the hotkey) is waited out, so the file is attached
        // before the buffers below are written and the process exits.
        var stopTask = _stopTask;
        if (stopTask != null)
        {
            try
            {
                await stopTask;
            }
            catch (Exception exception)
            {
                Log.Error("AttachmentsPanel - A recording that was saving could not be completed.", exception);
            }
        }
    }

    [RelayCommand]
    private Task ToggleRecordingAsync() => ExecuteGuardedAsync(
        async () =>
        {
            if (_stopTask != null)
            {
                Log.Warn("AttachmentsPanel - Ignored a toggle while a recording was saving.");
                return;
            }

            if (_session != null)
            {
                Log.Info("AttachmentsPanel - Toggle - Action=Stop");
                await StopRecordingAsync(CancellationToken.None);
                return;
            }

            Log.Info("AttachmentsPanel - Toggle - Action=Start");
            await StartRecordingAsync(CancellationToken.None);
        },
        nameof(ToggleRecordingAsync));

    /// <summary>The pill's Stop: stops a live recording and never starts one.</summary>
    /// <remarks>Not the toggle: a second click while the first stop is saving must not start a new recording.</remarks>
    private Task StopFromIndicatorAsync() => ExecuteGuardedAsync(
        async () =>
        {
            Log.Info($"AttachmentsPanel - Pill Stop clicked. Live={_session != null} Saving={_stopTask != null}");
            if (_session == null)
            {
                return;
            }

            await StopRecordingAsync(CancellationToken.None);
        },
        nameof(StopFromIndicatorAsync));

    /// <summary>Shows the floating pill while a recording runs or saves, and takes it away otherwise; the one place that decides.</summary>
    private void RefreshRecordingIndicator()
    {
        var host = Host;

        if (host == null)
        {
            return;
        }

        var wanted = _session != null || _stopTask != null ? RecordingIndicatorOwner.ScreenRecording : RecordingIndicatorOwner.None;

        if (wanted == _indicatorOwner)
        {
            return;
        }

        _indicatorOwner = wanted;

        switch (wanted)
        {
            case RecordingIndicatorOwner.ScreenRecording:
                host.ShowRecordingIndicator(StopFromIndicatorAsync);
                host.UpdateRecordingIndicator(new RecordingIndicatorState(
                    RecordingElapsedText, _session == null ? RecordingIndicatorMode.Saving : RecordingIndicatorMode.Recording));
                break;
            default:
                host.HideRecordingIndicator();
                break;
        }
    }

    /// <summary>Whether the floating pill is currently showing the screen recording.</summary>
    private enum RecordingIndicatorOwner
    {
        None,
        ScreenRecording
    }

    /// <summary>Starts a recording, refusing to start a second one over a live session.</summary>
    /// <remarks>
    /// Guarded here, not only by the command's <c>CanExecute</c>, because <c>ExecuteAsync</c> does not consult it;
    /// overwriting <c>_session</c> would strand a live capture that nothing could stop.
    /// </remarks>
    private async Task StartRecordingAsync(CancellationToken cancellationToken)
    {
        if (_session != null || _startTask != null || _stopTask != null)
        {
            Log.Warn("AttachmentsPanel - Ignored a start while a recording was already running, starting or saving.");
            return;
        }

        var startTask = StartSessionAsync(cancellationToken);
        _startTask = startTask;

        try
        {
            await startTask;
        }
        finally
        {
            _startTask = null;
        }
    }

    private async Task StartSessionAsync(CancellationToken cancellationToken)
    {
        await EnsureCaptureNoteAsync();
        if (_captureOptions.RecordAppWindowOnly)
        {
            await StartAppWindowSessionAsync(cancellationToken);
            return;
        }

        if (!TryBeginCapture(out var noteId, out var host) || !EnsureCaptureSupported())
        {
            return;
        }

        // Recorded before the delay, so a note delete during the countdown is already refused.
        _recordingNoteId = noteId;

        await host.FlushPendingEditsAsync(cancellationToken);
        await host.PrepareForCaptureAsync(_captureOptions.HideMainWindow);

        var selection = await host.SelectCaptureRegionAsync();
        if (selection.Cancelled)
        {
            host.FinishCapture();
            _statusBar.ShowTransientMessage("Recording cancelled.");
            return;
        }

        AnnounceCaptureDelay();

        try
        {
            _session = await _capture.StartRecordingAsync(
                noteId,
                _captureOptions.BuildRecordingOptions(),
                _captureOptions.BuildRequest() with { Region = selection.Region },
                cancellationToken);
        }
        catch
        {
            // The window has to come back when the start threw; a started recording keeps it hidden until its stop.
            host.FinishCapture();
            throw;
        }

        _recordingHoldsWindow = true;
        BeginRecordingReadout();
    }

    /// <summary>Records only NotPad's own window: nothing is hidden, no region is asked for, and the screen is never read.</summary>
    /// <remarks>Works where screen capture is refused, so the platform's capture support is not consulted.</remarks>
    private async Task StartAppWindowSessionAsync(CancellationToken cancellationToken)
    {
        if (!TryBeginCapture(out var noteId, out var host))
        {
            return;
        }

        var windowCapture = host.CreateAppWindowCapture();
        if (windowCapture == null)
        {
            ReportCaptureOutcome("There is no NotPad window to record.");
            return;
        }

        _recordingNoteId = noteId;
        await host.FlushPendingEditsAsync(cancellationToken);
        AnnounceCaptureDelay();

        _session = await _capture.StartAppWindowRecordingAsync(
            noteId, _captureOptions.BuildRecordingOptions(), _captureOptions.DelaySeconds, windowCapture, cancellationToken);
        BeginRecordingReadout();
    }

    /// <summary>A session has just started: the pill, the status strip and the timer begin following it.</summary>
    private void BeginRecordingReadout()
    {
        var session = _session!;
        RefreshRecordingIndicator();

        _softWarningShown = false;
        _dropWarningShown = false;
        _healthWarningShown = false;
        session.Failed += OnSessionFailed;

        IsRecording = true;
        _statusBar.IsRecording = true;
        RecordingElapsedText = DurationConverter.Format(0);
        RecordingSizeText = ByteSizeConverter.Format(0);
        UpdateStatusRecordingText();
        _recordingTimer.Start();
    }

    /// <summary>Stops the session and attaches whatever it committed.</summary>
    /// <remarks>The result's outcome says whether anything was committed; an empty recording is discarded by the session.</remarks>
    private async Task StopRecordingAsync(CancellationToken cancellationToken)
    {
        var session = _session;
        if (session == null || _stopTask != null)
        {
            return;
        }

        var stopTask = StopSessionAsync(session, cancellationToken);
        _stopTask = stopTask;

        try
        {
            await stopTask;
        }
        finally
        {
            _stopTask = null;
            RefreshRecordingIndicator();
        }
    }

    private async Task StopSessionAsync(IRecordingSession session, CancellationToken cancellationToken)
    {
        // Cleared before the await so a second Stop cannot re-enter this while the first drains.
        _session = null;
        _recordingTimer.Stop();
        session.Failed -= OnSessionFailed;

        if (_indicatorOwner == RecordingIndicatorOwner.ScreenRecording)
        {
            Host?.UpdateRecordingIndicator(new RecordingIndicatorState(RecordingElapsedText, RecordingIndicatorMode.Saving));
        }

        _statusBar.ShowStickyMessage("Saving recording…");

        RecordingResult result;
        try
        {
            result = await session.StopAsync();
        }
        finally
        {
            if (_recordingHoldsWindow)
            {
                _recordingHoldsWindow = false;
                Host?.FinishCapture();
            }

            IsRecording = false;
            RefreshRecordingIndicator();

            _statusBar.IsRecording = false;
            UpdateStatusRecordingText();
            await session.DisposeAsync();
        }

        await AttachRecordingAsync(_recordingNoteId, result, cancellationToken);
    }

    /// <summary>Stores a finished recording on a note, shows its tile and exports the MP4, reporting the outcome as it goes.</summary>
    /// <returns>The stored attachment, or null when the result was not committed (already reported).</returns>
    private async Task<Attachment?> AttachRecordingAsync(
        Guid noteId,
        RecordingResult result,
        CancellationToken cancellationToken)
    {
        if (!result.IsCommitted)
        {
            var message = result.Outcome switch
            {
                RecordingOutcome.DiscardedEmpty => "That recording captured no frames and was discarded.",
                RecordingOutcome.DiscardedUnreadable =>
                    "That recording could not be saved: ffmpeg produced no readable video. The log has details.",
                _ => "That recording was stopped before anything could be kept."
            };

            ReportCaptureOutcome(message);
            Log.Warn($"AttachmentsPanel - Recording not committed. NoteId={noteId} Outcome={result.Outcome}");
            return null;
        }

        var attachment = await _attachments.AddRecordingAsync(
            noteId,
            BuildSequentialName(RECORDING_NAME_PREFIX),
            result,
            cancellationToken);

        // Said before the tile is built: the thumbnail runs ffmpeg, and "saved" must not wait on it.
        var outcome = result.StoppedByCap
            ? string.Create(
                CultureInfo.InvariantCulture,
                $"Recording stopped at the {RecordingFormat.MAX_RECORDING_SECONDS / 60}-minute limit and was saved.")
            : string.Create(
                CultureInfo.InvariantCulture,
                $"Recording saved: {DurationConverter.Format(result.DurationMs)}, {ByteSizeConverter.Format(result.ByteSize)}.");
        var reported = result.Notice == null ? outcome : outcome + " " + result.Notice;
        ReportCaptureOutcome(reported);

        await AppendAndPreviewAsync(attachment, noteId);

        // The MP4 is what plays in a chat or an email, so it is the copy; the .nxrec goes only when no MP4 could be made.
        var playable = result.FileName.EndsWith(AppConstants.MP4_EXTENSION, StringComparison.OrdinalIgnoreCase)
            ? attachment
            : await TryExportMp4Async(attachment, noteId, cancellationToken);
        var copied = await CopyRecordingToClipboardAsync(playable ?? attachment);

        // Without an MP4 a warning about it may be on show; it matters more than the copy and is left there.
        if (copied && playable != null)
        {
            ReportCaptureOutcome(reported + " " + RECORDING_COPIED_MESSAGE);
        }

        return attachment;
    }

    /// <summary>
    /// Writes an MP4 next to a freshly committed recording when ffmpeg is installed. The
    /// <c>.nxrec</c> stays, because it is what the built-in player replays and what survives a
    /// crash; the MP4 is the one that opens everywhere else.
    /// </summary>
    /// <returns>The MP4 attachment, or null when none was written (ffmpeg missing or the export failed, already reported).</returns>
    private async Task<Attachment?> TryExportMp4Async(Attachment recording, Guid noteId, CancellationToken cancellationToken)
    {
        var ffmpeg = Mp4Exporter.FindFfmpeg();
        if (ffmpeg == null)
        {
            if (!_ffmpegWarningShown)
            {
                _ffmpegWarningShown = true;
                _statusBar.ShowStickyMessage(
                    OperatingSystem.IsWindows()
                        ? "ffmpeg is missing from the NotPad install folder. Reinstall NotPad to restore it."
                        : "ffmpeg is not installed. Install it with your package manager (for example: sudo apt install ffmpeg).");
            }

            return null;
        }

        var mp4Name = FileNameSanitizer.ToSafeAttachmentFileName(recording.DisplayName, Mp4Exporter.MP4_EXTENSION);
        var mp4Path = Path.Combine(_paths.TempDirectory, mp4Name);

        try
        {
            _statusBar.ShowTransientMessage("Encoding MP4...");
            // Decoding every frame and writing the pipe is seconds of CPU; none of it on the UI thread.
            var nxrecPath = AttachmentLocator.GetPath(_fileStore, recording);
            var framesPerSecond = _captureOptions.FramesPerSecond;
            await Task.Run(() => _mp4Exporter.ExportAsync(ffmpeg, nxrecPath, mp4Path, framesPerSecond, cancellationToken), cancellationToken);

            var mp4 = await _attachments.ImportFileAsync(noteId, mp4Path, cancellationToken);
            await AppendAndPreviewAsync(mp4, noteId);
            return mp4;
        }
        catch (Exception exception) when (exception
            is InvalidOperationException or IOException or UnauthorizedAccessException or RecordingFormatException)
        {
            Log.Error($"AttachmentsPanel - MP4 export failed. AttachmentId={recording.Id}", exception);
            _statusBar.ShowStickyMessage($"The MP4 could not be written; the .nxrec recording is safe. {Describe(exception)}");
            return null;
        }
        finally
        {
            try
            {
                File.Delete(mp4Path);
            }
            catch (IOException)
            {
                // The temp folder is emptied on the next start anyway.
            }
        }
    }

    /// <summary>The status strip's recording readout: elapsed time and size while a session runs, empty otherwise.</summary>
    private void UpdateStatusRecordingText()
    {
        _statusBar.RecordingText = _session == null
            ? string.Empty
            : string.Create(CultureInfo.InvariantCulture, $"REC {RecordingElapsedText} {RecordingSizeText}");
    }

    private void OnRecordingTick(object? sender, EventArgs e)
    {
        var session = _session;
        if (session == null)
        {
            _recordingTimer.Stop();
            return;
        }

        var stats = session.ReadStats();
        RecordingElapsedText = DurationConverter.Format(stats.ElapsedMs);
        RecordingSizeText = ByteSizeConverter.Format(stats.BytesWritten);
        UpdateStatusRecordingText();

        var lagging = stats.Health is RecordingHealth.Lagging or RecordingHealth.Stalled;
        if (_indicatorOwner == RecordingIndicatorOwner.ScreenRecording)
        {
            Host?.UpdateRecordingIndicator(new RecordingIndicatorState(
                RecordingElapsedText, lagging ? RecordingIndicatorMode.Lagging : RecordingIndicatorMode.Recording));
        }

        if (lagging && !_healthWarningShown)
        {
            _healthWarningShown = true;
            Log.Warn($"AttachmentsPanel - Recording is falling behind. Health={stats.Health} ElapsedMs={stats.ElapsedMs} MediaMs={stats.MediaMs}");
            _statusBar.ShowStickyMessage(HEALTH_WARNING_MESSAGE);
        }

        if (!_softWarningShown && stats.ElapsedMs >= RecordingFormat.SOFT_WARNING_SECONDS * 1000L)
        {
            _softWarningShown = true;
            _statusBar.ShowStickyMessage(string.Create(
                CultureInfo.InvariantCulture,
                $"Recording has passed {RecordingFormat.SOFT_WARNING_SECONDS / 60} minutes; it stops automatically at {RecordingFormat.MAX_RECORDING_SECONDS / 60}."));
        }

        if (!_dropWarningShown && stats.DroppedFraction > DROP_WARNING_FRACTION)
        {
            _dropWarningShown = true;
            _statusBar.ShowStickyMessage("Frames are being dropped. Try Capture > Quality > Low.");
        }

        var pastCap = stats.ElapsedMs >= (RecordingFormat.MAX_RECORDING_SECONDS * 1000L) + CAP_BACKSTOP_GRACE_MS;
        if (pastCap && session.IsRunning)
        {
            Log.Warn($"AttachmentsPanel - Recording ran past the cap without stopping itself; stopping it. ElapsedMs={stats.ElapsedMs}");
        }

        if (!session.IsRunning || pastCap)
        {
            // The session stopped itself (cap reached or a worker failed): finish as the user's Stop
            // would, so the frames already written still become an attachment.
            _recordingTimer.Stop();
            _ = ExecuteGuardedAsync(() => StopRecordingAsync(CancellationToken.None), nameof(StopRecordingAsync));
        }
    }

    /// <summary>Raised on a recording worker thread. Nothing observable may be touched here.</summary>
    private void OnSessionFailed(object? sender, string message) =>
        Dispatcher.UIThread.Post(() =>
        {
            Log.Error($"AttachmentsPanel - Recording reported a failure. Message={message}");
            _statusBar.ShowStickyMessage($"The recording stopped early: {message}");
        });
}
