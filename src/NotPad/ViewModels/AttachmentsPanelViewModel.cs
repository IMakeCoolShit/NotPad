using System.Collections.ObjectModel;
using System.Globalization;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using NotPad.Converters;
using NotPad.Core;
using NotPad.Core.Models;
using NotPad.Core.Recording;
using NotPad.Core.Recording.Editing;
using NotPad.Core.Services;
using NotPad.Core.Storage;
using NotPad.Services;

namespace NotPad.ViewModels;

/// <summary>The attachments grid and every way something gets into it.</summary>
/// <remarks>
/// <para>
/// Screenshots and recordings land straight on the current note, with no save dialog or naming prompt;
/// naming happens afterwards from the context menu.
/// </para>
/// <para>
/// While recording, a timer polls the session's counters; frames never pass through here. The session field is
/// cleared before its stop is awaited, so a second Stop cannot start a new recording while the first drains.
/// </para>
/// <para>
/// Every capture remembers the note it started on: the row is written against that note, and the tile is added
/// only if that note is still on screen, since the user may switch tabs during a delay or a long recording.
/// </para>
/// </remarks>
internal sealed partial class AttachmentsPanelViewModel : ViewModelBase, IAttachmentCommands, IDisposable
{
    private const int RECORDING_POLL_MS = 250;
    internal const string EDIT_SAVED_FORMAT = "Saved \"{0}\" beside the original recording.";
    internal const string EDIT_SAVED_ELSEWHERE_FORMAT = "Saved \"{0}\" beside the original recording, in its own note.";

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
    private readonly IAppPaths _paths;
    private readonly Mp4Exporter _mp4Exporter;

    private CancellationTokenSource? _loadCancellation;
    private int _loadGeneration;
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

    /// <summary>Fires after a rename so the editor can rewrite <c>[old name]</c> links.</summary>
    public event EventHandler<AttachmentRenamedEventArgs>? AttachmentRenamed;

    /// <summary>A tile was just added to the note on screen; the view scrolls it into sight.</summary>
    public event EventHandler<AttachmentItemViewModel>? FreshTileAdded;

    /// <summary>Set by the shell once it exists. Null only during construction.</summary>
    public IShellHost? Host { get; set; }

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
    /// <remarks>Clipboard availability cannot change during a run, so it is read per query rather than watched.</remarks>
    public bool CanPasteImage => CanAttach && _clipboard.IsAvailable;

    /// <summary>True when capture is possible as well as a note being selected.</summary>
    public bool CanCapture => CanAttach && _captureOptions.IsSupported;

    /// <summary>Replaces the panel contents with one note's attachments.</summary>
    /// <remarks>
    /// Every load is generation-stamped and cancels the one before it: the shell calls this fire-and-forget on each
    /// tab change, and a slower earlier load must not add its tiles under the newer note.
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
    /// The shell opens the viewer on the result. Failures are thrown rather than shown: the caller knows this came
    /// from the command line and can say so.
    /// </remarks>
    public async Task<Attachment?> ImportStartupFileAsync(
        Guid noteId, string path, CancellationToken cancellationToken = default)
    {
        var attachment = await _attachments.ImportFileAsync(noteId, path, cancellationToken);
        await AppendAndPreviewAsync(attachment, noteId);
        return attachment;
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

            // The tile and the links take the name as stored (trimmed and capped), so they keep matching it.
            var previousName = item.DisplayName;
            var storedName = await _attachments.RenameAsync(attachmentId, name, CancellationToken.None);
            item.ApplyRename(storedName);

            if (NoteId is { } renamedNoteId && !string.Equals(storedName, previousName, StringComparison.Ordinal))
            {
                AttachmentRenamed?.Invoke(this, new AttachmentRenamedEventArgs(renamedNoteId, previousName, storedName));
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

    public bool HasKeptEdit(Guid attachmentId) => new EditProjectStore(_paths.RootDirectory, Log).Has(attachmentId);

    /// <summary>Each recording tile looks again for a kept edit: an editor has just closed, keeping or dropping one.</summary>
    public void RefreshKeptEdits()
    {
        foreach (var item in Items)
        {
            item.RefreshKeptEdit();
        }
    }

    /// <summary>Opens the recording editor; the edit is saved beside the original as a new tile on the same note.</summary>
    public Task EditVideoAttachmentAsync(Guid attachmentId) => ExecuteGuardedAsync(
        async () =>
        {
            var item = FindItem(attachmentId);
            var model = FindModel(attachmentId);
            if (item == null || model == null || NoteId is not { } noteId || !item.CanEditVideo)
            {
                return;
            }

            await OpenVideoEditorCoreAsync(model, noteId, TileNames);
        },
        nameof(EditVideoAttachmentAsync));

    /// <summary>Opens the recording editor on the attachment the viewer is showing.</summary>
    /// <remarks>
    /// The viewer keeps its own copy of a note's attachments and stays open when another note is selected, so the
    /// attachment may no longer be among this panel's tiles. Its own note id says where the edit is saved, and that
    /// note's names are read from the store so the new name is still unique there.
    /// </remarks>
    public Task EditViewedVideoAsync(Attachment attachment) => ExecuteGuardedAsync(
        async () =>
        {
            if (NoteId == attachment.NoteId && FindItem(attachment.Id) is { } item)
            {
                if (item.CanEditVideo && FindModel(attachment.Id) is { } model)
                {
                    await OpenVideoEditorCoreAsync(model, attachment.NoteId, TileNames);
                }

                return;
            }

            var names = (await _attachments.ListAsync(attachment.NoteId, CancellationToken.None))
                .Select(other => other.DisplayName)
                .ToList();
            await OpenVideoEditorCoreAsync(attachment, attachment.NoteId, () => names);
        },
        nameof(EditViewedVideoAsync));

    private IReadOnlyCollection<string> TileNames() => [.. Items.Select(tile => tile.DisplayName)];

    /// <summary>Opens the editor once the attachment and the note it is saved to are known.</summary>
    /// <remarks>An MP4 is cut by ffmpeg, so without it the user is told here rather than after setting up an edit.</remarks>
    private async Task OpenVideoEditorCoreAsync(Attachment model, Guid noteId, Func<IReadOnlyCollection<string>> existingNames)
    {
        var host = Host;
        if (host == null)
        {
            return;
        }

        if (!RecordingEditService.IsEditableKind(model))
        {
            return;
        }

        if (RecordingEditService.NeedsFfmpeg(model) && await Task.Run(Mp4Exporter.FindFfmpeg) == null)
        {
            _statusBar.ShowTransientMessage(RecordingEditService.NO_FFMPEG_MESSAGE);
            return;
        }

        await host.OpenVideoEditorAsync(model, noteId, saved => OnEditSavedAsync(saved, noteId), existingNames);
    }

    /// <summary>
    /// The editor closes the moment it has saved, so the shell says what was made: a second file, not the original,
    /// which may be on a note that is not on screen.
    /// </summary>
    private async Task OnEditSavedAsync(Attachment saved, Guid noteId)
    {
        await AppendAndPreviewAsync(saved, noteId);
        var format = NoteId == noteId ? EDIT_SAVED_FORMAT : EDIT_SAVED_ELSEWHERE_FORMAT;
        _statusBar.ShowTransientMessage(string.Format(CultureInfo.CurrentCulture, format, saved.DisplayName));
    }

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
                FreshTileAdded?.Invoke(this, item);
                item.Thumbnail = await _thumbnails.GetThumbnailAsync(attachment, CancellationToken.None);
            }
        }

        // The badge count changes whether or not the panel is showing that note.
        await NotifyBoardAsync(noteId);
    }

    /// <summary>Tells the shell one note's attachment count is out of date.</summary>
    private Task NotifyBoardAsync(Guid noteId)
    {
        var host = Host;
        return host == null ? Task.CompletedTask : host.NotifyAttachmentsChangedAsync(noteId);
    }

    /// <summary>Builds one tile, or none when the row's stored file name is not one of ours.</summary>
    /// <remarks>
    /// <c>Exists</c> throws for a stored name this app could not have written; one such row is skipped rather than
    /// failing the whole load (which, at startup, would fail the app).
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
    /// Two passes: rendering (decode, resize, encode) runs in parallel, bounded by
    /// <see cref="AppConstants.THUMBNAIL_LOAD_CONCURRENCY"/> to cap native memory; turning the cached PNGs into
    /// bitmaps runs on the UI thread, the only thread an Avalonia bitmap may be built on.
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
                // A null preview means gone or unreadable; only a file that is gone is "missing".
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
}
