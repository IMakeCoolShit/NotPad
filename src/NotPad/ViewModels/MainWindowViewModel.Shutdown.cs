using System.Runtime.ExceptionServices;
using NotPad.Core;

namespace NotPad.ViewModels;

internal sealed partial class MainWindowViewModel
{
    private const string TRAY_NOTICE_KEEP_RUNNING = "Keep running";
    private const string TRAY_NOTICE_EXIT = "Exit";
    private const string TRAY_NOTICE_TITLE = "Keep running in the tray";
    private const string TRAY_NOTICE_HIDDEN =
        AppConstants.APP_NAME + " keeps running in the tray so " + AppConstants.SHORTCUT_QUICK_CAPTURE
        + " still works. Use the tray icon or start " + AppConstants.APP_NAME + " again to come back.";

    /// <summary>How long shutdown waits for the quick-note panel's queued writes; a stuck write must not trap the user.</summary>
    private const int QUICK_NOTE_WRITES_SHUTDOWN_WAIT_MS = 5000;

    private Task? _shutdownTask;

    /// <summary>Everything that must finish before the process may exit. Runs at most once.</summary>
    /// <remarks>
    /// Order matters: the recording is stopped first so its frames become an attachment, then the buffers are written,
    /// and the layout last, as the only part whose loss costs nothing. Single-shot because a logoff during the user's
    /// own close would otherwise run two passes, and <c>NoteTabViewModel.FlushAsync</c> is not re-entrant. Every caller
    /// is on the UI thread, so no lock is needed.
    /// </remarks>
    public Task ShutdownAsync() => _shutdownTask ??= ShutdownCoreAsync();

    /// <summary>
    /// Before a user quit: the tab-close Save / Don't save / Cancel prompt for every tab whose file edits the
    /// quit would otherwise drop. False to stay open. Once shutdown has begun (an automated caller ran
    /// <see cref="ShutdownAsync"/> directly) there is no one to ask, so it is true without prompting.
    /// </summary>
    public async Task<bool> ConfirmUnsavedFileChangesAsync()
    {
        if (IsShuttingDown)
        {
            return true;
        }

        foreach (var tab in OpenTabs.ToList())
        {
            if (!await ResolveUnsavedFileChangesAsync(tab, CancellationToken.None))
            {
                return false;
            }
        }

        return true;
    }

    public async Task FlushPendingEditsAsync(CancellationToken cancellationToken = default)
    {
        // One tab's failure must not leave the tabs after it unwritten, at shutdown least of all.
        Exception? firstFailure = null;
        foreach (var tab in OpenTabs.ToList())
        {
            try
            {
                await tab.FlushAsync(cancellationToken);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                Log.Error($"MainWindow - Pending edits could not be flushed. NoteId={tab.Id}", exception);
                if (firstFailure == null)
                {
                    firstFailure = exception;
                }
            }
        }

        if (firstFailure != null)
        {
            ExceptionDispatchInfo.Capture(firstFailure).Throw();
        }
    }

    /// <summary>True when the tray icon is shown, so hiding the shell leaves a way back. Set by <c>App</c>.</summary>
    public bool IsTrayAvailable { get; set; }

    /// <summary>Whether a user close hides the shell to the tray rather than exiting.</summary>
    /// <remarks>
    /// Only where the tray is known to give the window back. Elsewhere a close is a real exit: a minimise is ignored by
    /// tiling compositors, which would leave a window that cannot be closed.
    /// </remarks>
    public bool KeepRunningInTray => IsTrayAvailable && CanHideToTray && NotesPreferences.Current.KeepRunningInTray;

    /// <summary>
    /// True when the tray is known to give the window back. Set by <c>App</c>. A Linux desktop without a tray host
    /// accepts the icon and shows nothing, so there it is false.
    /// </summary>
    public bool CanHideToTray { get; set; }

    /// <summary>True once shutdown has begun; nothing new is shown after the draft has been flushed.</summary>
    private bool IsShuttingDown => _shutdownTask != null;

    /// <summary>Raised first in shutdown, before any flush: the hotkeys, the tray and the instance channel are let go.</summary>
    public event EventHandler? ShutdownStarting;

    /// <summary>
    /// Before the first hide to the tray, says once that NotPad keeps running there. True to hide; false when the user
    /// chose Exit (or no dialog could be shown, which is a plain close).
    /// </summary>
    internal async Task<bool> ConfirmKeepRunningInTrayAsync()
    {
        if (NotesPreferences.Current.TrayNoticeShown)
        {
            return true;
        }

        var keepRunning = await Dialogs.ConfirmAsync(
            TRAY_NOTICE_TITLE,
            TRAY_NOTICE_HIDDEN,
            TRAY_NOTICE_KEEP_RUNNING,
            TRAY_NOTICE_EXIT);

        // Exit is the user's answer for next time too, so later closes exit silently; Settings turns it back on. The store
        // logs and absorbs its own write failures, and the notice then simply comes back next time.
        await NotesPreferences.UpdateAsync(
            preferences =>
            {
                preferences.TrayNoticeShown = true;
                preferences.KeepRunningInTray = keepRunning;
            },
            CancellationToken.None);
        return keepRunning;
    }

    /// <summary>Waits, for a bounded time, for the quick-note panel's queued writes. Never throws.</summary>
    internal async Task DrainQuickNoteWritesAsync()
    {
        var pending = QuickNotes.PendingWrites;
        var finished = await Task.WhenAny(pending, Task.Delay(QUICK_NOTE_WRITES_SHUTDOWN_WAIT_MS));
        if (finished != pending)
        {
            Log.Warn($"MainWindow - quick note writes still running at close - WaitMs={QUICK_NOTE_WRITES_SHUTDOWN_WAIT_MS}");
        }
        else if (pending.IsFaulted)
        {
            Log.Warn($"MainWindow - a queued quick note write failed - Error={pending.Exception?.InnerException?.GetType().Name}");
        }
    }

    private async Task ShutdownCoreAsync()
    {
        try
        {
            // First: the chords, the tray and the instance channel go before the flush, so nothing starts new work.
            ShutdownStarting?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception exception)
        {
            // Last-resort boundary for the subscribers: shutdown must still write everything below.
            Log.Error("MainWindow - A shutdown-starting handler failed.", exception);
        }

        try
        {
            await Attachments.StopRecordingIfRunningAsync();
        }
        catch (Exception exception)
        {
            // A failed stop must not prevent the note buffers below from being written; the session has already
            // preserved whatever frames reached disk.
            Log.Error("MainWindow - Recording could not be stopped during shutdown.", exception);
        }

        // Before the tabs: a card restored by an editor undo is queued here, and the note is saved without its text.
        // A card still in F2 edit is saved as Enter would, quietly: no dialog over a closing app. It queues, so drain after.
        await QuickNotes.FlushPendingEditsAsync(quiet: true);
        await DrainQuickNoteWritesAsync();

        try
        {
            await FlushPendingEditsAsync(CancellationToken.None);
        }
        catch (Exception exception)
        {
            Log.Error("MainWindow - Pending edits could not be flushed during shutdown.", exception);
        }

        if (QuickCaptureIfBuilt is { } capture)
        {
            // Never throws: the box's unsent text is the one thing here that exists nowhere else.
            await capture.FlushDraftAsync();
        }

        // A deferred autosave has no next tick once the process exits.
        foreach (var tab in OpenTabs.ToList())
        {
            try
            {
                if (await tab.SaveUnsavedCopyIfPendingAsync(CancellationToken.None) is { } copyPath)
                {
                    Log.Warn($"MainWindow - Unsaved edits were written to the conflicts folder. NoteId={tab.Id} Path={copyPath}");
                }
            }
            catch (Exception exception)
            {
                Log.Error($"MainWindow - Unsaved edits could not be preserved during shutdown. NoteId={tab.Id}", exception);
            }
        }

        // A close during startup would otherwise overwrite the saved layout with the defaults.
        if (!_layoutRestored)
        {
            return;
        }

        try
        {
            await PersistLayoutAsync(CancellationToken.None);
        }
        catch (Exception exception)
        {
            Log.Error("MainWindow - Layout could not be persisted during shutdown.", exception);
        }
    }
}
