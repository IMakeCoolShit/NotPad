using System.Globalization;
using NotPad.Core.Recording.Editing;
using NotPad.Services;
using NotPad.ViewModels.Inspector;
using NotPad.ViewModels.Media;
using NotPad.ViewModels.Timeline;

namespace NotPad.ViewModels;

/// <summary>
/// The editor seen as a major editor's timeline: tracks of clips in result time (<see cref="Timeline"/>), the
/// properties of what is selected (<see cref="Inspector"/>) and the panel of things to add (<see cref="Media"/>). The
/// parts stay in source time; this is where a gesture made in result time becomes one undo step on them. Captions and
/// effects are timeline items, kept in result time as the gesture gives it.
/// </summary>
internal sealed partial class VideoEditorViewModel
{
    internal const string DUPLICATE_TITLE = "Duplicate";
    internal const string MOVE_CLIP_TITLE = "Move on the timeline";
    internal const string TRIM_CLIP_TITLE = "Trim on the timeline";
    internal const string SPLIT_LOOK_TITLE = "Split on the timeline";

    /// <summary>What the toast says once an effect is dropped: it is drawn on the picture next.</summary>
    internal const string DRAW_ON_PICTURE_TEXT = "Now drag a box on the picture to place it";

    /// <summary>The words a caption dropped on the timeline starts with, when none were typed.</summary>
    internal const string DEFAULT_CAPTION_TEXT = "Your words";

    /// <summary>How a hidden area drawn next is hidden: a Black box from the media panel covers it, else it is blurred.</summary>
    private HideStyle _newHideStyle = HideStyle.Blur;

    /// <summary>Where on the timeline an effect dropped there goes, once it is drawn on the picture; null for none waiting.</summary>
    private TimeRange? _drawOver;
    private EditDecisionList? _outputFrom;
    private EditDecisionList? _output;

    /// <summary>The timeline: tracks of clips in result time, the tools and the gestures.</summary>
    public TimelineViewModel Timeline { get; }

    /// <summary>The properties of what is selected on the timeline, or of the whole project.</summary>
    public InspectorViewModel Inspector { get; }

    /// <summary>The panel of things to add: clips, music and voice, text, transitions, effects, and Changes.</summary>
    public MediaPanelViewModel Media { get; }

    /// <summary>
    /// Where the playhead is in the result; a playhead in a cut counts from where the result goes on, one past the video's
    /// end (<see cref="IsPastVideoEnd"/>) is where it is there.
    /// </summary>
    public long PlayheadResultMs
    {
        get
        {
            if (Edits is not { } edits)
            {
                return 0;
            }

            if (_tailMs is { } tail)
            {
                return (long)Math.Round(tail);
            }

            var at = (long)PositionMs;
            if (edits.ToResultMs(at) is { } resultMs)
            {
                return resultMs;
            }

            var next = edits.Kept.Where(range => range.StartMs >= at).Select(range => (long?)range.StartMs).FirstOrDefault();
            return next is { } start ? edits.ToResultMs(start) ?? edits.VideoDurationMs : edits.VideoDurationMs;
        }
    }

    /// <summary>
    /// Where the picture's captions and effects are read at: the playhead on the timeline, or -1 on a part cut away,
    /// where the preview shows none.
    /// </summary>
    public double LookPositionMs => IsInCut ? -1 : PlayheadResultMs;

    /// <summary>How long the timeline is, which the captions and effects are placed on.</summary>
    public double LookDurationMs => Edits?.ResultDurationMs ?? 0;

    /// <summary>
    /// The edit as preview and save use it: <see cref="Edits"/> with the hidden and muted tracks left out
    /// (<see cref="EditDecisionList.ForOutput"/>), at this one place, so what plays is what is saved. Worked out once
    /// per edit, so playback can compare it by reference.
    /// </summary>
    public EditDecisionList? OutputEdits
    {
        get
        {
            var edits = Edits;
            if (edits == null)
            {
                return null;
            }

            if (!ReferenceEquals(_outputFrom, edits))
            {
                _output = edits.ForOutput();
                _outputFrom = edits;
            }

            return _output;
        }
    }

    /// <summary>What the recording's own parts are called on the timeline.</summary>
    internal string RecordingName => _source.DisplayName;

    /// <summary>Moves the playhead to <paramref name="resultMs"/> of the result, as a click on the ruler does.</summary>
    public void SeekToResult(double resultMs)
    {
        if (Edits is { } edits)
        {
            var wanted = (long)Math.Round(resultMs);
            if (wanted > edits.VideoDurationMs && edits.TailMs > 0)
            {
                // Past the video's end, on black under a caption or effect.
                EnterTail(edits, wanted);
                return;
            }

            var sourceMs = edits.ToSourceMs(wanted);

            // With parts moved, the end of the part that plays last can be the start of one that plays earlier: a moment
            // before it is the end, not the start.
            // Likewise the result's end after a trimmed end is the last kept frame, not the first one cut.
            var back = edits.ToResultMs(sourceMs);
            if (wanted > 0 && (back is { } at ? Math.Abs(at - wanted) > 1 : sourceMs < edits.SourceDurationMs))
            {
                sourceMs = Math.Max(0, sourceMs - 1);
            }

            SeekTo(sourceMs);
        }
    }

    /// <summary>
    /// Runs one edit made on the timeline as one undo step named <paramref name="title"/>: refused while saving; false
    /// when refused or when it changed nothing.
    /// </summary>
    internal bool ApplyEdit(string title, Func<EditDecisionList, EditDecisionList> operation, bool mergeWithLast = false) =>
        !IsSaving && Apply(title, operation, mergeWithLast);

    /// <summary>"Delete part …" or "Cut …": what removing <paramref name="range"/> is called.</summary>
    internal string RemovalTitle(TimeRange range) => DescribeRemoval(range.StartMs, range.EndMs);

    /// <summary>"Trim start to 0:00.5", with where on the timeline the start was let go.</summary>
    internal static string TrimStartTitle(long resultMs) => AtResult(TRIMMED_START_FORMAT, resultMs);

    /// <summary>"Trim end to 0:05.5", with where on the timeline the end was let go.</summary>
    internal static string TrimEndTitle(long resultMs) => AtResult(TRIMMED_END_FORMAT, resultMs);

    /// <summary>"Split at 0:03.0", with where on the timeline it was split.</summary>
    internal static string SplitTitle(long resultMs) => AtResult(SPLIT_FORMAT, resultMs);

    /// <summary>"Crossfade at a join", or "Cut at a join" for taking one away.</summary>
    internal static string TransitionTitle(TransitionKind kind) => string.Format(CultureInfo.CurrentCulture, TRANSITION_TITLE_FORMAT, ChoiceLabel(kind));

    /// <summary>"Move part … to the start": what moving <paramref name="part"/> to <paramref name="place"/> is called.</summary>
    internal string PartMoveTitle(TimeRange part, int place) => Edits is { } edits ? MoveTitle(edits, part, place) : MOVE_CLIP_TITLE;

    /// <summary>
    /// Selects exactly <paramref name="part"/>, as a click on its clip does: the part commands act on it. No start or
    /// end is marked, and any marked by hand are let go, so nothing wider is acted on.
    /// </summary>
    internal void SelectPart(TimeRange part)
    {
        if (InMs.HasValue || OutMs.HasValue)
        {
            ClearMarks();
        }

        SelectedPart = part;
    }

    /// <summary>A caption, drawing, close-up or hidden area shown over <paramref name="shown"/> (timeline time) instead: one undo step.</summary>
    internal bool ChangeLookShown(Guid id, TimeRange shown, string title)
    {
        if (Edits is not { } edits || shown.LengthMs <= 0)
        {
            return false;
        }

        var looks = edits.Looks;
        PictureLooks? changed = looks.Captions.FirstOrDefault(item => item.Id == id) is { } caption ? looks.WithCaption(caption with { Shown = shown })
            : looks.Hidden.FirstOrDefault(item => item.Id == id) is { } hidden ? looks.WithHidden(hidden with { Shown = shown })
            : looks.Marks.FirstOrDefault(item => item.Id == id) is { } mark ? looks.WithMark(mark with { Shown = shown })
            : null;
        if (changed == null && looks.Zooms.FirstOrDefault(item => item.Id == id) is { } zoom)
        {
            return ApplyEdit(title, current => current.WithLooks(current.Looks.WithZoom(zoom with { Shown = shown })));
        }

        return changed != null && ApplyEdit(title, current => current.WithLooks(changed));
    }

    /// <summary>
    /// Words in <paramref name="style"/> over <paramref name="shown"/> (timeline time), with the words typed (or a placeholder to change),
    /// as dropped on the text track: one undo step, and selected so the Inspector shows them.
    /// </summary>
    internal bool AddCaptionAt(CaptionCard style, TimeRange shown)
    {
        var hasSecondLine = new Caption(Guid.Empty, string.Empty, default, default, default, Card: style).HasSubtitle;
        Caption caption = new(
            Guid.NewGuid(),
            PictureLooks.CleanCaption(NewCaptionText) is { Length: > 0 } typed ? typed : DEFAULT_CAPTION_TEXT,
            NewCaptionPlacement.Value,
            NewCaptionSize.Value,
            shown,
            default,
            style,
            hasSecondLine ? NewCaptionSubtitle : string.Empty,
            NewCaptionColor.Value,
            NewCaptionOutlined,
            NewCaptionFont.Value);
        if (!ApplyEdit(ADD_TEXT_TITLE, edits => edits.WithLooks(edits.Looks.WithCaption(caption))))
        {
            return false;
        }

        NewCaptionText = string.Empty;
        NewCaptionSubtitle = string.Empty;
        PictureMode = PictureEditMode.None;
        SelectedLookId = caption.Id;
        return true;
    }

    /// <summary>
    /// An effect dropped on the timeline: the next box dragged on the picture draws it (<paramref name="mode"/>), shown
    /// over <paramref name="shown"/> (timeline time). Nothing is an edit until it is drawn; that is then one undo step.
    /// </summary>
    internal bool StartDrawingOver(TimeRange shown, PictureEditMode mode, HideStyle style = HideStyle.Blur)
    {
        if (IsSaving || Edits is not { } edits || mode == PictureEditMode.None || shown.LengthMs <= 0)
        {
            return false;
        }

        // The stretch is marked on the recording too, where it plays straight on, so the lanes show it.
        SelectedLookId = null;
        SelectedPart = null;
        OutMs = null;
        var (inMs, outMs) = (edits.ToSourceMs(shown.StartMs), edits.ToSourceMs(shown.EndMs));
        InMs = outMs > inMs ? inMs : null;
        OutMs = outMs > inMs ? outMs : null;
        _zoomEndFor = null;
        PictureMode = mode;
        _drawOver = shown;
        _newHideStyle = style;
        ShowToast(DRAW_ON_PICTURE_TEXT);
        return true;
    }

    /// <summary>A copy of the look <paramref name="id"/> shown over <paramref name="shown"/> (timeline time): one undo step, the copy selected.</summary>
    internal bool DuplicateLook(Guid id, TimeRange shown)
    {
        if (Edits is not { } edits || shown.LengthMs <= 0)
        {
            return false;
        }

        var copy = Guid.NewGuid();
        var looks = edits.Looks;
        Func<EditDecisionList, EditDecisionList>? operation =
            looks.Captions.FirstOrDefault(item => item.Id == id) is { } caption ? current => current.WithLooks(current.Looks.WithCaption(caption with { Id = copy, Shown = shown }))
            : looks.Hidden.FirstOrDefault(item => item.Id == id) is { } hidden ? current => current.WithLooks(current.Looks.WithHidden(hidden with { Id = copy, Shown = shown }))
            : looks.Marks.FirstOrDefault(item => item.Id == id) is { } mark ? current => current.WithLooks(current.Looks.WithMark(mark with { Id = copy, Shown = shown }))
            : looks.Zooms.FirstOrDefault(item => item.Id == id) is { } zoom ? current => current.WithLooks(current.Looks.WithZoom(zoom with { Id = copy, Shown = shown }))
            : null;
        if (operation == null || !ApplyEdit(DUPLICATE_TITLE, operation))
        {
            return false;
        }

        SelectedLookId = copy;
        return true;
    }

    /// <summary>
    /// S with a caption, hidden area or drawing selected and the playhead over it, as in CapCut: the selected one ends at
    /// <paramref name="atResultMs"/> (timeline time) and a copy carries on from there, one undo step, the second half selected. False when
    /// the playhead is not inside it (by at least <see cref="TimelineViewModel.MIN_LOOK_MS"/> each side), or for a
    /// close-up, which glides in and out as one.
    /// </summary>
    internal bool SplitLook(Guid id, long atResultMs)
    {
        if (Edits is not { } edits)
        {
            return false;
        }

        bool Inside(TimeRange shown) =>
            atResultMs - shown.StartMs >= TimelineViewModel.MIN_LOOK_MS && shown.EndMs - atResultMs >= TimelineViewModel.MIN_LOOK_MS;

        var copy = Guid.NewGuid();
        var looks = edits.Looks;
        Func<EditDecisionList, EditDecisionList>? operation =
            looks.Captions.FirstOrDefault(item => item.Id == id) is { } caption && Inside(caption.Shown)
                ? current => current.WithLooks(current.Looks
                    .WithCaption(caption with { Shown = new TimeRange(caption.Shown.StartMs, atResultMs) })
                    .WithCaption(caption with { Id = copy, Shown = new TimeRange(atResultMs, caption.Shown.EndMs) }))
            : looks.Hidden.FirstOrDefault(item => item.Id == id) is { } hidden && Inside(hidden.Shown)
                ? current => current.WithLooks(current.Looks
                    .WithHidden(hidden with { Shown = new TimeRange(hidden.Shown.StartMs, atResultMs) })
                    .WithHidden(hidden with { Id = copy, Shown = new TimeRange(atResultMs, hidden.Shown.EndMs) }))
            : looks.Marks.FirstOrDefault(item => item.Id == id) is { } mark && Inside(mark.Shown)
                ? current => current.WithLooks(current.Looks
                    .WithMark(mark with { Shown = new TimeRange(mark.Shown.StartMs, atResultMs) })
                    .WithMark(mark with { Id = copy, Shown = new TimeRange(atResultMs, mark.Shown.EndMs) }))
            : null;
        if (operation == null || !ApplyEdit(SPLIT_LOOK_TITLE, operation))
        {
            return false;
        }

        SelectedLookId = copy;
        return true;
    }

    /// <summary>Takes the caption, drawing, close-up or hidden area <paramref name="id"/> away: one undo step.</summary>
    internal bool RemoveLook(Guid id)
    {
        if (Edits is not { } edits)
        {
            return false;
        }

        var looks = edits.Looks;
        var removed = looks.Hidden.Any(item => item.Id == id) ? ApplyEdit(Removing(HIDDEN_TITLE), current => current.WithLooks(current.Looks.WithoutHidden(id)))
            : looks.Captions.FirstOrDefault(item => item.Id == id) is { } caption ? ApplyEdit(Removing(TextTitle(caption)), current => current.WithLooks(current.Looks.WithoutCaption(id)))
            : looks.Marks.FirstOrDefault(item => item.Id == id) is { } mark
                ? ApplyEdit(Removing(mark.Shape == MarkShape.Box ? BOX_TITLE : ARROW_TITLE), current => current.WithLooks(current.Looks.WithoutMark(id)))
            : looks.Zooms.Any(item => item.Id == id) && ApplyEdit(Removing(ZOOM_TITLE), current => current.WithLooks(current.Looks.WithoutZoom(id)));
        if (removed && SelectedLookId == id)
        {
            SelectedLookId = null;
        }

        return removed;
    }

    /// <summary>Takes the voice-over <paramref name="id"/> away: one undo step.</summary>
    internal bool RemoveVoice(Guid id)
    {
        if (Edits?.Voices.FirstOrDefault(voice => voice.Id == id) is not { } voice
            || !ApplyEdit(Removing(string.Format(CultureInfo.CurrentCulture, VOICE_CHANGE_FORMAT, voice.Name)), edits => edits.WithoutVoice(id)))
        {
            return false;
        }

        if (SelectedVoiceId == id)
        {
            SelectedVoiceId = null;
        }

        return true;
    }

    /// <summary>A copy of the voice-over <paramref name="id"/> spoken from <paramref name="atResultMs"/>: one undo step, the copy selected.</summary>
    internal bool DuplicateVoice(Guid id, long atResultMs)
    {
        if (Edits?.Voices.FirstOrDefault(voice => voice.Id == id) is not { } voice)
        {
            return false;
        }

        var copy = voice with { Id = Guid.NewGuid(), AtResultMs = Math.Max(0, atResultMs) };
        if (!ApplyEdit(DUPLICATE_TITLE, edits => edits.WithVoice(copy)))
        {
            return false;
        }

        SelectedVoiceId = copy.Id;
        return true;
    }

    /// <summary>A drag from the media panel broke off (the platform refused it, or the drop failed): logged, not a dialog.</summary>
    internal void ReportDragFailure(Exception exception) =>
        Log.Warn($"VideoEditorViewModel - A drag from the media panel failed. Reason={exception.Message}");

    /// <summary>The music's fade in or out, as its corner handle is dragged: <paramref name="lengthMs"/> long, 0 for none.</summary>
    internal bool SetMusicFade(FadeEdge edge, long lengthMs)
    {
        if (Edits?.Music is not { } music)
        {
            return false;
        }

        var length = Math.Clamp(lengthMs, 0, BackgroundMusic.MAX_FADE_MS);
        return edge == FadeEdge.In
            ? ApplyEdit(MUSIC_FADE_IN_TITLE, edits => edits.WithMusic(music with { FadeInMs = length }), mergeWithLast: true)
            : ApplyEdit(MUSIC_FADE_OUT_TITLE, edits => edits.WithMusic(music with { FadeOutMs = length }), mergeWithLast: true);
    }

    /// <summary>The music's volume (0 to <see cref="BackgroundMusic.MAX_VOLUME"/>), as its line is dragged.</summary>
    internal bool SetMusicVolume(double volume)
    {
        var clamped = Math.Round(Math.Clamp(volume, 0, BackgroundMusic.MAX_VOLUME), 2);
        return Edits?.Music is { } music && Math.Abs(music.Volume - clamped) > 0.001
            && ApplyEdit(MUSIC_VOLUME_TITLE, edits => edits.WithMusic(music with { Volume = clamped }), mergeWithLast: true);
    }

    /// <summary>
    /// The whole video's fade in (at the first clip's start) or out (at the last clip's end), as its corner handle is
    /// dragged: <paramref name="lengthMs"/> long, 0 for none. The two share one length.
    /// </summary>
    internal bool SetVideoFade(FadeEdge edge, long lengthMs)
    {
        if (Edits is not { } edits)
        {
            return false;
        }

        var on = lengthMs > 0;
        var fadeIn = edge == FadeEdge.In ? on : edits.Looks.FadeIn;
        var fadeOut = edge == FadeEdge.Out ? on : edits.Looks.FadeOut;
        var length = on ? Math.Clamp(lengthMs, PictureLooks.MIN_FADE_MS, PictureLooks.MAX_FADE_MS) : edits.Looks.FadeMs;
        var title = edge == FadeEdge.In ? FADE_IN_TITLE : FADE_OUT_TITLE;
        var changed = ApplyEdit(on ? title : Removing(title), current => current.WithLooks(current.Looks.WithFades(fadeIn, fadeOut).WithFadeLength(length)), mergeWithLast: true);
        OnPropertyChanged(nameof(FadeIn));
        OnPropertyChanged(nameof(FadeOut));
        return changed;
    }

    /// <summary>Takes the frame's aim <paramref name="id"/> away: one undo step.</summary>
    internal bool RemoveAim(Guid id) =>
        Edits is { } edits && edits.Looks.Aims.Any(aim => aim.Id == id)
        && ApplyEdit(Removing(AIM_TITLE), current => current.WithLooks(current.Looks.WithoutAim(id)));

    /// <summary>Adds one of the note's clips to play at <paramref name="place"/> among the parts (last for null): one undo step.</summary>
    internal Task AddClipAtAsync(ClipChoiceItem item, PartPlace? place) => AddClipCoreAsync(item.Choice, place);

    /// <summary>Asks for a video or picture file and adds it to play at <paramref name="place"/> among the parts.</summary>
    internal async Task ImportClipAtAsync(PartPlace? place)
    {
        if (!CanAddClip)
        {
            return;
        }

        var paths = await Dialogs.OpenFilesAsync(PICK_CLIP_TITLE, allowMultiple: false, FilePickerFilters.ClipFiles);
        if (paths.Count > 0)
        {
            await AddClipFromPathAsync(paths[0], place);
        }
    }

    /// <summary>Asks for a sound file and has it spoken from <paramref name="atResultMs"/> of the result.</summary>
    internal async Task<bool> AddVoiceAtAsync(long atResultMs)
    {
        if (!CanAddVoice)
        {
            return false;
        }

        var paths = await Dialogs.OpenFilesAsync(PICK_VOICE_TITLE, allowMultiple: false, FilePickerFilters.MusicFiles);
        return paths.Count > 0 && await AddVoiceFromFileAsync(paths[0], atResultMs);
    }

    /// <summary>The timeline, the Inspector and the media panel, made once with the editor.</summary>
    private (TimelineViewModel Timeline, InspectorViewModel Inspector, MediaPanelViewModel Media) StartSequence()
    {
        TimelineViewModel timeline = new(this);
        return (timeline, new InspectorViewModel(this, timeline), new MediaPanelViewModel(this, timeline));
    }

    private void DisposeSequence()
    {
        Media.PropertyChanged -= OnMediaChanged;
        Media.Dispose();
        Inspector.Dispose();
        Timeline.Dispose();
    }

    /// <summary>The edit changed: the result-time playhead follows, and a voice-over or music no longer there is not selected.</summary>
    private void OnEditsChangedForSequence(EditDecisionList? edits)
    {
        KeepTailInStep(edits);
        OnPropertyChanged(nameof(PlayheadResultMs));
        OnPropertyChanged(nameof(LookPositionMs));
        OnPropertyChanged(nameof(LookDurationMs));
        OnPropertyChanged(nameof(OutputEdits));
        if (SelectedPart is { } part && edits?.Segments.Contains(part) != true)
        {
            SelectedPart = null;
        }

        if (SelectedVoiceId is { } id && edits?.Voices.Any(voice => voice.Id == id) != true)
        {
            SelectedVoiceId = null;
        }

        if (IsMusicSelected && edits?.Music == null)
        {
            IsMusicSelected = false;
        }
    }

    /// <summary>How the hidden area drawn now is hidden; the next one is blurred again unless asked otherwise.</summary>
    private HideStyle NextHideStyle()
    {
        var style = _newHideStyle;
        _newHideStyle = HideStyle.Blur;
        return style;
    }
}
