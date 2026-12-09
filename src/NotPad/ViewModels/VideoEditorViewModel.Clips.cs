using System.Collections.ObjectModel;
using System.Globalization;
using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using NotPad.Converters;
using NotPad.Core.Imaging;
using NotPad.Core.Recording.Editing;
using NotPad.Services;
using NotPad.ViewModels.Timeline;

namespace NotPad.ViewModels;

/// <summary>One thing the Add clip list offers: a video, recording or picture of the note.</summary>
/// <param name="Detail">"Video · 0:12", "Picture · shows for 5 s".</param>
internal sealed record ClipChoiceItem(ClipChoice Choice, string Name, string Detail);

/// <summary>
/// Clips, and the edit kept as it is made. Another recording, video or picture of the note (or a file) is added after
/// everything else as a part of its own, so it can be trimmed, moved, sped up and joined with a transition like any
/// part; the edit is kept beside the recording as it changes, so closing the editor never loses it and opening the
/// recording again carries on where it was left.
/// </summary>
internal sealed partial class VideoEditorViewModel
{
    internal const string ADD_CLIP_TITLE_FORMAT = "Add clip “{0}”";
    internal const string CLIP_CHANGE_TITLE = "Added clip";

    /// <summary>How tall a clip's picture on its media tile is decoded: sharp on the tile at 200% scaling.</summary>
    private const int TILE_THUMBNAIL_HEIGHT = 160;
    internal const string RESUMED_TITLE = "Your edit from last time";
    internal const string RESUMED_NOTICE = "Welcome back: this is your edit from last time. To start over, press Remove all in Changes.";
    private const string CLIP_DETAIL_FORMAT = "{0} · {1}";
    private const string REMOVE_CLIP_TIP = "Take this clip out of the video";
    private const string PICK_CLIP_TITLE = "Add a video or picture";
    private const string ADDING_CLIP_FORMAT = "Adding “{0}”… {1:0}%";
    private const string ADD_CLIP_TIP = "Add another recording, video or picture after the end. It becomes a part you can trim, move and join with a transition.";
    private const string ADD_CLIP_BUSY_TIP = "A clip is being added";
    private const string ADD_CLIP_UNAVAILABLE_TIP = "Clips cannot be added here";
    private const string VIDEO_KIND_TEXT = "Video";
    private const string RECORDING_KIND_TEXT = "Recording";
    private const string PICTURE_KIND_TEXT = "Picture";
    private const string PICTURE_LENGTH_FORMAT = "shows for {0:0} s";
    private const string NO_CLIP_CHOICES_TEXT = "This note has no other videos, recordings or pictures. Add one from a file instead.";
    private const string KEPT_TIP = "Close the editor (Esc). Your edit is kept as you work: open the recording again to carry on.";
    private const string CLOSE_TIP = "Close the editor (Esc)";

    /// <summary>How long the edit waits after a change before it is kept: a slider dragged is kept once, at its end.</summary>
    private const int KEEP_DELAY_MS = 800;

    private CancellationTokenSource? _keepDelay;
    private CancellationTokenSource? _addClipCancellation;
    private string _framesKey = string.Empty;

    /// <summary>The clips whose video is being opened, so the edits made meanwhile do not open it again.</summary>
    private string? _framesOpening;
    private int _framesGeneration;

    /// <summary>The note's videos, recordings and pictures the Add clip list offers; read when it opens.</summary>
    public ObservableCollection<ClipChoiceItem> ClipChoices { get; } = [];

    /// <summary>True while a clip is being made ready: its video is fitted to the recording's size.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanAddClip), nameof(AddClipToolTip), nameof(AddingClipText))]
    [NotifyCanExecuteChangedFor(nameof(AddClipCommand), nameof(AddClipFromFileCommand), nameof(SaveCommand))]
    public partial bool IsAddingClip { get; private set; }

    /// <summary>How far the clip being added is, 0 to 1.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AddingClipText))]
    public partial double AddClipProgress { get; private set; }

    /// <summary>The name of the clip being added, for its progress line.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AddingClipText))]
    public partial string AddingClipName { get; private set; } = string.Empty;

    /// <summary>True when the Add clip list has nothing of the note's to offer, so it says to pick a file.</summary>
    [ObservableProperty]
    public partial bool HasNoClipChoices { get; private set; }

    public string NoClipChoicesText => NO_CLIP_CHOICES_TEXT;

    /// <summary>"Adding “intro.mp4”… 40%", while a clip is being added.</summary>
    public string AddingClipText => IsAddingClip
        ? string.Format(CultureInfo.CurrentCulture, ADDING_CLIP_FORMAT, AddingClipName, AddClipProgress * 100)
        : string.Empty;

    /// <summary>Clips can be added once the recording is open, where edits are kept, while nothing else is being written.</summary>
    public bool CanAddClip => HasRecording && !IsSaving && !IsAddingClip && _edits.KeepsEdits;

    public string AddClipToolTip => IsAddingClip ? ADD_CLIP_BUSY_TIP : _edits.KeepsEdits ? ADD_CLIP_TIP : ADD_CLIP_UNAVAILABLE_TIP;

    /// <summary>The Close button's tooltip: that the edit is kept, where it is.</summary>
    public string CloseToolTip => _edits.KeepsEdits ? KEPT_TIP : CLOSE_TIP;

    /// <summary>The clips added after the recording, for the Edit page's list.</summary>
    public IReadOnlyList<AddedClip> Clips => Edits?.Clips ?? [];

    public bool HasClips => Clips.Count > 0;

    /// <summary>Reads the note's videos, recordings and pictures for the Add clip list.</summary>
    [RelayCommand]
    private Task LoadClipChoicesAsync() => ExecuteGuardedAsync(
        async () =>
        {
            var choices = await _edits.ListClipChoicesAsync(_noteId, _source.Id, _lifetime.Token);
            ClipChoices.Clear();
            foreach (var choice in choices)
            {
                ClipChoices.Add(new ClipChoiceItem(choice, choice.Name, DescribeChoice(choice)));
            }

            HasNoClipChoices = ClipChoices.Count == 0;
        },
        nameof(LoadClipChoicesAsync));

    /// <summary>
    /// A small picture of <paramref name="choice"/> for its tile in the media panel, read and decoded in the background;
    /// null when there is none to show, and the tile keeps its icon.
    /// </summary>
    internal async Task<Bitmap?> ClipThumbnailAsync(ClipChoice choice)
    {
        var encoded = await _edits.ClipThumbnailAsync(choice, TILE_THUMBNAIL_HEIGHT, _lifetime.Token);
        if (encoded == null || _disposed)
        {
            return null;
        }

        try
        {
            return await Task.Run(
                () =>
                {
                    using MemoryStream stream = new(encoded, writable: false);
                    return Bitmap.DecodeToHeight(stream, TILE_THUMBNAIL_HEIGHT, BitmapInterpolationMode.MediumQuality);
                },
                _lifetime.Token);
        }
        catch (Exception exception) when (exception is ImageDecodeException or ArgumentException or InvalidOperationException)
        {
            Log.Warn($"VideoEditorViewModel - Clip tile picture could not be decoded. Name={choice.Name} Reason={exception.Message}");
            return null;
        }
    }

    /// <summary>Adds one of the note's videos, recordings or pictures after the end.</summary>
    [RelayCommand(CanExecute = nameof(CanAddClip))]
    private Task AddClipAsync(ClipChoiceItem? item) =>
        item == null ? Task.CompletedTask : AddClipCoreAsync(item.Choice);

    /// <summary>Asks for a video or picture file and adds it after the end.</summary>
    [RelayCommand(CanExecute = nameof(CanAddClip))]
    private async Task AddClipFromFileAsync()
    {
        var paths = await Dialogs.OpenFilesAsync(PICK_CLIP_TITLE, allowMultiple: false, FilePickerFilters.ClipFiles);
        if (paths.Count > 0)
        {
            await AddClipFromPathAsync(paths[0]);
        }
    }

    /// <summary>Adds the video or picture at <paramref name="path"/> after the end; a picture shows for a few seconds.</summary>
    /// <remarks>With <paramref name="place"/>, the clip plays there among the parts instead, in the same undo step.</remarks>
    internal Task AddClipFromPathAsync(string path, PartPlace? place = null)
    {
        var extension = Path.GetExtension(path);
        var kind = IsPictureFile(extension) ? ClipKind.Picture
            : extension.Equals(Core.AppConstants.RECORDING_EXTENSION, StringComparison.OrdinalIgnoreCase) ? ClipKind.Recording
            : ClipKind.Video;
        return AddClipCoreAsync(new ClipChoice(Path.GetFileName(path), path, kind, null), place);
    }

    /// <summary>Makes <paramref name="choice"/> a clip and adds it: last, or at <paramref name="place"/> among the parts, as one undo step.</summary>
    private Task AddClipCoreAsync(ClipChoice choice, PartPlace? place = null) =>
        AddStretchAsync(
            choice.Name,
            choice.Kind,
            string.Format(CultureInfo.CurrentCulture, ADD_CLIP_TITLE_FORMAT, choice.Name),
            (before, progress, cancellation) => _edits.MakeClipAsync(_source, choice, before.RecordingDurationMs, progress, cancellation),
            place);

    /// <summary>
    /// Ctrl+D on a V1 clip, as in CapCut: a copy of <paramref name="part"/> plays right after it, one undo step. The copy
    /// is made from the working video, so it is its own clip to trim, move or remove; it plays at normal speed.
    /// </summary>
    internal Task DuplicatePartAsync(TimeRange part)
    {
        if (Edits is not { } edits || edits.PlaceOf(part) is not (>= 0 and var at))
        {
            return Task.CompletedTask;
        }

        var next = at + 1 < edits.PartOrder.Count ? edits.PartOrder[at + 1] : (TimeRange?)null;
        var name = edits.Clips.FirstOrDefault(clip => clip.Range.StartMs <= part.StartMs && part.EndMs <= clip.Range.EndMs)?.Name ?? RecordingName;
        return AddStretchAsync(
            name,
            ClipKind.Video,
            DUPLICATE_TITLE,
            (before, progress, cancellation) => _edits.MakeExcerptAsync(_source, before, part, progress, cancellation),
            new PartPlace(at + 1, next));
    }

    /// <summary>
    /// Makes a stretch of the working video with <paramref name="make"/> and adds it as a clip named
    /// <paramref name="name"/>: last, or at <paramref name="place"/> among the parts, as one undo step called
    /// <paramref name="title"/>, with progress shown and Cancel offered while it is made.
    /// </summary>
    private async Task AddStretchAsync(
        string name,
        ClipKind kind,
        string title,
        Func<EditDecisionList, IProgress<double>, CancellationToken, Task<(string Segment, long LengthMs)>> make,
        PartPlace? place)
    {
        if (!CanAddClip || Edits is not { } before)
        {
            return;
        }

        Pause();
        IsAddingClip = true;
        AddingClipName = name;
        AddClipProgress = 0;
        ErrorText = string.Empty;
        _addClipCancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        try
        {
            var progress = new Progress<double>(done => AddClipProgress = done);
            var (segment, length) = await make(before, progress, _addClipCancellation.Token);
            if (_disposed)
            {
                return;
            }

            var id = Guid.NewGuid();
            if (Apply(title, edits => WithClipAt(edits.WithClip(id, name, segment, kind, length), place)) && Edits is { } added
                && added.Clips.FirstOrDefault(clip => clip.Id == id) is { } clip)
            {
                SeekTo(clip.Range.StartMs);
            }
        }
        catch (RecordingEditException exception)
        {
            ErrorText = exception.Message;
        }
        catch (OperationCanceledException)
        {
            // The editor closed while the clip was being made: nothing was added.
        }
        finally
        {
            _addClipCancellation?.Dispose();
            _addClipCancellation = null;
            IsAddingClip = false;
        }
    }

    /// <summary>
    /// An edit just given a clip, with that clip (the last part) moved to <paramref name="place"/> as the edit stands now,
    /// not as it stood when the clip was dropped; as it is without one.
    /// </summary>
    private static EditDecisionList WithClipAt(EditDecisionList added, PartPlace? place) =>
        place is { } at && added.Clips.Count > 0 ? added.MovePart(added.Clips[^1].Range, at.In(added)) : added;

    /// <summary>The clips, as Changes lists them: one row each, × takes the clip out with everything on it.</summary>
    private static IEnumerable<EditorChange> ToClipChanges(EditDecisionList edits)
    {
        foreach (var clip in edits.Clips)
        {
            yield return new EditorChange(
                EditorChangeKind.Clip,
                clip.Range.StartMs,
                clip.Range.EndMs,
                CLIP_CHANGE_TITLE,
                string.Format(CultureInfo.CurrentCulture, CLIP_DETAIL_FORMAT, clip.Name, FormatLength(clip.Range.LengthMs)),
                REMOVE_CLIP_TIP,
                clip.Id);
        }
    }

    /// <summary>Takes a clip out from Changes, or returns false when <paramref name="change"/> is not a clip.</summary>
    private bool RemoveClipChange(EditorChange change)
    {
        if (change.Kind != EditorChangeKind.Clip || change.LookId is not { } id)
        {
            return false;
        }

        if (Apply(Removing(change.Title), edits => edits.WithoutClip(id)))
        {
            ClearMarks();
        }

        return true;
    }

    /// <summary>True for a split the editor made itself, where a clip starts: it is not a change of anyone's.</summary>
    private static bool IsClipStart(EditDecisionList edits, long ms) => edits.Clips.Any(clip => clip.Range.StartMs == ms);

    /// <summary>True for a moved part that is a whole clip, or inside one: the clip's own row covers it.</summary>
    private static bool IsInClip(EditDecisionList edits, TimeRange part) =>
        edits.Clips.Any(clip => part.StartMs >= clip.Range.StartMs && part.EndMs <= clip.Range.EndMs);

    private static string DescribeChoice(ClipChoice choice) => choice.Kind switch
    {
        ClipKind.Picture => string.Format(
            CultureInfo.CurrentCulture, CLIP_DETAIL_FORMAT, PICTURE_KIND_TEXT,
            string.Format(CultureInfo.CurrentCulture, PICTURE_LENGTH_FORMAT, ClipReel.PICTURE_MS / 1_000d)),
        var kind => choice.LengthMs is { } length && length > 0
            ? string.Format(CultureInfo.CurrentCulture, CLIP_DETAIL_FORMAT, KindText(kind), DurationConverter.FormatTenths(length))
            : KindText(kind)
    };

    private static string KindText(ClipKind kind) => kind == ClipKind.Recording ? RECORDING_KIND_TEXT : VIDEO_KIND_TEXT;

    private static bool IsPictureFile(string extension) =>
        extension.ToLowerInvariant() is ".png" or ".jpg" or ".jpeg" or ".gif" or ".bmp" or ".webp";

    /// <summary>
    /// Opens the recording's kept edit, if there is one, as a step after the recording as opened: Undo goes back to the
    /// recording, and the guide stays away.
    /// </summary>
    private async Task ResumeKeptEditAsync(long recordingDurationMs)
    {
        if (!_edits.KeepsEdits)
        {
            return;
        }

        await ResumeExportNameAsync();
        // The tracks open locked as they were left: where the edit starts from, not a step undo would take back.
        var locked = await _edits.LoadKeptLockedTracksAsync(_source, _lifetime.Token);
        if (locked.Count > 0 && !_disposed && _historyIndex >= 0)
        {
            RestoreLocks([.. LockedTracks(), .. locked]);
            _history[_historyIndex] = _history[_historyIndex] with { Locked = LockedTracks() };
        }

        var kept = await _edits.LoadKeptEditAsync(_source, recordingDurationMs, _lifetime.Token);
        if (kept == null || _disposed || (!kept.HasChanges && kept.Markers.Count == 0))
        {
            return;
        }

        if (Apply(RESUMED_TITLE, _ => kept))
        {
            Notice = RESUMED_NOTICE;
        }
    }

    /// <summary>The edit changed: kept a moment later, and the picture shown from the clips it has.</summary>
    private void OnEditsChangedForClips(EditDecisionList? edits)
    {
        OnPropertyChanged(nameof(Clips));
        OnPropertyChanged(nameof(HasClips));
        RaiseSaveChoicesShown();
        OnPropertyChanged(nameof(CanAddClip));
        AddClipCommand.NotifyCanExecuteChanged();
        AddClipFromFileCommand.NotifyCanExecuteChanged();
        if (edits == null)
        {
            return;
        }

        ScheduleKeep(edits);
        if (_frames != null && FramesKey(edits) is var key && key != _framesKey && key != _framesOpening)
        {
            _ = ExecuteGuardedAsync(() => ShowFramesForAsync(edits), nameof(ShowFramesForAsync));
        }
    }

    private string FramesKey(EditDecisionList edits) =>
        UsesWorkingVideo(edits) ? string.Join('|', ClipReel.SegmentsOf(edits)) : string.Empty;

    /// <summary>True when <paramref name="edits"/> plays from the working video: with clips, or a .nxrec with music.</summary>
    private bool UsesWorkingVideo(EditDecisionList edits) => ClipReel.NeedsWorkingVideo(edits, !RecordingEditService.NeedsFfmpeg(_source));

    /// <summary>Keeps <paramref name="edits"/> once the edit has been still for a moment.</summary>
    private void ScheduleKeep(EditDecisionList edits)
    {
        if (!_edits.KeepsEdits || _disposed)
        {
            return;
        }

        _keepDelay?.Cancel();
        _keepDelay?.Dispose();
        _keepDelay = new CancellationTokenSource();
        var token = _keepDelay.Token;
        _ = ExecuteGuardedAsync(
            async () =>
            {
                try
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(KEEP_DELAY_MS), _time, token);
                }
                catch (OperationCanceledException)
                {
                    return;
                }

                await _edits.KeepEditAsync(_source, edits, KeptExportName, CancellationToken.None, LockedTracks());
            },
            nameof(ScheduleKeep));
    }

    /// <summary>On closing: the edit as it stands is kept at once, rather than after the usual moment.</summary>
    private void KeepNow()
    {
        if (!_edits.KeepsEdits || Edits is not { } edits || _keepDelay == null)
        {
            return;
        }

        _keepDelay.Cancel();
        _keepDelay.Dispose();
        _keepDelay = null;
        _ = _edits.KeepEditAsync(_source, edits, KeptExportName, CancellationToken.None, LockedTracks());
    }

    /// <summary>
    /// Opens the video for <paramref name="edits"/>' clips (the recording alone, or the recording and its clips joined)
    /// and shows it in place of the one open, unless the edit has moved on meanwhile.
    /// </summary>
    private async Task ShowFramesForAsync(EditDecisionList edits)
    {
        var key = FramesKey(edits);
        var generation = ++_framesGeneration;
        _framesOpening = key;
        IVideoFrameSource next;
        try
        {
            next = key.Length == 0
                ? await _edits.OpenPreviewAsync(_source, _lifetime.Token)
                : await _edits.OpenWithClipsAsync(_source, edits, _lifetime.Token);
        }
        catch (RecordingEditException exception)
        {
            ErrorText = exception.Message;
            return;
        }
        catch (OperationCanceledException)
        {
            return;
        }
        finally
        {
            if (generation == _framesGeneration)
            {
                _framesOpening = null;
            }
        }

        if (_disposed || generation != _framesGeneration || key == _framesKey)
        {
            next.Dispose();
            return;
        }

        Pause();
        DisposeSound();
        var oldFrames = _frames;
        var oldStrip = Filmstrip;
        _frames = next;
        _framesKey = key;
        Filmstrip = new EditorFilmstrip(next, Log);
        oldStrip?.Dispose();
        oldFrames?.Dispose();
        SoundPeaks = null;
        CanPlay = next.CanPlay || CanStream(next);
        OpenSound(next);
        _shownFrameKey = NO_FRAME_SHOWN;
        SetPosition(Math.Min(PositionMs, DurationMs));
        OnPropertyChanged(nameof(CanAddMusic));
        AddMusicCommand.NotifyCanExecuteChanged();
        RaiseVoicesChanged();
    }

    private void CancelClipWork()
    {
        _addClipCancellation?.Cancel();
        KeepNow();
    }
}
