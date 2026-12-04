using System.Collections.ObjectModel;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using NotPad.Converters;
using NotPad.Core;
using NotPad.Core.Models;
using NotPad.Core.Recording;
using NotPad.Core.Services;
using NotPad.Core.Storage;
using NotPad.Services;

namespace NotPad.ViewModels;

/// <summary>The attachments grid and every way something gets into it.</summary>
/// <remarks>
/// <para>
/// <b>Screenshot and record are two keystrokes and land straight on the current note.</b> There
/// is no save dialog, no folder picker and no naming prompt in either path, because the product
/// exists to make capturing evidence of a bug faster than not bothering. Naming happens
/// afterwards, from the context menu, if the user cares.
/// </para>
/// <para>
/// <b>Nothing large crosses a thread while recording.</b> A 250 ms timer reads seven counters out
/// of the live session and formats them. Frames go from the capture thread to the encoder thread
/// to the file and are never seen here.
/// </para>
/// <para>
/// <b>The session is stopped exactly once.</b> <c>StopAsync</c> is idempotent and returns the
/// same task every time, so a double-click on Stop is harmless, but the field is cleared before
/// the await so the command cannot start a second recording while the first is draining.
/// </para>
/// <para>
/// <b>Every capture remembers which note it was started on.</b> A capture can take up to five
/// seconds of configured delay and a recording can take ten minutes, and the user is free to
/// change tabs throughout. The row is always written against the note the action began on, and the
/// tile is only appended when that is still the note on screen — otherwise the panel shows a
/// phantom tile under a note that does not own it, which vanishes on the next tab switch.
/// </para>
/// </remarks>
internal sealed partial class AttachmentsPanelViewModel : ViewModelBase, IAttachmentCommands, IDisposable
{
    private const int RECORDING_POLL_MS = 250;

    /// <summary>
    /// The session stops itself at the cap; the tick stops it this much later only if it did not,
    /// so a stuck ffmpeg cannot run past the limit the warning promised.
    /// </summary>
    private const int CAP_BACKSTOP_GRACE_MS = 5_000;
    private const string HEALTH_WARNING_MESSAGE =
        "The recording is falling behind; the saved video may be shorter than the timer. The log has details.";
    private const string SCREENSHOT_NAME_PREFIX = "Screenshot";
    private const string RECORDING_NAME_PREFIX = "Recording";
    private const string SORT_NEWEST = "Newest first";
    private const string SORT_OLDEST = "Oldest first";
    private const string SORT_NAME = "Name";
    private const string SORT_KIND = "Kind";
    private const string SORT_SIZE = "Size";
    private const int DAYS_SHOWN_BY_NAME = 6;
    private const string PASTED_NAME_PREFIX = "Pasted";

    /// <summary>Names an image pasted into a note this panel does not show, whose tiles it cannot number from.</summary>
    private const string PASTED_TIME_FORMAT = "yyyy-MM-dd HHmmss";

    /// <summary>Filename timestamp. Not the display format: a colon is illegal in a file name.</summary>

    /// <summary>What a capture says when there is nothing for it to attach to.</summary>
    /// <remarks>
    /// This used to be a silent <c>return</c>, which is fine for a menu item that is disabled
    /// anyway and useless for a system-wide chord pressed from another application: a shortcut that
    /// does nothing is indistinguishable from a broken one. No failure may be a silent no-op, and this
    /// was the one place a background press could hit one.
    /// </remarks>
    private const string NO_NOTE_OPEN_MESSAGE = "There is no note open to attach a capture to. Open or create one first.";

    /// <summary>Dropped-frame share above which the user is told to lower the quality setting.</summary>
    /// <remarks>
    /// A product decision rather than a tuning detail: <c>RecordingStats.DroppedFraction</c> exists
    /// solely to be compared against it, and its sibling threshold on the same screen,
    /// <c>RecordingFormat.SOFT_WARNING_SECONDS</c>, is a named constant.
    /// </remarks>
    private const double DROP_WARNING_FRACTION = 0.25d;

    private readonly IAttachmentService _attachments;
    private readonly ICaptureService _capture;
    private readonly IThumbnailService _thumbnails;
    private readonly IClipboardService _clipboard;
    private readonly IShellService _shell;
    private readonly IAttachmentFileStore _fileStore;
    private readonly CaptureOptionsViewModel _captureOptions;
    private readonly StatusBarViewModel _statusBar;
    private readonly DispatcherTimer _recordingTimer;
    private readonly List<Attachment> _models = [];

    private CancellationTokenSource? _loadCancellation;
    private int _loadGeneration;
    private IRecordingSession? _session;
    private Task? _startTask;

    /// <summary>Non-null while a stopped recording is being finalized and attached; nothing may start meanwhile.</summary>
    private Task? _stopTask;
    private bool _healthWarningShown;
    private Guid _recordingNoteId;
    private RecordingIndicatorOwner _indicatorOwner;
    private bool _softWarningShown;
    private readonly IAppPaths _paths;
    private readonly Mp4Exporter _mp4Exporter;
    private AttachmentItemViewModel? _selectionAnchor;
    private bool _ffmpegWarningShown;
    private bool _regroupScheduled;
    private bool _dropWarningShown;
    private bool _disposed;

    public AttachmentsPanelViewModel(
        IAttachmentService attachments,
        ICaptureService capture,
        IThumbnailService thumbnails,
        IClipboardService clipboard,
        IShellService shell,
        IAttachmentFileStore fileStore,
        IAppPaths paths,
        Mp4Exporter mp4Exporter,
        CaptureOptionsViewModel captureOptions,
        StatusBarViewModel statusBar,
        IDialogService dialogs,
        ILogSink log)
        : base(dialogs, log)
    {
        _attachments = attachments;
        _capture = capture;
        _thumbnails = thumbnails;
        _clipboard = clipboard;
        _shell = shell;
        _fileStore = fileStore;
        _paths = paths;
        _mp4Exporter = mp4Exporter;
        _captureOptions = captureOptions;
        _statusBar = statusBar;

        _recordingTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(RECORDING_POLL_MS) };
        _recordingTimer.Tick += OnRecordingTick;

        Items.CollectionChanged += (_, _) => ScheduleRegroup();
    }

    /// <summary>How many tiles are selected. Drives the selection bar above the grid.</summary>
    [ObservableProperty]
    public partial int SelectionCount { get; set; }

    public bool HasMultiSelection => SelectionCount > 1;

    partial void OnSelectionCountChanged(int value) => OnPropertyChanged(nameof(HasMultiSelection));

    /// <summary>The tiles in the order the user sees them, group by group.</summary>
    private IEnumerable<AttachmentItemViewModel> DisplayedItems => Groups.SelectMany(group => group.Items);

    public void SelectOnly(AttachmentItemViewModel item)
    {
        foreach (var other in Items)
        {
            other.IsSelected = ReferenceEquals(other, item);
        }

        _selectionAnchor = item;
        RefreshSelectionCount();
    }

    public void ToggleSelection(AttachmentItemViewModel item)
    {
        item.IsSelected = !item.IsSelected;
        _selectionAnchor = item;
        RefreshSelectionCount();
    }

    /// <summary>Selects everything between the anchor and <paramref name="item"/> in display order.</summary>
    public void SelectRangeTo(AttachmentItemViewModel item)
    {
        var anchor = _selectionAnchor ?? item;
        var ordered = DisplayedItems.ToList();
        var from = ordered.IndexOf(anchor);
        var to = ordered.IndexOf(item);
        if (from < 0 || to < 0)
        {
            SelectOnly(item);
            return;
        }

        var low = Math.Min(from, to);
        var high = Math.Max(from, to);
        for (var index = 0; index < ordered.Count; index++)
        {
            ordered[index].IsSelected = index >= low && index <= high;
        }

        RefreshSelectionCount();
    }

    [RelayCommand]
    private void SelectAll()
    {
        foreach (var item in Items)
        {
            item.IsSelected = item.IsMatch;
        }

        RefreshSelectionCount();
    }

    [RelayCommand]
    private void ClearSelection()
    {
        foreach (var item in Items)
        {
            item.IsSelected = false;
        }

        _selectionAnchor = null;
        RefreshSelectionCount();
    }

    private void RefreshSelectionCount() => SelectionCount = Items.Count(item => item.IsSelected);

    /// <summary>
    /// The tiles a verb on <paramref name="attachmentId"/> should act on: the whole selection when
    /// that tile is part of one, otherwise just the tile.
    /// </summary>
    private List<AttachmentItemViewModel> ResolveTargets(Guid attachmentId)
    {
        var item = FindItem(attachmentId);
        if (item == null)
        {
            return [];
        }

        if (item.IsSelected && SelectionCount > 1)
        {
            return Items.Where(candidate => candidate.IsSelected).ToList();
        }

        return [item];
    }

    [RelayCommand]
    private Task DeleteSelectedAsync() => DeleteManyAsync(Items.Where(item => item.IsSelected).ToList());

    [RelayCommand]
    private Task CopySelectedAsync() => ExecuteGuardedAsync(
        () => CopyToClipboardAsync(_models.Where(model => Items.Any(item => item.IsSelected && item.Id == model.Id)).ToList()),
        nameof(CopySelectedAsync));

    /// <summary>One confirmation, then every row and file, then one board refresh.</summary>
    private Task DeleteManyAsync(IReadOnlyList<AttachmentItemViewModel> targets) => ExecuteGuardedAsync(
        async () =>
        {
            if (targets.Count == 0)
            {
                return;
            }

            var message = targets.Count == 1
                ? $"Delete \"{targets[0].DisplayName}\"? This cannot be undone."
                : string.Create(CultureInfo.InvariantCulture, $"Delete {targets.Count} attachments? This cannot be undone.");

            var confirmed = await Dialogs.ConfirmAsync(
                targets.Count == 1 ? "Delete attachment" : "Delete attachments",
                message,
                DialogButtons.DELETE,
                DialogButtons.CANCEL,
                destructive: true);

            if (!confirmed)
            {
                return;
            }

            var noteId = NoteId;
            var host = Host;

            foreach (var item in targets)
            {
                await _attachments.DeleteAsync(item.Id, CancellationToken.None);
                _thumbnails.Invalidate(item.Id);

                Items.Remove(item);
                _models.RemoveAll(model => model.Id == item.Id);

                if (host != null)
                {
                    // The viewer holds its own copy of the list, so without this it goes on counting
                    // the deleted attachment in its "N of M" readout and keeps rendering it from a
                    // bitmap that no longer has a file behind it.
                    await host.NotifyAttachmentRemovedAsync(item.Id);
                }
            }

            OnPropertyChanged(nameof(HasItems));
            RefreshSelectionCount();

            if (noteId.HasValue)
            {
                await NotifyBoardAsync(noteId.Value);
            }
        },
        nameof(DeleteManyAsync));

    /// <summary>Fires after a rename so the editor can rewrite <c>[old name]</c> links.</summary>
    public event EventHandler<AttachmentRenamedEventArgs>? AttachmentRenamed;

    /// <summary>Tiles arranged for display: sorted, then cut into labelled groups.</summary>
    public ObservableCollection<AttachmentGroupViewModel> Groups { get; } = [];

    public IReadOnlyList<string> SortModes { get; } =
    [
        SORT_NEWEST, SORT_OLDEST, SORT_NAME, SORT_KIND, SORT_SIZE
    ];

    [ObservableProperty]
    public partial string SortMode { get; set; } = SORT_NEWEST;

    partial void OnSortModeChanged(string value) => ScheduleRegroup();

    /// <summary>Coalesces a burst of adds into one regroup, so a 2000-row load builds the UI once.</summary>
    private void ScheduleRegroup()
    {
        if (_regroupScheduled)
        {
            return;
        }

        _regroupScheduled = true;
        Dispatcher.UIThread.Post(
            () =>
            {
                _regroupScheduled = false;
                Regroup();
            },
            DispatcherPriority.Background);
    }

    private void Regroup()
    {
        var now = DateTime.Now;
        IEnumerable<AttachmentItemViewModel> ordered = SortMode switch
        {
            SORT_OLDEST => Items.OrderBy(item => item.CreatedUtc),
            SORT_NAME => Items.OrderBy(item => item.DisplayName, StringComparer.CurrentCultureIgnoreCase),
            SORT_KIND => Items.OrderBy(item => item.Kind).ThenByDescending(item => item.CreatedUtc),
            SORT_SIZE => Items.OrderByDescending(item => item.ByteSize),
            _ => Items.OrderByDescending(item => item.CreatedUtc)
        };

        Groups.Clear();
        AttachmentGroupViewModel? current = null;
        foreach (var item in ordered)
        {
            var (title, hasHeader) = GroupOf(item, now);
            if (current == null || !string.Equals(current.Title, title, StringComparison.Ordinal))
            {
                current = new AttachmentGroupViewModel(title, hasHeader);
                Groups.Add(current);
            }

            current.Items.Add(item);
        }

        foreach (var group in Groups)
        {
            group.RefreshVisibility();
        }
    }

    private (string Title, bool HasHeader) GroupOf(AttachmentItemViewModel item, DateTime now) => SortMode switch
    {
        SORT_NEWEST or SORT_OLDEST => (TimeGroupTitle(item.CreatedUtc.ToLocalTime(), now), true),
        SORT_KIND => (item.Kind switch
        {
            AttachmentKind.Recording => "Recordings",
            AttachmentKind.File => "Files",
            _ => "Images"
        }, true),
        _ => (string.Empty, false)
    };

    /// <summary>Today is cut by the hour, the rest of the week by day, older by date.</summary>
    private static string TimeGroupTitle(DateTime created, DateTime now)
    {
        if (created.Date == now.Date)
        {
            return string.Create(CultureInfo.InvariantCulture, $"Today {created.Hour:00}:00 - {created.Hour + 1:00}:00");
        }

        if (created.Date == now.Date.AddDays(-1))
        {
            return "Yesterday";
        }

        if (created.Date > now.Date.AddDays(-DAYS_SHOWN_BY_NAME))
        {
            return created.ToString("dddd", CultureInfo.CurrentCulture);
        }

        return created.ToString("d MMM yyyy", CultureInfo.CurrentCulture);
    }

    /// <summary>Set by the shell once it exists. Null only during construction.</summary>
    public IShellHost? Host { get; set; }

    /// <summary>Narrows the tiles to names, or kind badges, containing this text.</summary>
    [ObservableProperty]
    public partial string FilterText { get; set; } = string.Empty;

    partial void OnFilterTextChanged(string value)
    {
        foreach (var item in Items)
        {
            item.IsMatch = MatchesFilter(item);
        }

        foreach (var group in Groups)
        {
            group.RefreshVisibility();
        }
    }

    private bool MatchesFilter(AttachmentItemViewModel item) =>
        string.IsNullOrWhiteSpace(FilterText)
        || item.DisplayName.Contains(FilterText.Trim(), StringComparison.OrdinalIgnoreCase)
        || item.KindBadge.Contains(FilterText.Trim(), StringComparison.OrdinalIgnoreCase);

    public ObservableCollection<AttachmentItemViewModel> Items { get; } = [];

    public CaptureOptionsViewModel CaptureOptions => _captureOptions;

    [ObservableProperty]
    public partial Guid? NoteId { get; set; }

    [ObservableProperty]
    public partial bool IsRecording { get; set; }

    [ObservableProperty]
    public partial string RecordingElapsedText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string RecordingSizeText { get; set; } = string.Empty;

    public bool HasItems => Items.Count > 0;

    /// <summary>False when there is no note selected, which is only true before the first load.</summary>
    public bool CanAttach => NoteId.HasValue;

    /// <summary>False when this session has no clipboard at all, which disables Paste Image.</summary>
    /// <remarks>
    /// Without this the button stayed enabled, the paste returned null and the user was told
    /// "There is no image on the clipboard" — a confident, false explanation of a different
    /// problem. The clipboard's availability cannot change during a run, so it is read per query
    /// rather than watched.
    /// </remarks>
    public bool CanPasteImage => CanAttach && _clipboard.IsAvailable;

    /// <summary>True when capture is possible as well as a note being selected.</summary>
    public bool CanCapture => CanAttach && _captureOptions.IsSupported;

    /// <summary>True while a recording is running against, or starting on, that note.</summary>
    /// <remarks>
    /// The shell refuses to delete such a note. Deleting it used to be permitted, and the stop
    /// then hit a foreign-key violation whose cleanup deleted the recording — the user lost ten
    /// minutes of capture to a generic "something went wrong" dialog. The start window counts as
    /// well, because a configured delay means the session does not exist yet.
    /// </remarks>
    public bool IsRecordingNote(Guid noteId) =>
        (_session != null || _startTask != null || _stopTask != null) && _recordingNoteId == noteId;

    /// <summary>Replaces the panel contents with one note's attachments.</summary>
    /// <remarks>
    /// <para>
    /// <b>Every load is generation-stamped and cancels the one before it.</b> The shell invokes
    /// this fire-and-forget on every tab change, so two loads can be in flight and can complete in
    /// either order: the slower one used to append its rows underneath the faster one's, leaving
    /// the panel showing two notes' tiles at once while <see cref="NoteId"/> named only one of
    /// them. Pressing Delete on a visible tile then deleted an attachment of a note the user was
    /// not looking at, and the confirmation quoted the right name, so nothing warned them.
    /// </para>
    /// </remarks>
    public async Task LoadAsync(Guid? noteId, CancellationToken cancellationToken = default)
    {
        var generation = ++_loadGeneration;

        var previous = _loadCancellation;
        _loadCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var loadToken = _loadCancellation.Token;

        if (previous != null)
        {
            await previous.CancelAsync();
            previous.Dispose();
        }

        NoteId = noteId;
        Items.Clear();
        _models.Clear();
        _selectionAnchor = null;
        RefreshSelectionCount();
        OnPropertyChanged(nameof(HasItems));

        if (noteId == null)
        {
            return;
        }

        var attachments = await _attachments.ListAsync(noteId.Value, loadToken);

        if (generation != _loadGeneration || NoteId != noteId)
        {
            return;
        }

        foreach (var attachment in attachments)
        {
            AddItem(attachment);
        }

        OnPropertyChanged(nameof(HasItems));
        await LoadThumbnailsAsync(generation, loadToken);
    }

    /// <summary>
    /// Re-reads the current note's attachments and rebuilds the panel only when the set actually
    /// changed on disk — for example another copy of the app added or removed one. Left untouched while the
    /// user has a multi-selection or a recording in flight, so an external change never disrupts them.
    /// </summary>
    public async Task RefreshIfExternallyChangedAsync(CancellationToken cancellationToken = default)
    {
        if (NoteId is not { } noteId || HasMultiSelection || IsRecording)
        {
            return;
        }

        var current = await _attachments.ListAsync(noteId, cancellationToken);
        if (NoteId != noteId)
        {
            return;   // the active note changed under us while the query ran
        }

        var currentIds = current.Select(attachment => attachment.Id).ToHashSet();
        var shownIds = _models.Select(attachment => attachment.Id).ToHashSet();
        if (currentIds.SetEquals(shownIds))
        {
            return;   // same attachments; nothing to rebuild
        }

        await LoadAsync(noteId, cancellationToken);
    }

    /// <summary>Imports one file onto a note and returns it, for the startup-argument path.</summary>
    /// <remarks>
    /// <para>
    /// Separate from <c>ImportFilesAsync</c> because that one owns a picker, a loop and its own
    /// error reporting, none of which apply to a single file the operating system handed over. The
    /// shell needs the resulting attachment so it can open the viewer on it, which is what the
    /// file association promises and what reading the file as text never did.
    /// </para>
    /// <para>
    /// Failures are thrown rather than shown here: the caller knows this arrived as a command-line
    /// argument and can say so.
    /// </para>
    /// </remarks>
    public async Task<Attachment?> ImportStartupFileAsync(
        Guid noteId, string path, CancellationToken cancellationToken = default)
    {
        var attachment = await _attachments.ImportFileAsync(noteId, path, cancellationToken);
        await AppendAndPreviewAsync(attachment, noteId);
        return attachment;
    }

    /// <summary>Stops a running recording and keeps whatever it captured. Used on shutdown.</summary>
    /// <remarks>
    /// A start that is still inside its configured delay is waited out first. Without that, a
    /// recording begun moments before the window closed would assign its session after shutdown
    /// had already looked at the field, leaving a live capture thread and a <c>.part</c> file
    /// behind a process that is exiting.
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

    public Task OpenAttachmentAsync(Guid attachmentId) => ExecuteGuardedAsync(
        async () =>
        {
            var host = Host;
            if (host == null || _models.Count == 0)
            {
                return;
            }

            var item = FindItem(attachmentId);
            if (item != null && item.IsFileMissing)
            {
                await Dialogs.ShowErrorAsync(
                    "Attachment missing",
                    $"The file for \"{item.DisplayName}\" is no longer on disk. The entry has been kept so you can decide whether to delete it.");
                return;
            }

            // A generic file has nothing the viewer can draw; the operating system owns it.
            if (item is { IsFile: true })
            {
                await OpenAttachmentExternallyAsync(attachmentId);
                return;
            }

            await host.OpenViewerAsync(_models, attachmentId);
        },
        nameof(OpenAttachmentAsync));

    /// <summary>
    /// The viewer wrote new bytes for an attachment. The model instance is shared, so its fields are
    /// already current; the tile just has to say so and fetch a fresh thumbnail.
    /// </summary>
    public async Task RefreshItemAsync(Attachment updated)
    {
        var model = _models.FirstOrDefault(candidate => candidate.Id == updated.Id);
        if (model != null && !ReferenceEquals(model, updated))
        {
            model.FileName = updated.FileName;
            model.ContentType = updated.ContentType;
            model.ByteSize = updated.ByteSize;
            model.Width = updated.Width;
            model.Height = updated.Height;
            model.LinkedPath = updated.LinkedPath;
        }

        _thumbnails.Invalidate(updated.Id);

        var item = FindItem(updated.Id);
        if (item == null)
        {
            return;
        }

        item.NotifyFileChanged();
        item.Thumbnail = await _thumbnails.GetThumbnailAsync(model ?? updated, CancellationToken.None);
    }

    public Task RenameAttachmentAsync(Guid attachmentId) => ExecuteGuardedAsync(
        async () =>
        {
            var item = FindItem(attachmentId);
            if (item == null)
            {
                return;
            }

            var name = await Dialogs.PromptTextAsync("Rename attachment", "Name", item.DisplayName);
            if (string.IsNullOrWhiteSpace(name) || string.Equals(name, item.DisplayName, StringComparison.Ordinal))
            {
                return;
            }

            var previousName = item.DisplayName;
            await _attachments.RenameAsync(attachmentId, name, CancellationToken.None);
            item.ApplyRename(name);

            if (NoteId is { } renamedNoteId)
            {
                AttachmentRenamed?.Invoke(this, new AttachmentRenamedEventArgs(renamedNoteId, previousName, name));
            }
        },
        nameof(RenameAttachmentAsync));

    public Task DeleteAttachmentAsync(Guid attachmentId) => DeleteManyAsync(ResolveTargets(attachmentId));

    /// <summary>Opens the viewer on an image with the arrow tool already in hand.</summary>
    public Task MarkUpAttachmentAsync(Guid attachmentId) => ExecuteGuardedAsync(
        async () =>
        {
            var item = FindItem(attachmentId);
            var host = Host;
            if (item == null || host == null || !item.CanMarkUp)
            {
                return;
            }

            await host.OpenViewerAsync(_models, attachmentId, startAnnotating: true);
        },
        nameof(MarkUpAttachmentAsync));

    /// <summary>
    /// Opens an attachment referenced by an editor link, at a moment when the link carries one.
    /// A recording seeks its in-app player; a video opens in the user's player at that moment via
    /// a keyframe-copied clip; an image opens in the viewer; anything else opens externally.
    /// </summary>
    public Task OpenLinkedAttachmentAsync(Guid attachmentId, long? positionMs) => ExecuteGuardedAsync(
        async () =>
        {
            var item = FindItem(attachmentId);
            var model = FindModel(attachmentId);
            var host = Host;
            if (item == null || model == null)
            {
                return;
            }

            if (item.IsFileMissing)
            {
                ReportCaptureOutcome($"The file for \"{item.DisplayName}\" is no longer on disk.");
                return;
            }

            if (item.IsRecording && host != null)
            {
                await host.OpenViewerAsync(_models, attachmentId, startPositionMs: positionMs);
                return;
            }

            if (item.IsVideo)
            {
                await OpenVideoAtAsync(model, positionMs);
                return;
            }

            if (item.IsFile)
            {
                await OpenAttachmentExternallyAsync(attachmentId);
                return;
            }

            if (host != null)
            {
                await host.OpenViewerAsync(_models, attachmentId);
            }
        },
        nameof(OpenLinkedAttachmentAsync));

    /// <summary>Opens a video at a moment: a keyframe clip from that point, or the whole file when there is no moment.</summary>
    private async Task OpenVideoAtAsync(Attachment model, long? positionMs)
    {
        var sourcePath = AttachmentLocator.GetPath(_fileStore, model);
        var target = sourcePath;

        if (positionMs is { } ms and > 0)
        {
            var moment = DurationConverter.Format(ms);
            _statusBar.ShowStickyMessage($"Preparing video at {moment}…");
            var ffmpeg = await Task.Run(Mp4Exporter.FindFfmpeg);
            var jump = await VideoJump.BuildAsync(ffmpeg, sourcePath, ms, _paths.TempDirectory, Log, CancellationToken.None);
            if (jump.ClipPath != null)
            {
                target = jump.ClipPath;
                _statusBar.ShowTransientMessage($"Opened at {moment}.");
            }
            else
            {
                Log.Warn($"AttachmentsPanel - Video jump fell back to the start. Failure={jump.Failure} Detail={jump.Detail}");
                ReportCaptureOutcome(jump.Failure switch
                {
                    VideoJumpFailure.NoFfmpeg => "The video opened at the start; jumping to a moment needs ffmpeg.",
                    VideoJumpFailure.TimedOut => "The video opened at the start; preparing the jump took too long.",
                    _ => "The video opened at the start; the jump could not be prepared (details in the log)."
                });
            }
        }

        if (!_shell.TryOpenExternally(target, out var refusalReason))
        {
            ReportCaptureOutcome(refusalReason ?? "That video could not be opened.");
        }
    }

    public Task OpenAttachmentExternallyAsync(Guid attachmentId) => ExecuteGuardedAsync(
        () =>
        {
            var model = FindModel(attachmentId);
            if (model == null)
            {
                return Task.CompletedTask;
            }

            if (!_shell.TryOpenExternally(AttachmentLocator.GetPath(_fileStore, model), out var refusalReason))
            {
                _statusBar.ShowTransientMessage(refusalReason ?? "That file could not be opened.");
            }

            return Task.CompletedTask;
        },
        nameof(OpenAttachmentExternallyAsync));

    public Task CopyAttachmentAsync(Guid attachmentId) => ExecuteGuardedAsync(
        async () =>
        {
            var ids = ResolveTargets(attachmentId).Select(item => item.Id).ToHashSet();
            var models = _models.Where(model => ids.Contains(model.Id)).ToList();
            if (models.Count > 0)
            {
                await CopyToClipboardAsync(models);
            }
        },
        nameof(CopyAttachmentAsync));

    /// <summary>The display names a drag from <paramref name="attachmentId"/> should carry.</summary>
    public IReadOnlyList<string> ResolveDragNames(Guid attachmentId) =>
        ResolveTargets(attachmentId).Select(item => item.DisplayName).ToList();

    /// <summary>Puts every attachment on the note on the clipboard as files, in one go.</summary>
    [RelayCommand]
    private Task CopyAllAttachmentsAsync() => ExecuteGuardedAsync(
        () => CopyToClipboardAsync(_models.ToList()),
        nameof(CopyAllAttachmentsAsync));

    /// <summary>
    /// Stages the files under their display names in <c>tmp/clipboard/</c>, then hands the staged
    /// copies to the clipboard.
    /// </summary>
    /// <remarks>
    /// The stored names are GUIDs. Pasting those into a folder would give the user thirty-two hex
    /// characters per file, so the copy is of a renamed duplicate. <c>tmp/</c> is emptied on every
    /// start, which is what stops the duplicates accumulating.
    /// </remarks>
    private async Task CopyToClipboardAsync(IReadOnlyList<Attachment> models)
    {
        if (models.Count == 0)
        {
            _statusBar.ShowTransientMessage("There is nothing to copy.");
            return;
        }

        if (!_clipboard.IsAvailable)
        {
            _statusBar.ShowTransientMessage("This session has no clipboard, so nothing can be copied.");
            return;
        }

        var stagingDirectory = Path.Combine(_paths.TempDirectory, AppConstants.CLIPBOARD_STAGING_DIRECTORY_NAME);
        var staged = await Task.Run(() => StageCopies(models, stagingDirectory));

        if (staged.Count == 0)
        {
            _statusBar.ShowTransientMessage("None of those files are on disk any more.");
            return;
        }

        var copied = await _clipboard.SetFilesAsync(staged);
        _statusBar.ShowTransientMessage(copied
            ? string.Create(CultureInfo.InvariantCulture, $"Copied {staged.Count} file(s) to the clipboard. Paste them into any folder.")
            : "The clipboard refused the files.");
    }

    /// <summary>
    /// Names for the clipboard without duplicating bytes: a linked attachment goes on as its own
    /// original path, and a stored one gets a hard link under its display name, which is the
    /// same file with a second name and costs nothing. A copy is the last resort for a filesystem
    /// that cannot link. The staging folder is emptied first, so it never holds more than the
    /// most recent copy.
    /// </summary>
    private List<string> StageCopies(IReadOnlyList<Attachment> models, string stagingDirectory)
    {
        Directory.CreateDirectory(stagingDirectory);
        ClearStaging(stagingDirectory);

        List<string> staged = [];
        HashSet<string> taken = new(StringComparer.OrdinalIgnoreCase);

        foreach (var model in models)
        {
            var source = AttachmentLocator.GetPath(_fileStore, model);
            if (!File.Exists(source))
            {
                Log.Warn($"AttachmentsPanel - Copy skipped a missing file. AttachmentId={model.Id}");
                continue;
            }

            if (model.LinkedPath != null)
            {
                // Already has its real name where it lives; nothing to stage.
                staged.Add(source);
                continue;
            }

            var extension = Path.GetExtension(model.FileName);
            var safeName = FileNameSanitizer.ToSafeFileName(model.DisplayName, extension);
            var candidate = safeName;
            var suffix = 1;
            while (!taken.Add(candidate))
            {
                suffix++;
                candidate = Path.GetFileNameWithoutExtension(safeName) + " (" + suffix.ToString(CultureInfo.InvariantCulture) + ")" + extension;
            }

            var target = Path.Combine(stagingDirectory, candidate);
            if (!HardLink.TryCreate(source, target))
            {
                File.Copy(source, target, overwrite: true);
            }

            staged.Add(target);
        }

        return staged;
    }

    private void ClearStaging(string stagingDirectory)
    {
        foreach (var stale in Directory.EnumerateFiles(stagingDirectory))
        {
            try
            {
                File.Delete(stale);
            }
            catch (IOException)
            {
                // Still held by whatever pasted it last; the next start sweeps tmp/ anyway.
            }
            catch (UnauthorizedAccessException)
            {
                // Same.
            }
        }
    }

    /// <summary>Moves a tile to the first slot, so a hovered link's attachment is in view.</summary>
    public void BringToFront(AttachmentItemViewModel item)
    {
        var index = Items.IndexOf(item);
        if (index > 0)
        {
            Items.Move(index, 0);
        }
    }

    public void ReportDragFailure(Guid attachmentId, Exception exception) =>
        Log.Error($"AttachmentsPanel - Dragging an attachment into the editor failed. AttachmentId={attachmentId}", exception);

    public Task RevealAttachmentAsync(Guid attachmentId) => ExecuteGuardedAsync(
        () =>
        {
            var model = FindModel(attachmentId);
            if (model == null)
            {
                return Task.CompletedTask;
            }

            if (!_shell.TryRevealInFileManager(AttachmentLocator.GetPath(_fileStore, model)))
            {
                _statusBar.ShowTransientMessage("The file manager could not be opened.");
            }

            return Task.CompletedTask;
        },
        nameof(RevealAttachmentAsync));

    /// <summary>Raises the capture-related enablement flags after the platform has been asked.</summary>
    public void RefreshCaptureSupport() => OnPropertyChanged(nameof(CanCapture));

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _recordingTimer.Stop();
        _recordingTimer.Tick -= OnRecordingTick;

        _loadCancellation?.Dispose();
        _loadCancellation = null;

        // A session still here means shutdown could not stop it. Detaching the handler is what
        // stops a worker failure from posting onto a status bar the shell has already disposed.
        var session = _session;
        _session = null;

        if (session != null)
        {
            session.Failed -= OnSessionFailed;
            Log.Warn($"AttachmentsPanel - Disposed with a recording still running. NoteId={_recordingNoteId}");
        }
    }

    partial void OnNoteIdChanged(Guid? value)
    {
        OnPropertyChanged(nameof(CanAttach));
        OnPropertyChanged(nameof(CanPasteImage));
        OnPropertyChanged(nameof(CanCapture));
    }

    [RelayCommand]
    private Task TakeScreenshotAsync() => ExecuteGuardedAsync(
        async () =>
        {
            await EnsureCaptureNoteAsync();
            if (!TryBeginCapture(out var noteId, out var host) || !EnsureCaptureSupported())
            {
                return;
            }

            await host.FlushPendingEditsAsync(CancellationToken.None);
            await host.PrepareForCaptureAsync(_captureOptions.HideMainWindow);

            var selection = await host.SelectCaptureRegionAsync();
            if (selection.Cancelled)
            {
                host.FinishCapture();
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
                // The window has to come back even when the capture threw, or the user is left
                // staring at their desktop wondering where the application went.
                host.FinishCapture();
            }

            var attachment = await _attachments.AddImageAsync(
                noteId,
                BuildSequentialName(SCREENSHOT_NAME_PREFIX),
                shot.PngBytes,
                CancellationToken.None);

            await AppendAndPreviewAsync(attachment, noteId);
            await MaybeAutoCopyCaptureAsync(isImage: true, shot.PngBytes, filePath: null);

            // The capture is the whole job; nothing opens. Marking up is a click on the tile,
            // whenever, if ever.
            ReportCaptureOutcome($"Screenshot attached ({shot.Width}x{shot.Height}). Click the pencil on it to mark it up.");
        },
        nameof(TakeScreenshotAsync));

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
    /// <remarks>
    /// The pill used to call the toggle. A second click while the first stop was still saving
    /// found no live session and started a new recording the user never asked for.
    /// </remarks>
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

    /// <summary>Puts the right recording on the floating pill, or takes the pill away.</summary>
    /// <remarks>
    /// <para>
    /// One place decides whether the pill is on screen, so a stop never removes a pill that
    /// another recording still needs.
    /// </para>
    /// </remarks>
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

    [RelayCommand]
    private Task ImportFilesAsync() => ExecuteGuardedAsync(
        async () =>
        {
            var noteId = NoteId;
            if (noteId == null)
            {
                return;
            }

            var paths = await Dialogs.OpenFilesAsync(
                "Import files",
                allowMultiple: true,
                FilePickerFilters.AttachmentFiles);

            await ImportPathsAsync(noteId.Value, paths);
        },
        nameof(ImportFilesAsync));

    /// <summary>Links files dropped onto the panel from a file manager, in place.</summary>
    public Task ImportDroppedPathsAsync(IReadOnlyList<string> paths) => LinkDroppedPathsAsync(paths);

    /// <summary>
    /// Links files dragged onto the editor in place and returns their display names, so the
    /// editor can write a <c>[name]</c> for each. Nothing is copied: a drag is a link, a paste is
    /// a copy.
    /// </summary>
    public async Task<IReadOnlyList<string>> LinkDroppedPathsAsync(IReadOnlyList<string> paths)
    {
        List<string> names = [];

        await ExecuteGuardedAsync(
            async () =>
            {
                var noteId = NoteId;
                if (noteId == null)
                {
                    _statusBar.ShowStickyMessage("There is no note open to attach files to. Open or create one first.");
                    return;
                }

                foreach (var path in paths)
                {
                    try
                    {
                        var attachment = await _attachments.LinkFileAsync(noteId.Value, path, CancellationToken.None);
                        await AppendAndPreviewAsync(attachment, noteId.Value);
                        names.Add(attachment.DisplayName);
                    }
                    catch (Exception exception) when (exception
                        is InvalidOperationException or IOException or UnauthorizedAccessException
                        or ArgumentException or NotSupportedException)
                    {
                        Log.Error($"AttachmentsPanel - Link rejected. File={Path.GetFileName(path)}", exception);
                        await Dialogs.ShowErrorAsync("Link failed", $"{Path.GetFileName(path)} was not linked. {Describe(exception)}");
                    }
                }

                if (names.Count > 0)
                {
                    _statusBar.ShowTransientMessage(
                        string.Create(CultureInfo.InvariantCulture, $"Linked {names.Count} file(s) in place."));
                }
            },
            nameof(LinkDroppedPathsAsync));

        return names;
    }

    /// <summary>The one import loop behind the picker, the clipboard and a drop.</summary>
    private async Task ImportPathsAsync(Guid noteId, IReadOnlyList<string> paths)
    {
        if (paths.Count == 0)
        {
            return;
        }

        var imported = 0;
        foreach (var path in paths)
        {
            try
            {
                var attachment = await _attachments.ImportFileAsync(noteId, path, CancellationToken.None);
                await AppendAndPreviewAsync(attachment, noteId);
                imported++;
            }
            catch (Exception exception) when (exception
                is InvalidOperationException or IOException or UnauthorizedAccessException
                or ArgumentException or OverflowException or NotSupportedException)
            {
                // One bad file must not abandon the rest of a multi-select import, so each is
                // reported on its own and the loop continues. The filter is wider than the
                // obvious three because a crafted header can reach arithmetic the parsers do
                // not expect, and one such file used to abandon every remaining selection.
                Log.Error($"AttachmentsPanel - Import rejected. File={Path.GetFileName(path)}", exception);
                await Dialogs.ShowErrorAsync("Import failed", $"{Path.GetFileName(path)} was not imported. {Describe(exception)}");
            }
        }

        if (imported > 0)
        {
            _statusBar.ShowTransientMessage(
                string.Create(CultureInfo.InvariantCulture, $"Imported {imported} file(s)."));
        }
    }

    [RelayCommand]
    private Task PasteImageAsync() => ExecuteGuardedAsync(
        async () => await PasteAttachmentsFromClipboardAsync(),
        nameof(PasteImageAsync));

    /// <summary>
    /// Turns whatever is on the clipboard into attachment(s) on the current note and returns their display
    /// names, so a caller (the editor, quick capture) can insert <c>[name]</c> links. Files are linked in
    /// place; an image becomes a "Pasted" attachment. Shared by the Paste Image command and the editors.
    /// Returns an empty list when there is nothing to paste (a normal, non-error outcome).
    /// </summary>
    public Task<IReadOnlyList<string>> PasteAttachmentsFromClipboardAsync() =>
        NoteId is { } id ? PasteAttachmentsFromClipboardAsync(id) : Task.FromResult<IReadOnlyList<string>>([]);

    /// <summary>As <see cref="PasteAttachmentsFromClipboardAsync()"/>, into <paramref name="noteId"/>, which may be another note.</summary>
    /// <remarks>
    /// The quick-note box pastes into whichever note the jot goes to. When that is not the note this panel shows, the
    /// tiles are left alone (they belong to another note), and an image is named with the time rather than a number
    /// worked out from this panel's tiles.
    /// </remarks>
    public async Task<IReadOnlyList<string>> PasteAttachmentsFromClipboardAsync(Guid noteId)
    {
        if (noteId != NoteId)
        {
            return await PasteIntoOtherNoteAsync(noteId);
        }

        if (!_clipboard.IsAvailable)
        {
            _statusBar.ShowTransientMessage("This session has no clipboard, so there is nothing to paste.");
            return [];
        }

        // Files first: a file manager copy carries both a file list and, for an image, a bitmap
        // preview, and the user meant the file. Pasted files are linked in place, like dragged ones.
        var files = await _clipboard.TryGetFilePathsAsync();
        if (files.Count > 0)
        {
            return await LinkDroppedPathsAsync(files);
        }

        var png = await _clipboard.TryGetImagePngAsync();
        if (png == null)
        {
            // Not an error. Pressing paste with nothing to paste is a normal thing to do.
            _statusBar.ShowTransientMessage("There is no image or file on the clipboard.");
            return [];
        }

        var attachment = await _attachments.AddImageAsync(
            noteId,
            BuildSequentialName(PASTED_NAME_PREFIX),
            png,
            CancellationToken.None);

        await AppendAndPreviewAsync(attachment, noteId);
        _statusBar.ShowTransientMessage("Image pasted from the clipboard.");
        return [attachment.DisplayName];
    }

    /// <summary>
    /// Gives <paramref name="noteId"/> its own copy of each of this panel's attachments named in <paramref name="displayNames"/>,
    /// so <c>[name]</c> links dropped into a jot for another note open there too. Returns the names to link.
    /// </summary>
    /// <remarks>
    /// Links resolve against the note they are in. The quick-note box can send a jot to the Inbox or a picked note while
    /// the dragged tiles belong to the open note, so without a copy the links would point at nothing. A linked
    /// attachment stays linked to the same file; a stored one is imported, so deleting the original keeps the copy.
    /// </remarks>
    public async Task<IReadOnlyList<string>> CopyToNoteAsync(Guid noteId, IReadOnlyList<string> displayNames)
    {
        if (noteId == NoteId)
        {
            return displayNames;
        }

        List<string> names = [];
        foreach (var displayName in displayNames)
        {
            var model = _models.FirstOrDefault(candidate => string.Equals(candidate.DisplayName, displayName, StringComparison.OrdinalIgnoreCase));
            if (model == null)
            {
                names.Add(displayName);
                continue;
            }

            try
            {
                var copy = model.LinkedPath is { } linkedPath
                    ? await _attachments.LinkFileAsync(noteId, linkedPath, CancellationToken.None)
                    : await _attachments.ImportFileAsync(noteId, AttachmentLocator.GetPath(_fileStore, model), CancellationToken.None);

                if (!string.Equals(copy.DisplayName, model.DisplayName, StringComparison.Ordinal))
                {
                    await _attachments.RenameAsync(copy.Id, model.DisplayName, CancellationToken.None);
                }

                Log.Info($"AttachmentsPanel - copied to note - AttachmentId={model.Id} CopyId={copy.Id} NoteId={noteId}");
                names.Add(model.DisplayName);
            }
            catch (Exception exception) when (exception
                is InvalidOperationException or IOException or UnauthorizedAccessException
                or ArgumentException or NotSupportedException)
            {
                // No dialog: this runs from the quick-note box, often with the shell out of sight.
                Log.Error($"AttachmentsPanel - Copy to note rejected. AttachmentId={model.Id}", exception);
                _statusBar.ShowStickyMessage($"{model.DisplayName} was not added to the note. {Describe(exception)}");
            }
        }

        return names;
    }

    /// <summary>The clipboard into a note this panel is not showing: files linked in place, an image stored, no tiles touched.</summary>
    private async Task<IReadOnlyList<string>> PasteIntoOtherNoteAsync(Guid noteId)
    {
        if (!_clipboard.IsAvailable)
        {
            _statusBar.ShowTransientMessage("This session has no clipboard, so there is nothing to paste.");
            return [];
        }

        var files = await _clipboard.TryGetFilePathsAsync();
        if (files.Count > 0)
        {
            List<string> names = [];
            foreach (var path in files)
            {
                try
                {
                    var linked = await _attachments.LinkFileAsync(noteId, path, CancellationToken.None);
                    names.Add(linked.DisplayName);
                }
                catch (Exception exception) when (exception
                    is InvalidOperationException or IOException or UnauthorizedAccessException
                    or ArgumentException or NotSupportedException)
                {
                    // No dialog: this runs from the quick-note box, often with the shell out of sight.
                    Log.Error($"AttachmentsPanel - Link rejected. File={Path.GetFileName(path)}", exception);
                    _statusBar.ShowStickyMessage($"{Path.GetFileName(path)} was not linked. {Describe(exception)}");
                }
            }

            return names;
        }

        var png = await _clipboard.TryGetImagePngAsync();
        if (png == null)
        {
            _statusBar.ShowTransientMessage("There is no image or file on the clipboard.");
            return [];
        }

        var name = PASTED_NAME_PREFIX + " " + DateTime.Now.ToString(PASTED_TIME_FORMAT, CultureInfo.InvariantCulture);
        var attachment = await _attachments.AddImageAsync(noteId, name, png, CancellationToken.None);
        Log.Info($"AttachmentsPanel - Image pasted into another note. NoteId={noteId}");
        return [attachment.DisplayName];
    }

    /// <summary>
    /// After a capture completes: the first time, ask once whether captures should auto-copy to the
    /// clipboard and remember the answer; thereafter copy silently when enabled. Never throws into the
    /// capture path — a clipboard failure is logged and ignored.
    /// </summary>
    private async Task MaybeAutoCopyCaptureAsync(bool isImage, ReadOnlyMemory<byte>? png, string? filePath)
    {
        if (!_captureOptions.ClipboardPromptShown)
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

    /// <summary>Starts a recording, refusing to start a second one over a live session.</summary>
    /// <remarks>
    /// <c>AsyncRelayCommand</c> refuses a second press through <c>CanExecute</c>, which the menu
    /// and the key binding both honour — but <c>ExecuteAsync</c> does not consult it, and the
    /// self-stop path in <see cref="OnRecordingTick"/> calls straight into the body. Without the
    /// guard here, overwriting <c>_session</c> would strand a live capture thread, an open staging
    /// handle and its pooled buffers until the process exits, with nothing able to stop them.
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
        finally
        {
            host.FinishCapture();
        }

        RefreshRecordingIndicator();

        _softWarningShown = false;
        _dropWarningShown = false;
        _healthWarningShown = false;
        _session.Failed += OnSessionFailed;

        IsRecording = true;
        _statusBar.IsRecording = true;
        RecordingElapsedText = DurationConverter.Format(0);
        RecordingSizeText = ByteSizeConverter.Format(0);
        UpdateStatusRecordingText();
        _recordingTimer.Start();
    }

    /// <summary>Stops the session and attaches whatever it committed.</summary>
    /// <remarks>
    /// <b>The outcome is read, never inferred.</b> A stop that lost the race with an abort used to
    /// return a plausible frame count for a file that had already been deleted, and the caller went
    /// on to attach it. An empty recording is now discarded by the session itself rather than
    /// committed as a 56-byte header that no player can show, so there is no orphan left behind for
    /// the next startup sweep to explain.
    /// </remarks>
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
        ReportCaptureOutcome(result.Notice == null ? outcome : outcome + " " + result.Notice);

        await AppendAndPreviewAsync(attachment, noteId);
        await MaybeAutoCopyCaptureAsync(isImage: false, png: null, filePath: AttachmentLocator.GetPath(_fileStore, attachment));
        if (!result.FileName.EndsWith(AppConstants.MP4_EXTENSION, StringComparison.OrdinalIgnoreCase))
        {
            await TryExportMp4Async(attachment, noteId, cancellationToken);
        }

        return attachment;
    }

    /// <summary>With no note active, asks the shell for one in the folder being looked at; <see cref="TryBeginCapture"/> still refuses if none came.</summary>
    private Task EnsureCaptureNoteAsync() =>
        NoteId == null && Host is { } host ? host.OpenNoteForCaptureAsync() : Task.CompletedTask;

    /// <summary>Checks the two things every capture needs, and says so when one is missing.</summary>
    /// <remarks>
    /// <para>
    /// <b>A missing note is a message, not a silent return.</b> Both capture commands used to
    /// <c>return</c> in silence with no note open, which is invisible for a menu item that is
    /// disabled anyway and indistinguishable from a broken feature for a chord pressed from another
    /// application.
    /// </para>
    /// <para>
    /// <b>A missing host stays silent, and gains a log line.</b> It is a construction-order
    /// invariant rather than a situation the user is in — the shell assigns itself in its own
    /// constructor — so there is nothing for them to act on, and a message about it would be noise
    /// at exactly the moment the application is still starting.
    /// </para>
    /// <para>
    /// Extracted rather than repeated because both capture commands need the same three lines and
    /// the same two messages, and the <c>[NotNullWhen]</c> attributes are what let the callers use
    /// the results without re-testing them.
    /// </para>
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
    /// <para>
    /// The status strip lives inside the shell window. A capture started by a system-wide chord
    /// finishes with that window minimised, behind another application, or simply unfocused, and a
    /// six-second transient message has expired long before the user looks — so the only thing the
    /// feature would have to show for itself is a tile they have to go hunting for.
    /// </para>
    /// <para>
    /// <b>The decision is asymmetric in the safe direction.</b> A message wrongly left sticky costs
    /// the user nothing, because the next one replaces it; a message wrongly made transient is a
    /// result they never see. <see cref="AnnounceCaptureDelay"/> is sticky for the same reason and
    /// was the precedent for this.
    /// </para>
    /// <para>
    /// A tray balloon is the only thing that would work with the window shut, and a tray icon is
    /// out of scope. A taskbar flash is Windows-only, and a system sound is worse than nothing when
    /// the user is frequently recording their screen.
    /// </para>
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
    /// <para>
    /// This is the only override of <see cref="ViewModelBase.ReportFailureAsync"/>, because this is
    /// the only ViewModel whose commands can run with the shell out of sight. Fired while the user
    /// is in another application, the base implementation's dialog is owned by a minimised window,
    /// takes focus from whatever they were capturing, and has to be dismissed before anything else
    /// can happen.
    /// </para>
    /// <para>
    /// <c>details</c> is deliberately dropped on this path rather than appended: it is the full
    /// exception text, which belongs in the log — where <c>ExecuteGuardedAsync</c> has already put
    /// it, unchanged — and not in a one-line status strip.
    /// </para>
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
    /// <remarks>
    /// With "hide window during capture" on, a five-second delay is five seconds of the application
    /// simply not being there. The status strip is not visible while the window is minimised, so
    /// this is shown before the minimise and is the reason it is sticky rather than transient: it
    /// is still on screen when the window comes back.
    /// </remarks>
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

    /// <summary>Adds the tile, but only when the note it belongs to is still the one on screen.</summary>
    private async Task AppendAndPreviewAsync(Attachment attachment, Guid noteId)
    {
        if (NoteId == noteId)
        {
            var item = AddItem(attachment);
            OnPropertyChanged(nameof(HasItems));

            if (item != null)
            {
                item.MarkFresh();
                item.Thumbnail = await _thumbnails.GetThumbnailAsync(attachment, CancellationToken.None);
            }
        }

        // The badge count changes whether or not the panel is showing that note.
        await NotifyBoardAsync(noteId);
    }

    /// <summary>
    /// Writes an MP4 next to a freshly committed recording when ffmpeg is installed. The
    /// <c>.nxrec</c> stays, because it is what the built-in player replays and what survives a
    /// crash; the MP4 is the one that opens everywhere else.
    /// </summary>
    private async Task TryExportMp4Async(Attachment recording, Guid noteId, CancellationToken cancellationToken)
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

            return;
        }

        var mp4Name = FileNameSanitizer.ToSafeFileName(recording.DisplayName, Mp4Exporter.MP4_EXTENSION);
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
        }
        catch (Exception exception) when (exception
            is InvalidOperationException or IOException or UnauthorizedAccessException or RecordingFormatException)
        {
            Log.Error($"AttachmentsPanel - MP4 export failed. AttachmentId={recording.Id}", exception);
            _statusBar.ShowStickyMessage($"The MP4 could not be written; the .nxrec recording is safe. {Describe(exception)}");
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

    /// <summary>Tells the shell one note's attachment count is out of date.</summary>
    private Task NotifyBoardAsync(Guid noteId)
    {
        var host = Host;
        return host == null ? Task.CompletedTask : host.NotifyAttachmentsChangedAsync(noteId);
    }

    /// <summary>Builds one tile, or none when the row's stored file name is not one of ours.</summary>
    /// <remarks>
    /// <c>Exists</c> validates the stored name and throws for anything that could not have been
    /// written by this application. One tampered row used to abort the load of every attachment on
    /// the note — and, because the first load happens inside startup, it produced the "could not
    /// start" dialog rather than a degraded panel.
    /// </remarks>
    private AttachmentItemViewModel? AddItem(Attachment attachment)
    {
        bool fileExists;
        try
        {
            fileExists = AttachmentLocator.Exists(_fileStore, attachment);
        }
        catch (ArgumentException exception)
        {
            Log.Error(
                $"AttachmentsPanel - Attachment row has an invalid stored file name and was skipped. AttachmentId={attachment.Id}",
                exception);
            return null;
        }

        _models.Add(attachment);
        AttachmentItemViewModel item = new(attachment, fileExists, this);
        item.IsMatch = MatchesFilter(item);
        Items.Add(item);
        return item;
    }

    /// <summary>Renders the tiles' previews with bounded concurrency, then shows them.</summary>
    /// <remarks>
    /// <para>
    /// <b>Two passes, and the split is the point.</b> Rendering a thumbnail is a full decode, a
    /// resize and a PNG encode — tens of milliseconds each — and doing forty of them one after
    /// another made a screenshot-heavy note paint its tiles over several seconds. Doing all forty
    /// at once is a lot of transient native memory, which is the real risk the old sequential loop
    /// was reaching for, so the render pass is bounded at
    /// <see cref="AppConstants.THUMBNAIL_LOAD_CONCURRENCY"/>.
    /// </para>
    /// <para>
    /// The second pass is deliberately on the UI thread: it turns cached PNGs into Avalonia
    /// bitmaps, and an Avalonia bitmap may not be constructed anywhere else.
    /// <c>Parallel.ForEachAsync</c> bodies do not resume on the dispatcher, so building them inside
    /// the first pass would break that rule silently.
    /// </para>
    /// </remarks>
    private async Task LoadThumbnailsAsync(int generation, CancellationToken cancellationToken)
    {
        var pending = new List<Attachment>(_models.Count);
        foreach (var item in Items)
        {
            var model = FindModel(item.Id);
            if (model != null && !item.IsFileMissing)
            {
                pending.Add(model);
            }
        }

        if (pending.Count == 0)
        {
            return;
        }

        await Parallel.ForEachAsync(
            pending,
            new ParallelOptions
            {
                MaxDegreeOfParallelism = AppConstants.THUMBNAIL_LOAD_CONCURRENCY,
                CancellationToken = cancellationToken
            },
            async (model, token) => await _thumbnails.PrepareThumbnailAsync(model, token));

        if (generation != _loadGeneration)
        {
            return;
        }

        foreach (var item in Items.ToList())
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (generation != _loadGeneration)
            {
                return;
            }

            var model = FindModel(item.Id);
            if (model == null || item.IsFileMissing)
            {
                continue;
            }

            var thumbnail = await _thumbnails.GetThumbnailAsync(model, cancellationToken);
            if (thumbnail == null)
            {
                // A null preview means the file is gone, or it is there and unreadable. Only the
                // first is "missing"; calling a corrupt-but-present file missing would tell the
                // user their bytes had vanished when they have not.
                if (!AttachmentLocator.Exists(_fileStore, model))
                {
                    item.MarkFileMissing();
                }

                continue;
            }

            item.Thumbnail = thumbnail;
        }
    }

    private AttachmentItemViewModel? FindItem(Guid attachmentId)
    {
        foreach (var item in Items)
        {
            if (item.Id == attachmentId)
            {
                return item;
            }
        }

        return null;
    }

    private Attachment? FindModel(Guid attachmentId)
    {
        foreach (var model in _models)
        {
            if (model.Id == attachmentId)
            {
                return model;
            }
        }

        return null;
    }

    /// <summary>The strip's recording readout, which has to cover either recording or both.</summary>
    /// <remarks>
    /// A screen recording and a browser action recording can run at the same time and neither owns
    /// the readout. Assigning from whichever finished last — which is what two independent writers
    /// would do — left the strip claiming a recording that had already stopped, or blank during one
    /// that had not.
    /// </remarks>
    private void UpdateStatusRecordingText()
    {
        _statusBar.RecordingText = _session == null
            ? string.Empty
            : string.Create(CultureInfo.InvariantCulture, $"REC {RecordingElapsedText} {RecordingSizeText}");
    }

    /// <summary>
    /// <c>Screenshot1</c>, <c>Screenshot2</c>, ... per note: one more than the highest number any
    /// existing tile with that prefix already carries, so deleting the middle one never reuses it.
    /// </summary>
    private string BuildSequentialName(string prefix)
    {
        var highest = 0;
        foreach (var item in Items)
        {
            var name = item.DisplayName;
            if (!name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var digits = name.AsSpan(prefix.Length).TrimEnd();
            var end = 0;
            while (end < digits.Length && char.IsAsciiDigit(digits[end]))
            {
                end++;
            }

            if (end > 0 && int.TryParse(digits[..end], NumberStyles.None, CultureInfo.InvariantCulture, out var number))
            {
                highest = Math.Max(highest, number);
            }
        }

        return prefix + (highest + 1).ToString(CultureInfo.InvariantCulture);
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
            // The session stopped itself: a cap was reached, or a worker failed. Finish the same
            // way the user's Stop would, so the frames already written still become an attachment.
            // The private method is called rather than the command, because ExecuteAsync does not
            // consult CanExecute and so would not be refused if a start were somehow in flight.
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
