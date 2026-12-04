using CommunityToolkit.Mvvm.Input;
using NotPad.Core.Instance;
using NotPad.Core.Storage;
using NotPad.Services;

namespace NotPad.ViewModels;

internal sealed partial class MainWindowViewModel
{
    private QuickCaptureViewModel? _quickCapture;

    /// <summary>The one build of the box, shared by every caller, so nobody gets a box whose draft is still loading.</summary>
    private Task<QuickCaptureViewModel>? _quickCaptureBuild;
    private readonly QuickNoteDraftStore _quickNoteDrafts;

    /// <summary>Where quick capture appends by default.</summary>
    public InboxNoteLocator Inbox { get; }

    /// <summary>Ctrl+Shift+3, from anywhere: the jot box comes up aimed at the Inbox or the current note, or goes away.</summary>
    [RelayCommand]
    private Task ToggleQuickCaptureAsync() => ExecuteGuardedAsync(
        async () =>
        {
            var capture = await EnsureQuickCaptureAsync();
            if (!IsShuttingDown)
            {
                View?.ToggleQuickCapture(capture);
            }
        },
        nameof(ToggleQuickCaptureAsync));

    /// <summary>Quick note and tray preferences; the one writer of them, shared by the box, Settings and the shell.</summary>
    public NotesPreferencesStore NotesPreferences { get; }

    /// <summary>The jot box's ViewModel once it is built and its draft is loaded, for the shutdown flush; null otherwise.</summary>
    internal QuickCaptureViewModel? QuickCaptureIfBuilt => _quickCapture;

    /// <summary>Logs how long the box took from the press to typeable; the one number the instant-open goal is measured by.</summary>
    internal void ReportQuickCaptureShown(long elapsedMs) => Log.Info($"QuickCapture - shown - Ms={elapsedMs}");

    /// <summary>The tray and the menu: the box comes up without remembering a window to return to.</summary>
    [RelayCommand]
    private Task ShowQuickCaptureAsync() => ExecuteGuardedAsync(
        async () =>
        {
            var capture = await EnsureQuickCaptureAsync();
            if (!IsShuttingDown)
            {
                View?.ShowQuickCapture(capture, rememberForeground: false);
            }
        },
        nameof(ShowQuickCaptureAsync));

    /// <summary>Builds the box and its window, hidden, after start-up, so the first press is instant.</summary>
    internal async Task PrewarmQuickCaptureAsync()
    {
        try
        {
            var capture = await EnsureQuickCaptureAsync();
            View?.PrewarmQuickCapture(capture);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // A deliberately silent boundary: a cold first press is the only cost, and the press builds (and reports)
            // whatever the warm-up could not.
            Log.Warn($"MainWindow - quick note warm-up failed - Error={exception.GetType().Name}");
        }
    }

    /// <summary>Does what a second copy of the application asked: show the shell, open the box, or open a file.</summary>
    internal Task HandleInstanceCommandAsync(InstanceCommand command) => ExecuteGuardedAsync(
        async () =>
        {
            Log.Info($"MainWindow - instance command - Kind={command.Kind}");
            if (IsShuttingDown)
            {
                // Arrived just before the channel stopped: the draft is already flushed, so nothing new opens.
                return;
            }

            switch (command.Kind)
            {
                case InstanceCommandKind.QuickNote:
                    var capture = await EnsureQuickCaptureAsync();

                    // Again after the build: shutdown may have put the box away and flushed its draft meanwhile.
                    if (!IsShuttingDown)
                    {
                        View?.ShowQuickCapture(capture, rememberForeground: true);
                    }

                    break;
                case InstanceCommandKind.Open when command.Path is { } path && File.Exists(path):
                    View?.ShowFromTray();
                    await WhenInitializedAsync();
                    await OpenStartupPathAsync(path, CancellationToken.None);
                    break;
                case InstanceCommandKind.Open:
                    // The path is the user's own file name, so it is never logged.
                    Log.Warn("MainWindow - instance command ignored, the file is gone - Kind=Open");
                    View?.ShowFromTray();
                    break;
                default:
                    View?.ShowFromTray();
                    break;
            }
        },
        nameof(HandleInstanceCommandAsync));

    /// <summary>A new note holding <paramref name="text"/>, titled by its first line and not opened; for "Move to new note".</summary>
    private async Task<Guid> CreateUntitledNoteWithTextAsync(string text, CancellationToken cancellationToken)
    {
        var created = await _notes.CreateWithContentAsync(null, text, openTab: false, cancellationToken);
        await RefreshNotesAsync(cancellationToken);
        return created.Id;
    }

    /// <summary>A fresh note picker over this shell's notes.</summary>
    internal NotePickerViewModel CreateNotePicker() => new(_notes, Dialogs, Log);

    /// <summary>The jot box's ViewModel, built on first use; every caller waits for the same load of the target and draft.</summary>
    /// <remarks>A build that failed is tried again on the next call rather than cached.</remarks>
    internal Task<QuickCaptureViewModel> EnsureQuickCaptureAsync()
    {
        if (_quickCaptureBuild is { IsFaulted: true } or { IsCanceled: true })
        {
            _quickCaptureBuild = null;
        }

        return _quickCaptureBuild ??= BuildQuickCaptureAsync();
    }

    private async Task<QuickCaptureViewModel> BuildQuickCaptureAsync()
    {
        QuickCaptureViewModel capture = new(
            QuickNotes,
            Attachments,
            () => SelectedTab,
            this,
            Inbox,
            NotesPreferences,
            _quickNoteDrafts,
            CreateNotePicker(),
            StatusBar.ShowStickyMessage,
            Dialogs,
            Log);

        // Idempotent: the shell loads the preferences at startup, and this covers a box built before that finished.
        await NotesPreferences.LoadAsync(CancellationToken.None);
        await capture.LoadAsync(CancellationToken.None);

        // Published only now: a shutdown flush of a box whose draft never loaded would replace that draft.
        _quickCapture = capture;
        return capture;
    }

    /// <summary>Opens the Inbox note, creating it when there is none yet.</summary>
    [RelayCommand]
    private Task OpenInboxAsync() => ExecuteGuardedAsync(
        async () =>
        {
            var id = await Inbox.GetOrCreateAsync(CancellationToken.None);
            await OpenNoteAsync(id);
        },
        nameof(OpenInboxAsync));
}
