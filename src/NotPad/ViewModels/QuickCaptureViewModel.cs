using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Globalization;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using NotPad.Core;
using NotPad.Core.Notes;
using NotPad.Core.Storage;
using NotPad.Models;
using NotPad.Services;

namespace NotPad.ViewModels;

/// <summary>The floating quick-note box: a jot sent to the Inbox, beside the current note, or to any note picked by name.</summary>
/// <remarks>
/// <para>
/// Nothing here styles or interprets the text beyond two rules: trailing whitespace is dropped for every target, and an
/// opt-in setting prefixes each appended line with the time. The box never switches the main window's tab.
/// </para>
/// <para>
/// <b>Typing never loses characters.</b> A send takes the text and empties the box synchronously, before any await, so
/// keys typed while the note is being written start the next jot. A failed send puts its text back in front of
/// whatever was typed meanwhile.
/// </para>
/// <para>
/// <b>The draft is never lost.</b> The unsent text is written to a file shortly after each pause in typing and when
/// the box hides, and is read back when the box is built, so a crash or an exit keeps it.
/// </para>
/// <para>
/// <b>The last jot can be taken back.</b> Undo removes exactly what was added, and only while the note still ends with
/// it; anything written after it means the user moved on, and nothing is removed.
/// </para>
/// <para>
/// <b>Failures never raise a dialog.</b> The box is shown over whatever the user is doing, often with the shell hidden;
/// a modal owned by a hidden window would land behind their work.
/// </para>
/// </remarks>
internal sealed partial class QuickCaptureViewModel(
    QuickNotesPanelViewModel quickNotes,
    AttachmentsPanelViewModel attachments,
    Func<NoteTabViewModel?> selectedTab,
    INoteWriter writer,
    InboxNoteLocator inbox,
    NotesPreferencesStore preferences,
    QuickNoteDraftStore drafts,
    NotePickerViewModel picker,
    Action<string> showStickyStatus,
    IDialogService dialogs,
    ILogSink log) : ViewModelBase(dialogs, log)
{
    private const string NO_NOTE_TITLE = "No note is open";
    private const string PICKED_NOTE_TITLE = "Note";
    private const string UNDO_TEXT = "Undo";
    private const string BESIDE_PREFIX = "Beside ";
    private const string ADDED_PREFIX = "Added to ";
    private const string ADDED_SUFFIX = ".";
    private const string PLACEHOLDER_INBOX = "Jot something… Enter adds to Inbox";
    private const string PLACEHOLDER_CURRENT_NOTE = "Jot something… Enter adds a card beside ";
    private const string PLACEHOLDER_NOTE = "Jot something… Enter appends to ";
    private const string PLACEHOLDER_NO_TARGET = "Open a note first, or press " + PICK_TARGET_GESTURE + " to pick one";
    private const string PICK_TARGET_GESTURE = AppConstants.SHORTCUT_QUICK_CAPTURE_PICK_TARGET;
    private const string HINT_INBOX = "Enter adds to Inbox, " + AppConstants.SHORTCUT_QUICK_CAPTURE_SEND_AND_CLOSE + " adds and closes. Shift+Enter for a new line.";
    private const string HINT_NOTE = "Enter appends, " + AppConstants.SHORTCUT_QUICK_CAPTURE_SEND_AND_CLOSE + " appends and closes. " + PICK_TARGET_GESTURE + " changes the note.";
    private const string HINT_NO_TARGET = "No note is open. Press " + PICK_TARGET_GESTURE + " to pick where the jot goes.";
    private const string NO_TARGET_FOR_PASTE = "There is no note to attach to. Press " + PICK_TARGET_GESTURE + " to pick one.";
    private const string NOTE_GONE = "That note is gone, or linked to a file. Pick another (" + PICK_TARGET_GESTURE + ").";
    private const string TARGET_TOOL_TIP = "Change target (" + PICK_TARGET_GESTURE + ")";
    private const string UNDO_TOOL_TIP = "Take the last jot back out (" + AppConstants.QUICK_NOTE_UNDO_GESTURE + " in an empty box)";
    private const string ADD_TOOL_TIP = "Add this jot (Enter). " + AppConstants.SHORTCUT_QUICK_CAPTURE_SEND_AND_CLOSE + " adds and closes.";
    private const string UNDO_REMOVED = "Took it back out.";
    private const string UNDO_CHANGED = "That note changed since; nothing was removed.";
    private const string UNDO_NOTE_MISSING = "That note is gone.";
    private const string UNDO_NOT_WRITABLE = "That note can't be changed here.";
    private const string STAMP_SEPARATOR = " ";
    private const char LINE_FEED = '\n';

    private readonly SemaphoreSlim _commitGate = new(1, 1);

    private bool _loaded;
    private bool _restoringDraft;

    /// <summary>True when the text changed since it was last written; a draft that was never read is never overwritten.</summary>
    private bool _draftDirty;

    /// <summary>The jot being sent: it is in neither the box nor the note yet, so every draft write keeps it.</summary>
    private string? _inFlight;
    private bool _isShown;

    /// <summary>Counts hides, so a send that finishes after the box was put away does not arm undo on it.</summary>
    private int _hideCount;
    private bool _pickerSubscribed;
    private bool _tilesSubscribed;
    private CancellationTokenSource? _draftCancellation;
    private Guid? _targetNoteId;
    private string? _targetNoteTitle;
    private LastJot? _lastJot;

    [ObservableProperty]
    public partial string Text { get; set; } = string.Empty;

    [ObservableProperty]
    public partial QuickCaptureTarget Target { get; set; } = QuickCaptureTarget.CurrentNote;

    [ObservableProperty]
    public partial string TargetTitle { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool HasTarget { get; set; } = true;

    [ObservableProperty]
    public partial string StatusText { get; set; } = string.Empty;

    /// <summary>True while the last jot can be taken back out.</summary>
    [ObservableProperty]
    public partial bool CanUndoLastJot { get; set; }

    /// <summary>The note picker shown inside the box by Ctrl+T.</summary>
    public NotePickerViewModel Picker => picker;

    public string UndoText => UNDO_TEXT;

    public string TargetToolTip => TARGET_TOOL_TIP;

    public string UndoToolTip => UNDO_TOOL_TIP;

    public string AddToolTip => ADD_TOOL_TIP;

    /// <summary>What the empty box says: where Enter will send the jot.</summary>
    public string Placeholder => !HasTarget
        ? PLACEHOLDER_NO_TARGET
        : Target switch
        {
            QuickCaptureTarget.CurrentNote => PLACEHOLDER_CURRENT_NOTE + TargetTitle,
            QuickCaptureTarget.Note => PLACEHOLDER_NOTE + TargetTitle,
            _ => PLACEHOLDER_INBOX
        };

    /// <summary>The newest attachments of the current note, newest first, to drag into the text as links.</summary>
    public ObservableCollection<AttachmentItemViewModel> RecentAttachments { get; } = [];

    public bool HasRecentAttachments => RecentAttachments.Count > 0;

    public bool IsInboxTarget => Target == QuickCaptureTarget.Inbox;

    /// <summary>The open note's latest captures, offered for every target: a jot for another note gets its own copies.</summary>
    public bool ShowRecentAttachments => HasRecentAttachments;

    public bool CanCommit => HasTarget && !string.IsNullOrWhiteSpace(Text);

    /// <summary>Asks the window to hide; the argument says whether focus should go back to the previous application.</summary>
    public event EventHandler<bool>? CloseRequested;

    /// <summary>Asks the window to put the caret back in the text, after the picker closes.</summary>
    public event EventHandler? FocusTextRequested;

    /// <summary>Reads the saved target and the saved draft. Idempotent; the shell loads the preferences themselves.</summary>
    public async Task LoadAsync(CancellationToken cancellationToken)
    {
        if (_loaded)
        {
            return;
        }

        _loaded = true;
        var current = preferences.Current;
        if (!current.TargetPicked)
        {
            Target = QuickCaptureTarget.CurrentNote;
        }
        else if (current.CaptureTarget == QuickCaptureTarget.Note && current.TargetNoteId is { } noteId)
        {
            _targetNoteId = noteId;
            _targetNoteTitle = current.TargetTitle ?? PICKED_NOTE_TITLE;
            Target = QuickCaptureTarget.Note;
        }
        else
        {
            Target = current.CaptureTarget == QuickCaptureTarget.CurrentNote ? QuickCaptureTarget.CurrentNote : QuickCaptureTarget.Inbox;
        }

        var draft = await drafts.LoadAsync(cancellationToken);
        _restoringDraft = true;
        try
        {
            // Never over something already typed: the draft goes in front of it.
            if (draft.Length > 0)
            {
                Text = Text.Length == 0 ? draft : draft + LINE_FEED + Text;
            }
        }
        finally
        {
            _restoringDraft = false;
        }

        Refresh();
    }

    /// <summary>The box came up: aim at the current target and keep the tiles live while it is visible.</summary>
    public void OnShown()
    {
        _isShown = true;
        Refresh();
        if (!_tilesSubscribed)
        {
            attachments.Items.CollectionChanged += OnAttachmentsChanged;
            _tilesSubscribed = true;
        }
    }

    /// <summary>The box went away: stop following the tiles, save the draft now, and close the picker quietly.</summary>
    public void OnHidden()
    {
        _isShown = false;
        _hideCount++;
        if (_tilesSubscribed)
        {
            attachments.Items.CollectionChanged -= OnAttachmentsChanged;
            _tilesSubscribed = false;
        }

        if (Picker.IsOpen)
        {
            // Cancelled fires, and is ignored while hidden: nothing should take focus in a hidden window.
            Picker.CancelCommand.Execute(null);
        }

        // Undo is offered right after a send; a box put away and brought back is a new jot.
        ExpireLastJot();
        _ = FlushDraftAsync();
    }

    /// <summary>Writes the draft now, skipping the typing pause. Never throws, and writes nothing when nothing changed.</summary>
    public async Task FlushDraftAsync()
    {
        CancelDraftSave();
        try
        {
            await SaveDraftIfDirtyAsync();
        }
        catch (ObjectDisposedException)
        {
            // The store went with the shell; there is nothing left to write to.
            Log.Warn("QuickCapture - draft not flushed, the store is closed");
        }
    }

    /// <summary>
    /// Writes what is not yet anywhere else: the jot in flight, then the box's text. Skipped when the text has not changed
    /// since it was loaded or last written, so a draft that could not be read is never replaced by an empty box.
    /// </summary>
    private async Task SaveDraftIfDirtyAsync()
    {
        if (!_draftDirty && _inFlight == null)
        {
            return;
        }

        var content = _inFlight == null ? Text : Text.Length == 0 ? _inFlight : _inFlight + LINE_FEED + Text;
        _draftDirty = false;
        var saved = false;
        try
        {
            await drafts.SaveAsync(content, CancellationToken.None);
            saved = true;
        }
        finally
        {
            if (!saved)
            {
                // Still unwritten: the next pause, hide or shutdown tries again.
                _draftDirty = true;
            }
        }
    }

    private void ExpireLastJot()
    {
        _lastJot = null;
        CanUndoLastJot = false;
    }

    /// <summary>Re-aims at the current target. Called every time the box is shown and after a pick.</summary>
    public void Refresh()
    {
        var tab = selectedTab();
        switch (Target)
        {
            case QuickCaptureTarget.CurrentNote:
                HasTarget = tab != null;
                TargetTitle = tab?.Title ?? NO_NOTE_TITLE;
                break;
            case QuickCaptureTarget.Note:
                HasTarget = _targetNoteId != null;
                TargetTitle = (_targetNoteId is { } id ? writer.FindOpenTab(id)?.Title : null) ?? _targetNoteTitle ?? PICKED_NOTE_TITLE;
                break;
            default:
                HasTarget = true;
                TargetTitle = AppConstants.INBOX_NOTE_TITLE;
                break;
        }

        RebuildTiles();
        StatusText = DescribeQueue();
    }

    /// <summary>Pastes a clipboard image or file as an attachment on the note the jot goes to; returns the names for links.</summary>
    public async Task<IReadOnlyList<string>> PasteAttachmentsAsync()
    {
        IReadOnlyList<string> names = [];
        await ExecuteGuardedAsync(
            async () =>
            {
                var noteId = await ResolveJotNoteIdAsync();
                if (noteId == null)
                {
                    StatusText = NO_TARGET_FOR_PASTE;
                    return;
                }

                names = await attachments.PasteAttachmentsFromClipboardAsync(noteId.Value);
            },
            nameof(PasteAttachmentsAsync));

        return names;
    }

    /// <summary>
    /// Attachments dragged in from the open note: the note the jot goes to gets its own copy of each, so the links work
    /// there. Returns the names for links.
    /// </summary>
    public async Task<IReadOnlyList<string>> LinkDroppedAttachmentsAsync(IReadOnlyList<string> displayNames)
    {
        IReadOnlyList<string> names = [];
        await ExecuteGuardedAsync(
            async () =>
            {
                var noteId = await ResolveJotNoteIdAsync();
                if (noteId == null)
                {
                    StatusText = NO_TARGET_FOR_PASTE;
                    return;
                }

                names = await attachments.CopyToNoteAsync(noteId.Value, displayNames);
            },
            nameof(LinkDroppedAttachmentsAsync));

        return names;
    }

    /// <summary>The note a jot sent now would land in, creating the Inbox if that is the target; null when there is none.</summary>
    private async Task<Guid?> ResolveJotNoteIdAsync() => Target switch
    {
        QuickCaptureTarget.Inbox => await inbox.GetOrCreateAsync(CancellationToken.None),
        QuickCaptureTarget.Note => _targetNoteId,
        _ => selectedTab()?.Id
    };

    /// <summary>The remembered spot for the screen with <paramref name="screenKey"/>, or null.</summary>
    public BoxPlacement? FindPlacement(string screenKey) =>
        preferences.Current.BoxPlacements.FirstOrDefault(placement => string.Equals(placement.ScreenKey, screenKey, StringComparison.Ordinal));

    /// <summary>The save started by the last <see cref="RememberPlacement"/>; the store's gate runs them in call order. For tests.</summary>
    internal Task LastPlacementSave { get; private set; } = Task.CompletedTask;

    /// <summary>Remembers where the box was left on one screen, most recent first.</summary>
    /// <remarks>Fire-and-forget for the window, which hides at once; the save is kept in <see cref="LastPlacementSave"/>.</remarks>
    public void RememberPlacement(BoxPlacement placement) =>
        LastPlacementSave = ExecuteGuardedAsync(
            () => preferences.UpdateAsync(current =>
            {
                current.BoxPlacements.RemoveAll(stored => string.Equals(stored.ScreenKey, placement.ScreenKey, StringComparison.Ordinal));
                current.BoxPlacements.Insert(0, placement);
                if (current.BoxPlacements.Count > AppConstants.MAX_QUICK_CAPTURE_PLACEMENTS)
                {
                    current.BoxPlacements.RemoveRange(
                        AppConstants.MAX_QUICK_CAPTURE_PLACEMENTS,
                        current.BoxPlacements.Count - AppConstants.MAX_QUICK_CAPTURE_PLACEMENTS);
                }
            }),
            nameof(RememberPlacement));

    /// <summary>Records whether focus went back to the previous application; the window has no log of its own.</summary>
    public void NoteFocusRestore(bool restored) => Log.Info($"QuickCapture - focus restore - Restored={restored}");

    /// <summary>Records a paste the window could not read; never the clipboard contents.</summary>
    public void NotePasteFailure(Exception exception) => Log.Warn($"QuickCapture - paste failed - Error={exception.GetType().Name}");

    /// <summary>A modal over a hidden shell lands behind the user's work; the box and the status bar say it instead.</summary>
    protected override Task ReportFailureAsync(string message, string details)
    {
        StatusText = message;
        showStickyStatus(message);
        return Task.CompletedTask;
    }

    partial void OnTextChanged(string value)
    {
        OnPropertyChanged(nameof(CanCommit));
        if (_restoringDraft)
        {
            return;
        }

        _draftDirty = true;
        ScheduleDraftSave();

        // Typing means the user moved on: undo would otherwise take a jot they no longer see, and Ctrl+Z belongs to the text.
        if (value.Length > 0 && _inFlight == null)
        {
            ExpireLastJot();
        }
    }

    partial void OnHasTargetChanged(bool value)
    {
        OnPropertyChanged(nameof(CanCommit));
        OnPropertyChanged(nameof(Placeholder));
    }

    partial void OnTargetTitleChanged(string value) => OnPropertyChanged(nameof(Placeholder));

    partial void OnTargetChanged(QuickCaptureTarget value)
    {
        OnPropertyChanged(nameof(IsInboxTarget));
        OnPropertyChanged(nameof(ShowRecentAttachments));
        OnPropertyChanged(nameof(Placeholder));
    }

    [RelayCommand]
    private Task CommitAsync() => ExecuteGuardedAsync(() => CommitCoreAsync(close: false), nameof(CommitAsync));

    [RelayCommand]
    private Task CommitAndCloseAsync() => ExecuteGuardedAsync(() => CommitCoreAsync(close: true), nameof(CommitAndCloseAsync));

    [RelayCommand]
    private Task UndoLastJotAsync() => ExecuteGuardedAsync(
        async () =>
        {
            await _commitGate.WaitAsync();
            try
            {
                var jot = _lastJot;
                if (jot == null)
                {
                    return;
                }

                ExpireLastJot();

                // A busy tab or a failed write is worth another try; only a final answer uses the undo up.
                var settled = false;
                try
                {
                    bool removed;
                    if (jot.Card is { } card)
                    {
                        removed = await quickNotes.UndoAddAsync(card, CancellationToken.None);
                        StatusText = removed ? UNDO_REMOVED : UNDO_CHANGED;
                        settled = true;
                    }
                    else
                    {
                        var outcome = await writer.RemoveAppendedAsync(jot.NoteId, jot.Appended, CancellationToken.None);
                        removed = outcome == JotUndoOutcome.Removed;
                        settled = outcome != JotUndoOutcome.NotWritable;
                        StatusText = outcome switch
                        {
                            JotUndoOutcome.Removed => UNDO_REMOVED,
                            JotUndoOutcome.NoteMissing => UNDO_NOTE_MISSING,
                            JotUndoOutcome.NotWritable => UNDO_NOT_WRITABLE,
                            _ => UNDO_CHANGED
                        };
                    }

                    Log.Info($"QuickCapture - last jot undone - NoteId={jot.NoteId} Target={jot.Target} Removed={removed}");

                    // Undo gives the jot back for editing, in front of anything typed since, so it is never only in history.
                    if (removed)
                    {
                        Text = Text.Length == 0 ? jot.Sent : jot.Sent + LINE_FEED + Text;
                    }
                }
                finally
                {
                    if (!settled)
                    {
                        _lastJot = jot;
                        CanUndoLastJot = true;
                    }
                }
            }
            finally
            {
                _commitGate.Release();
            }
        },
        nameof(UndoLastJotAsync));

    [RelayCommand]
    private Task OpenPickerAsync() => ExecuteGuardedAsync(
        () =>
        {
            if (!_pickerSubscribed)
            {
                _pickerSubscribed = true;
                Picker.Picked += OnPicked;
                Picker.Cancelled += OnPickerCancelled;
            }

            List<NotePickerItemViewModel> items = [new(NotePickerItemKind.Inbox, noteId: null, AppConstants.INBOX_NOTE_TITLE, detail: null)];
            if (selectedTab() is { } tab && !string.Equals(tab.Title, AppConstants.INBOX_NOTE_TITLE, StringComparison.Ordinal))
            {
                items.Add(new NotePickerItemViewModel(NotePickerItemKind.CurrentNote, tab.Id, BESIDE_PREFIX + tab.Title, detail: null));
            }

            foreach (var recent in preferences.Current.RecentTargets)
            {
                items.Add(new NotePickerItemViewModel(NotePickerItemKind.Note, recent.NoteId, recent.Title, detail: null));
            }

            return Picker.OpenAsync(items);
        },
        nameof(OpenPickerAsync));

    private void OnPicked(object? sender, NotePickerItemViewModel item) => _ = ExecuteGuardedAsync(() => ApplyPickAsync(item), nameof(ApplyPickAsync));

    private void OnPickerCancelled(object? sender, EventArgs e)
    {
        if (_isShown)
        {
            FocusTextRequested?.Invoke(this, EventArgs.Empty);
        }
    }

    private async Task ApplyPickAsync(NotePickerItemViewModel item)
    {
        switch (item.Kind)
        {
            case NotePickerItemKind.Note when item.NoteId is { } noteId:
                _targetNoteId = noteId;
                _targetNoteTitle = item.Title;
                Target = QuickCaptureTarget.Note;
                break;
            case NotePickerItemKind.CurrentNote:
                Target = QuickCaptureTarget.CurrentNote;
                break;
            default:
                Target = QuickCaptureTarget.Inbox;
                break;
        }

        Refresh();
        if (_isShown)
        {
            FocusTextRequested?.Invoke(this, EventArgs.Empty);
        }

        var target = Target;
        var targetNoteId = target == QuickCaptureTarget.Note ? _targetNoteId : null;
        var targetTitle = target == QuickCaptureTarget.Note ? _targetNoteTitle : null;
        await preferences.UpdateAsync(current =>
        {
            current.CaptureTarget = target;
            current.TargetNoteId = targetNoteId;
            current.TargetTitle = targetTitle;
            current.TargetPicked = true;
        });
        Log.Info($"QuickCapture - target picked - Target={target} NoteId={targetNoteId}");
    }

    /// <summary>Sends the jot. The text leaves the box before the first await, and comes back in front if the send fails.</summary>
    private async Task CommitCoreAsync(bool close)
    {
        await _commitGate.WaitAsync();
        var sent = string.Empty;
        var sentOk = false;
        var hideCountAtSend = _hideCount;
        try
        {
            if (!HasTarget)
            {
                return;
            }

            sent = Text.TrimEnd();
            if (sent.Length == 0)
            {
                return;
            }

            // Synchronously, before any await: keys typed from here on belong to the next jot. Until the note has it, the
            // jot is kept in every draft write, so a crash or an exit mid-send loses nothing.
            _inFlight = sent;
            Text = string.Empty;

            var target = Target;
            var body = target != QuickCaptureTarget.CurrentNote && preferences.Current.StampJots ? Stamp(sent) : sent;
            var jot = target switch
            {
                QuickCaptureTarget.CurrentNote => await AddCardAsync(sent),
                QuickCaptureTarget.Note => await AppendToPickedNoteAsync(body, sent),
                _ => await AppendToInboxAsync(body, sent)
            };

            if (jot == null)
            {
                return;
            }

            sentOk = true;
            _inFlight = null;
            _draftDirty = true;

            // Undo is offered only right after a send the user is still looking at; a hide meanwhile already moved on.
            if (_hideCount == hideCountAtSend)
            {
                _lastJot = jot;
                CanUndoLastJot = true;
            }
            StatusText = ADDED_PREFIX + TargetTitle + ADDED_SUFFIX;
            await FlushDraftAsync();
            if (close)
            {
                CloseRequested?.Invoke(this, true);
            }
        }
        finally
        {
            _inFlight = null;
            if (!sentOk && sent.Length > 0)
            {
                // The sent text first, then anything typed while it was in flight.
                Text = Text.Length > 0 ? sent + LINE_FEED + Text : sent;
            }

            _commitGate.Release();
        }
    }

    /// <summary>Appends to the inbox; once more after re-resolving it when it was deleted or bound to a file meanwhile.</summary>
    /// <exception cref="InvalidOperationException">The inbox could not be written even after re-resolving it.</exception>
    private async Task<LastJot> AppendToInboxAsync(string body, string sent)
    {
        var id = await inbox.GetOrCreateAsync(CancellationToken.None);
        var receipt = await AppendOnceAsync(id, body);
        if (receipt.Outcome is NoteWriteOutcome.NoteMissing or NoteWriteOutcome.NotAppendable)
        {
            Log.Warn($"QuickCapture - inbox not writable, resolving it again - NoteId={id} Outcome={receipt.Outcome}");
            inbox.Forget();
            id = await inbox.GetOrCreateAsync(CancellationToken.None);
            receipt = await AppendOnceAsync(id, body);
        }

        if (receipt.Outcome is NoteWriteOutcome.NoteMissing or NoteWriteOutcome.NotAppendable)
        {
            throw new InvalidOperationException("The inbox note could not be written.");
        }

        Log.Info($"QuickCapture - added to inbox - NoteId={id} Outcome={receipt.Outcome} Chars={body.Length}");
        return new LastJot(QuickCaptureTarget.Inbox, id, receipt.Appended, Card: null, sent);
    }

    /// <summary>Appends to the picked note. A note that is gone or bound to a file is a refusal, said in the box.</summary>
    private async Task<LastJot?> AppendToPickedNoteAsync(string body, string sent)
    {
        if (_targetNoteId is not { } id)
        {
            return null;
        }

        var receipt = await AppendOnceAsync(id, body);
        if (receipt.Outcome is NoteWriteOutcome.NoteMissing or NoteWriteOutcome.NotAppendable)
        {
            Log.Warn($"QuickCapture - picked note refused the jot - NoteId={id} Outcome={receipt.Outcome}");
            if (receipt.Outcome == NoteWriteOutcome.NoteMissing)
            {
                HasTarget = false;
                await preferences.UpdateAsync(current => current.RecentTargets.RemoveAll(recent => recent.NoteId == id));
            }

            StatusText = NOTE_GONE;
            return null;
        }

        var title = TargetTitle;
        await preferences.UpdateAsync(current =>
        {
            current.RecentTargets.RemoveAll(recent => recent.NoteId == id);
            current.RecentTargets.Insert(0, new RecentTarget { NoteId = id, Title = title });
        });

        Log.Info($"QuickCapture - added to a picked note - NoteId={id} Outcome={receipt.Outcome} Chars={body.Length}");
        return new LastJot(QuickCaptureTarget.Note, id, receipt.Appended, Card: null, sent);
    }

    private async Task<LastJot?> AddCardAsync(string sent)
    {
        var tab = selectedTab();
        if (tab == null)
        {
            HasTarget = false;
            return null;
        }

        var card = await quickNotes.AddAsync(tab.Id, sent, CancellationToken.None);
        return card == null ? null : new LastJot(QuickCaptureTarget.CurrentNote, tab.Id, card.Text, card, sent);
    }

    private async Task<NoteAppendReceipt> AppendOnceAsync(Guid id, string text)
    {
        try
        {
            return await writer.AppendToNoteAsync(id, text, CancellationToken.None);
        }
        catch (InvalidOperationException exception)
        {
            // The store refuses an append to a note bound to a file; the caller replaces or refuses that target.
            Log.Warn($"QuickCapture - a note refused the append - NoteId={id} Error={exception.GetType().Name}");
            return new NoteAppendReceipt(NoteWriteOutcome.NotAppendable, string.Empty);
        }
    }

    /// <summary>Each non-blank line gets the F5 stamp in front, so a scanned Inbox says when every line was written.</summary>
    private static string Stamp(string text)
    {
        var prefix = DateTimeStamp.Now() + STAMP_SEPARATOR;
        var lines = text.Split(LINE_FEED);
        StringBuilder builder = new(text.Length + (prefix.Length * lines.Length));
        for (var i = 0; i < lines.Length; i++)
        {
            if (i > 0)
            {
                builder.Append(LINE_FEED);
            }

            if (!string.IsNullOrWhiteSpace(lines[i]))
            {
                builder.Append(prefix);
            }

            builder.Append(lines[i]);
        }

        return builder.ToString();
    }

    private void ScheduleDraftSave()
    {
        CancelDraftSave();
        _draftCancellation = new CancellationTokenSource();
        _ = SaveDraftAfterPauseAsync(_draftCancellation.Token);
    }

    private void CancelDraftSave()
    {
        _draftCancellation?.Cancel();
        _draftCancellation?.Dispose();
        _draftCancellation = null;
    }

    private async Task SaveDraftAfterPauseAsync(CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(AppConstants.QUICK_NOTE_DRAFT_DEBOUNCE_MS, cancellationToken);
            await SaveDraftIfDirtyAsync();
        }
        catch (OperationCanceledException)
        {
            // A later keystroke, a send or a hide superseded this save.
        }
        catch (ObjectDisposedException)
        {
            Log.Warn("QuickCapture - draft not saved, the store is closed");
        }
    }

    private void OnAttachmentsChanged(object? sender, NotifyCollectionChangedEventArgs e) => RebuildTiles();

    private void RebuildTiles()
    {
        RecentAttachments.Clear();
        foreach (var item in attachments.Items
                     .OrderByDescending(item => item.CreatedUtc)
                     .Take(AppConstants.QUICK_CAPTURE_RECENT_ATTACHMENTS))
        {
            RecentAttachments.Add(item);
        }

        OnPropertyChanged(nameof(HasRecentAttachments));
        OnPropertyChanged(nameof(ShowRecentAttachments));
    }

    private string DescribeQueue()
    {
        if (!HasTarget)
        {
            return HINT_NO_TARGET;
        }

        switch (Target)
        {
            case QuickCaptureTarget.Inbox:
                return HINT_INBOX;
            case QuickCaptureTarget.Note:
                return HINT_NOTE;
        }

        var count = quickNotes.NoteId != null && quickNotes.NoteId == selectedTab()?.Id ? quickNotes.Items.Count : 0;
        return count switch
        {
            0 => "Enter keeps the jot beside the note. Shift+Enter for a new line.",
            1 => "1 quick note waiting in the panel.",
            _ => string.Create(CultureInfo.InvariantCulture, $"{count} quick notes waiting in the panel.")
        };
    }
}
