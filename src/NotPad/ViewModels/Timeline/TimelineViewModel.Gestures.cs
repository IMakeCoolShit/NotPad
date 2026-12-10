using CommunityToolkit.Mvvm.Input;
using NotPad.Core.Recording.Editing;
using NotPad.Core.Recording.Editing.Sequence;
using NotPad.ViewModels.Media;

namespace NotPad.ViewModels.Timeline;

/// <summary>
/// What the timeline's gestures do to the edit, each one undo step through the editor's own edit paths: trimming a
/// clip's ends, moving it, splitting it, dropping something from the media panel on a track, fading, volume, transitions,
/// deleting and duplicating. The view only reports where the pointer is in result time; everything else is here.
/// </summary>
/// <remarks>
/// A V1 part trimmed inward cuts what was trimmed; dragged outward it brings back the removed stretch next to it in its
/// recording, as far as there is one, like the handles of a major editor. A caption or drawing is one range of source
/// time, so a drag on one stops at the cut or moved part it would otherwise cross. With Link on, the voice-overs spoken
/// over the picture after a change keep in step with it, in the same undo step.
/// </remarks>
internal sealed partial class TimelineViewModel
{
    /// <summary>How long a caption or effect dropped on the timeline lasts, as long as the video allows.</summary>
    internal const long NEW_LOOK_MS = 3_000;

    /// <summary>The shortest a caption or drawing can be trimmed to.</summary>
    internal const long MIN_LOOK_MS = 100;

    /// <summary>Moves the playhead to <paramref name="resultMs"/>: a click or drag on the ruler.</summary>
    public void SeekTo(double resultMs) => _editor.SeekToResult(resultMs);

    /// <summary>The ruler is grabbed: playback waits.</summary>
    public void BeginScrub() => _editor.BeginSeek();

    /// <summary>The ruler is let go: playback carries on if it was playing.</summary>
    public void EndScrub() => _editor.EndSeek();

    /// <summary>
    /// <paramref name="clip"/>'s <paramref name="edge"/> dragged to <paramref name="resultMs"/> and let go. False when it
    /// changed nothing or could not: a locked track, past what can be brought back.
    /// </summary>
    public bool TrimClip(TimelineClipViewModel clip, ClipEdge edge, double resultMs)
    {
        if (!CanChange(clip) || !clip.CanTrim || _editor.Edits is not { } edits)
        {
            return false;
        }

        return clip.Item.Track switch
        {
            SequenceTrackKind.Video or SequenceTrackKind.RecordingSound => TrimPart(clip, edge, resultMs),
            SequenceTrackKind.Text or SequenceTrackKind.Effects => TrimLook(edits, clip, edge, resultMs),
            SequenceTrackKind.Voice => edge == ClipEdge.Start
                ? _editor.TrimVoice(clip.Id, (long)Math.Round(resultMs), clip.Item.Result.EndMs)
                : _editor.TrimVoice(clip.Id, clip.Item.Result.StartMs, (long)Math.Round(resultMs)),
            SequenceTrackKind.Music => edge == ClipEdge.Start
                ? _editor.TrimMusic((long)Math.Round(resultMs), clip.Item.Result.EndMs)
                : _editor.TrimMusic(clip.Item.Result.StartMs, (long)Math.Round(resultMs)),
            _ => false
        };
    }

    /// <summary>
    /// <paramref name="clip"/> dragged to start at <paramref name="resultStartMs"/> and let go; a V1 part goes to
    /// <paramref name="v1Place"/> among the parts when given (the insertion caret), else to where its middle lands.
    /// </summary>
    public bool MoveClip(TimelineClipViewModel clip, double resultStartMs, int? v1Place = null)
    {
        if (!CanChange(clip) || !clip.CanMove || _editor.Edits is not { } edits)
        {
            return false;
        }

        return clip.Item.Track switch
        {
            SequenceTrackKind.Video => MovePart(edits, clip, v1Place ?? PlaceFor(clip, resultStartMs)),
            SequenceTrackKind.Text or SequenceTrackKind.Effects => MoveLook(edits, clip, resultStartMs),
            SequenceTrackKind.Voice => _editor.MoveVoice(clip.Id, (long)Math.Round(resultStartMs)),
            SequenceTrackKind.Music => _editor.MoveMusic((long)Math.Round(resultStartMs)),
            _ => false
        };
    }

    /// <summary>
    /// Splits the V1 clip under <paramref name="resultMs"/> there: the Razor tool's click. A click on a transition's overlap
    /// is on a cut already, and splitting there would only leave a sliver of a clip inside it, so it splits nothing.
    /// </summary>
    public bool SplitAt(double resultMs)
    {
        if (TrackOf(SequenceTrackKind.Video).IsLocked || IsInTransition(resultMs) || Layout.ItemAt(SequenceTrackKind.Video, 0, (long)Math.Round(resultMs))?.Part is not { } part)
        {
            return false;
        }

        var sourceMs = part.ToSourceMs(resultMs);
        return sourceMs > part.Source.StartMs && sourceMs < part.Source.EndMs
            && _editor.ApplyEdit(VideoEditorViewModel.SplitTitle((long)Math.Round(resultMs)), edits => edits.Split(sourceMs));
    }

    /// <summary>
    /// <paramref name="asset"/> from the media panel dropped on <paramref name="track"/> at <paramref name="resultMs"/>:
    /// a clip plays where it lands among the parts, text, effects and music start there, a voice-over is spoken from
    /// there, a transition goes on the nearest cut. Refused on a track of another kind or a locked one. An effect starts drawing
    /// on the picture, and is an edit once drawn.
    /// </summary>
    public async Task<bool> DropAssetAsync(MediaAssetViewModel asset, SequenceTrackKind track, double resultMs)
    {
        if (asset.Target != track || TrackOf(track).IsLocked || _editor.IsSaving || _editor.Edits is not { } edits)
        {
            return false;
        }

        switch (asset.Kind)
        {
            case MediaAssetKind.Clip when asset.Payload is ClipChoiceItem item:
                await _editor.AddClipAtAsync(item, PartPlaceAt(resultMs));
                return !ReferenceEquals(edits, _editor.Edits);
            case MediaAssetKind.ImportClip:
                await _editor.ImportClipAtAsync(PartPlaceAt(resultMs));
                return !ReferenceEquals(edits, _editor.Edits);
            case MediaAssetKind.MusicFile:
                return await _editor.AddMusicAtAsync((long)Math.Round(Math.Clamp(resultMs, 0, edits.ResultDurationMs)));
            case MediaAssetKind.VoiceFile:
                return await _editor.AddVoiceAtAsync((long)Math.Round(resultMs));
            case MediaAssetKind.RecordVoice:
                SeekTo(resultMs);
                return Run(_editor.RecordVoiceCommand);
            case MediaAssetKind.TextStyle when asset.Payload is CaptionCard style:
                return LookResultAt(resultMs, edits.ResultDurationMs) is { } shown && _editor.AddCaptionAt(style, shown);
            case MediaAssetKind.TitleCard:
                return Run(_editor.AddTitleCardCommand);
            case MediaAssetKind.EndCard:
                return Run(_editor.AddEndCardCommand);
            case MediaAssetKind.Transition when asset.Payload is TransitionKind kind:
                return Layout.NearestCut(resultMs) is { } cut && SetTransitionAt(cut, kind);
            case MediaAssetKind.Blur or MediaAssetKind.BlackBox or MediaAssetKind.Arrow or MediaAssetKind.Box or MediaAssetKind.Zoom:
                return LookResultAt(resultMs, edits.VideoDurationMs) is { } span && _editor.StartDrawingOver(span, DrawModeOf(asset.Kind), asset.Kind == MediaAssetKind.BlackBox ? HideStyle.Solid : HideStyle.Blur);
            default:
                return false;
        }
    }

    /// <summary>
    /// A fade handle dragged: the first V1 clip's start fades the whole video in, the last one's end fades it out; an A1
    /// clip's corners fade its sound; the music's corners fade the music. <paramref name="lengthMs"/> 0 takes it away.
    /// </summary>
    public bool SetFade(TimelineClipViewModel clip, ClipEdge edge, long lengthMs)
    {
        if (!CanChange(clip))
        {
            return false;
        }

        var fadeEdge = edge == ClipEdge.Start ? FadeEdge.In : FadeEdge.Out;
        var length = Math.Max(0, lengthMs);
        switch (clip.Item.Track)
        {
            case SequenceTrackKind.Video when edge == ClipEdge.Start ? clip.CanFadeIn : clip.CanFadeOut:
                return _editor.SetVideoFade(fadeEdge, length);
            case SequenceTrackKind.RecordingSound when clip.Part is { } part:
                var edgeMs = edge == ClipEdge.Start ? part.Source.StartMs : part.Source.EndMs;
                return _editor.ApplyEdit(
                    fadeEdge == FadeEdge.In ? VideoEditorViewModel.SOUND_FADE_IN_TITLE : VideoEditorViewModel.SOUND_FADE_OUT_TITLE,
                    edits => edits.WithPartFade(edgeMs, fadeEdge, length));
            case SequenceTrackKind.Music:
                return _editor.SetMusicFade(fadeEdge, length);
            default:
                return false;
        }
    }

    /// <summary>A clip's volume line dragged to <paramref name="gain"/> (1 as recorded): a part's sound, the music or a voice-over.</summary>
    public bool SetClipVolume(TimelineClipViewModel clip, double gain)
    {
        if (!CanChange(clip) || !double.IsFinite(gain))
        {
            return false;
        }

        switch (clip.Item.Track)
        {
            case SequenceTrackKind.Video or SequenceTrackKind.RecordingSound when clip.Part is { } part:
                var source = part.Source;
                var clamped = Math.Max(0, gain);
                return _editor.Edits is { } edits && Math.Abs(edits.VolumeAt(source.StartMs) - clamped) > 0.001
                    && _editor.ApplyEdit(VideoEditorViewModel.VOLUME_TITLE, current => current.SetVolume(source.StartMs, source.EndMs, clamped));
            case SequenceTrackKind.Music:
                return _editor.SetMusicVolume(gain);
            case SequenceTrackKind.Voice:
                return _editor.SetVoiceVolume(clip.Id, gain);
            default:
                return false;
        }
    }

    /// <summary>
    /// Puts <paramref name="kind"/> on <paramref name="cut"/> (<see cref="TransitionKind.None"/> takes it away), at the
    /// length it had or the usual length, then selects the cut so the Inspector can change its length. Every cut between
    /// V1 clips can take one; a screen recording (.nxrec) takes none.
    /// </summary>
    public bool SetTransitionAt(SequenceCut cut, TransitionKind kind)
    {
        if (!_editor.IsVideoSource || TrackOf(SequenceTrackKind.Video).IsLocked || _editor.Edits is not { } edits)
        {
            return false;
        }

        var length = edits.TransitionAt(cut.JoinSourceMs)?.LengthMs ?? JoinTransition.DEFAULT_MS;
        if (!_editor.ApplyEdit(VideoEditorViewModel.TransitionTitle(kind), current => current.WithTransition(cut.JoinSourceMs, kind, length)))
        {
            return false;
        }

        SelectCut(Layout.CutAt(cut.JoinSourceMs));
        return true;
    }

    /// <summary>The transition on <paramref name="cut"/> made <paramref name="lengthMs"/> long, as the Inspector's slider is dragged.</summary>
    public bool SetTransitionLength(SequenceCut cut, long lengthMs)
    {
        if (TrackOf(SequenceTrackKind.Video).IsLocked || _editor.Edits?.TransitionAt(cut.JoinSourceMs) is not { } transition)
        {
            return false;
        }

        var length = Math.Clamp(lengthMs, JoinTransition.MIN_MS, JoinTransition.MAX_MS);
        return _editor.ApplyEdit(
            VideoEditorViewModel.TRANSITION_LENGTH_TITLE, edits => edits.WithTransition(cut.JoinSourceMs, transition.Kind, length), mergeWithLast: true);
    }

    /// <summary>
    /// <paramref name="resultMs"/>, moved onto the nearest cut, clip edge, mark or the playhead within
    /// <see cref="SNAP_REACH_PIXELS"/> at <paramref name="pixelsPerMs"/>; as it is with snapping off or nothing near.
    /// </summary>
    public double Snap(double resultMs, double pixelsPerMs)
    {
        if (!IsSnapping || pixelsPerMs <= 0 || !double.IsFinite(resultMs))
        {
            return resultMs;
        }

        var reach = SNAP_REACH_PIXELS / pixelsPerMs;
        var best = resultMs;
        var bestDistance = reach;
        void Consider(double point)
        {
            var distance = Math.Abs(point - resultMs);
            if (distance <= bestDistance)
            {
                best = point;
                bestDistance = distance;
            }
        }

        var points = Layout.SnapPointsMs;
        var index = BinarySearchNearest(points, resultMs);
        for (var near = Math.Max(0, index - 1); near < Math.Min(points.Count, index + 2); near++)
        {
            Consider(points[near]);
        }

        Consider(PlayheadMs);
        foreach (var marker in Markers)
        {
            Consider(marker.AtResultMs);
        }

        if (_editor.Edits is { } edits)
        {
            foreach (var mark in new[] { _editor.InMs, _editor.OutMs })
            {
                if (mark is { } sourceMs && edits.ToResultMs(sourceMs) is { } markMs)
                {
                    Consider(markMs);
                }
            }
        }

        return best;
    }

    /// <summary>Delete: the selected clip (a V1 part closes up the gap), else the selected transition or aim, else the marked stretch.</summary>
    [RelayCommand(CanExecute = nameof(CanDelete))]
    private void Delete()
    {
        if (SelectedClip is { } clip)
        {
            _ = clip.Item.Track switch
            {
                SequenceTrackKind.Video or SequenceTrackKind.RecordingSound => RippleDeletePart(clip),
                SequenceTrackKind.Text or SequenceTrackKind.Effects => _editor.RemoveLook(clip.Id),
                SequenceTrackKind.Voice => _editor.RemoveVoice(clip.Id),
                _ => Run(_editor.RemoveMusicCommand)
            };
            return;
        }

        if (SelectedCut is { Transition: not null } cut)
        {
            SetTransitionAt(cut, TransitionKind.None);
        }
        else if (TrackOf(SequenceTrackKind.Video).IsLocked)
        {
            return;
        }
        else if (SelectedKeyframeId is { } aim)
        {
            _editor.RemoveAim(aim);
        }
        else
        {
            Run(_editor.CutSelectionCommand);
        }
    }

    /// <summary>Ripple delete: the selected V1 part goes and everything after it moves up; V1 never has a gap.</summary>
    [RelayCommand(CanExecute = nameof(CanRippleDelete))]
    private void RippleDelete()
    {
        if (SelectedClip is { } clip)
        {
            RippleDeletePart(clip);
        }
    }

    /// <summary>A copy of the selected clip, caption, drawing or voice-over, right after it on the same track.</summary>
    [RelayCommand(CanExecute = nameof(CanDuplicate))]
    private Task DuplicateAsync()
    {
        if (SelectedClip is not { } clip || _editor.Edits is not { } edits)
        {
            return Task.CompletedTask;
        }

        if (clip.Item.Track == SequenceTrackKind.Video && clip.Part is { } part)
        {
            return _editor.DuplicatePartAsync(part.Source);
        }

        if (clip.Item.Track == SequenceTrackKind.Voice)
        {
            _editor.DuplicateVoice(clip.Id, clip.Item.Result.EndMs);
            return Task.CompletedTask;
        }

        // Right after it on the timeline, as long as it is, whatever plays under it there.
        if (VideoEditorViewModel.LookShown(edits.Looks, clip.Id) is { } shown && shown.EndMs < LookEndOf(edits, clip))
        {
            _editor.DuplicateLook(clip.Id, new TimeRange(shown.EndMs, shown.EndMs + shown.LengthMs));
        }

        return Task.CompletedTask;
    }

    private bool CanDelete() =>
        !_editor.IsSaving
        && ((SelectedClip is { } clip && !clip.Track.IsLocked)
            || SelectedCut is { Transition: not null }
            || (!TrackOf(SequenceTrackKind.Video).IsLocked && (SelectedKeyframeId != null || _editor.CutSelectionCommand.CanExecute(null))));

    private bool CanRippleDelete() => !_editor.IsSaving && SelectedClip is { Part: not null } clip && !clip.Track.IsLocked;

    private bool CanDuplicate() =>
        !_editor.IsSaving && SelectedClip is { } clip && !clip.Track.IsLocked
        && (clip.Item.Track is SequenceTrackKind.Text or SequenceTrackKind.Effects or SequenceTrackKind.Voice
            || (clip.Item.Track == SequenceTrackKind.Video && clip.Part != null && _editor.CanAddClip));

    private bool CanChange(TimelineClipViewModel clip) => !clip.Track.IsLocked && !_editor.IsSaving;

    /// <summary>True when a V1 change moves the voice-overs with it: Link is on and A3 is not locked.</summary>
    private bool MovesVoices => IsLinked && !TrackOf(SequenceTrackKind.Voice).IsLocked;

    /// <summary>Removes the part <paramref name="clip"/> is; with Link on, the voices after it move up with the picture.</summary>
    private bool RippleDeletePart(TimelineClipViewModel clip)
    {
        if (clip.Part is not { } part || !CanChange(clip))
        {
            return false;
        }

        var source = part.Source;
        var fromMs = (long)Math.Floor(part.ResultStartMs);
        var linked = MovesVoices;
        if (!_editor.ApplyEdit(_editor.RemovalTitle(source), edits => Linked(edits, edits.Cut(source.StartMs, source.EndMs), fromMs, linked)))
        {
            return false;
        }

        ClearMarks();
        Select(null);
        return true;
    }

    private bool TrimPart(TimelineClipViewModel clip, ClipEdge edge, double resultMs)
    {
        var part = clip.Part!;
        var source = part.Source;
        var linked = MovesVoices;
        string title;
        Func<EditDecisionList, EditDecisionList> operation;
        long fromMs;
        long keptAt;

        // Measured from the edge as drawn: next to a transition that is the cut's middle, not the part's own end, so
        // letting go where the edge is changes nothing.
        var drawn = clip.Item.Result;
        if (edge == ClipEdge.Start ? resultMs == drawn.StartMs : resultMs == drawn.EndMs)
        {
            return false;
        }

        if (edge == ClipEdge.Start)
        {
            fromMs = (long)Math.Floor(part.ResultStartMs);
            if (resultMs > drawn.StartMs)
            {
                var at = part.ToSourceMs(resultMs);
                if (at <= source.StartMs || at >= source.EndMs)
                {
                    return false;
                }

                title = VideoEditorViewModel.TrimStartTitle((long)Math.Round(resultMs));
                operation = edits => edits.Cut(source.StartMs, at);
                keptAt = source.EndMs - 1;
            }
            else
            {
                if (part.RemovedBefore is not { } removed)
                {
                    return false;
                }

                var at = Math.Max(removed.StartMs, source.StartMs - (long)Math.Round(drawn.StartMs - resultMs));
                if (at >= source.StartMs)
                {
                    return false;
                }

                title = VideoEditorViewModel.TrimStartTitle(drawn.StartMs - (source.StartMs - at));
                operation = edits => edits.Extend(source, at, source.StartMs);
                keptAt = source.EndMs - 1;
            }
        }
        else
        {
            if (resultMs < drawn.EndMs)
            {
                var at = part.ToSourceMs(resultMs);
                if (at <= source.StartMs || at >= source.EndMs)
                {
                    return false;
                }

                fromMs = (long)Math.Floor(resultMs);
                title = VideoEditorViewModel.TrimEndTitle((long)Math.Round(resultMs));
                operation = edits => edits.Cut(at, source.EndMs);
            }
            else
            {
                if (part.RemovedAfter is not { } removed)
                {
                    return false;
                }

                var at = Math.Min(removed.EndMs, source.EndMs + (long)Math.Round(resultMs - drawn.EndMs));
                if (at <= source.EndMs)
                {
                    return false;
                }

                fromMs = (long)Math.Floor(part.ResultEndMs);
                title = VideoEditorViewModel.TrimEndTitle(drawn.EndMs + (at - source.EndMs));
                operation = edits => edits.Extend(source, source.EndMs, at);
            }

            keptAt = source.StartMs;
        }

        if (!_editor.ApplyEdit(title, edits => Linked(edits, operation(edits), fromMs, linked)))
        {
            return false;
        }

        // The trimmed clip stays selected: the part that now holds the edge that did not move.
        if (_editor.Edits is { } trimmed && trimmed.Segments.FirstOrDefault(segment => segment.Contains(keptAt)) is { LengthMs: > 0 } kept)
        {
            _editor.SelectPart(kept);
            var id = clip.Item.Track == SequenceTrackKind.Video ? SequenceLayout.PartId(kept) : SequenceLayout.SoundId(kept);
            Select(TrackOf(clip.Item.Track).Find(id));
        }

        return true;
    }

    private bool MovePart(EditDecisionList edits, TimelineClipViewModel clip, int place)
    {
        var source = clip.Part!.Source;
        var from = edits.PlaceOf(source);
        var to = Math.Clamp(place, 0, edits.PartOrder.Count - 1);
        if (from < 0 || from == to)
        {
            return false;
        }

        var linked = MovesVoices;
        var wasAtMs = (long)Math.Floor(clip.Part.ResultStartMs);
        if (!_editor.ApplyEdit(_editor.PartMoveTitle(source, to), current =>
            {
                var moved = current.MovePart(source, to);
                var nowAtMs = moved.ResultRangeOfPart(source)?.StartMs ?? wasAtMs;
                return Linked(current, moved, Math.Min(wasAtMs, nowAtMs), linked);
            }))
        {
            return false;
        }

        Select(TrackOf(SequenceTrackKind.Video).Find(SequenceLayout.PartId(source)));
        return true;
    }

    private bool MoveLook(EditDecisionList edits, TimelineClipViewModel clip, double resultStartMs)
    {
        // A timeline item: it goes where it is dropped, as long as it was, over cuts and moved parts alike, kept on the
        // timeline (from its start to the video's end).
        if (VideoEditorViewModel.LookShown(edits.Looks, clip.Id) is not { } whole)
        {
            return false;
        }

        var start = (long)Math.Round(Math.Clamp(resultStartMs, 0, Math.Max(0, LookEndOf(edits, clip) - whole.LengthMs)));
        TimeRange shown = new(start, start + whole.LengthMs);
        return shown != whole && _editor.ChangeLookShown(clip.Id, shown, VideoEditorViewModel.MOVE_CLIP_TITLE);
    }

    private bool TrimLook(EditDecisionList edits, TimelineClipViewModel clip, ClipEdge edge, double resultMs)
    {
        if (VideoEditorViewModel.LookShown(edits.Looks, clip.Id) is not { } shown)
        {
            return false;
        }

        // Either edge goes anywhere on the timeline, over cuts too, leaving it at least MIN_LOOK_MS long.
        var at = (long)Math.Round(resultMs);
        TimeRange next = edge == ClipEdge.Start
            ? new TimeRange(Math.Clamp(at, 0, Math.Max(0, shown.EndMs - MIN_LOOK_MS)), shown.EndMs)
            : new TimeRange(shown.StartMs, Math.Clamp(at, shown.StartMs + MIN_LOOK_MS, Math.Max(shown.StartMs + MIN_LOOK_MS, LookEndOf(edits, clip))));
        return next.LengthMs > 0 && next != shown && _editor.ChangeLookShown(clip.Id, next, VideoEditorViewModel.TRIM_CLIP_TITLE);
    }

    /// <summary>How far on the timeline <paramref name="clip"/> may go: a caption to the result's end, an effect to the video's.</summary>
    private static long LookEndOf(EditDecisionList edits, TimelineClipViewModel clip) =>
        clip.Item.Track == SequenceTrackKind.Text ? edits.ResultDurationMs : edits.VideoDurationMs;

    private static PictureEditMode DrawModeOf(MediaAssetKind kind) => kind switch
    {
        MediaAssetKind.Arrow => PictureEditMode.Arrow,
        MediaAssetKind.Box => PictureEditMode.Box,
        MediaAssetKind.Zoom => PictureEditMode.Zoom,
        _ => PictureEditMode.Hide
    };

    /// <summary>The voices kept in step with the picture when <paramref name="linked"/>; <paramref name="after"/> as it is otherwise.</summary>
    private static EditDecisionList Linked(EditDecisionList before, EditDecisionList after, long fromResultMs, bool linked) =>
        linked ? after.WithVoicesKeptInStep(before, fromResultMs) : after;

    /// <summary>True when <paramref name="resultMs"/> is inside a transition's overlap, where one part passes into the next.</summary>
    private bool IsInTransition(double resultMs) =>
        Layout.Cuts.Any(cut => cut.Transition is { } transition && Math.Abs(resultMs - cut.AtResultMs) < transition.LengthMs / 2.0);

    /// <summary>Where among the parts something dropped at <paramref name="resultMs"/> goes: after every clip whose middle is before it.</summary>
    private int PlaceAt(double resultMs) =>
        TrackOf(SequenceTrackKind.Video).Clips.Count(other => (other.StartMs + other.EndMs) / 2 < resultMs);

    /// <summary>
    /// <see cref="PlaceAt"/>, held as the part the drop goes in front of, so it still lands there once the clip is made
    /// however the timeline changed meanwhile.
    /// </summary>
    private PartPlace PartPlaceAt(double resultMs)
    {
        var place = PlaceAt(resultMs);
        var clips = TrackOf(SequenceTrackKind.Video).Clips;
        return new PartPlace(place, place < clips.Count ? clips[place].Part?.Source : null);
    }

    /// <summary>Where a V1 clip dragged to start at <paramref name="resultStartMs"/> goes: after every other clip its middle has passed.</summary>
    private int PlaceFor(TimelineClipViewModel clip, double resultStartMs)
    {
        var middle = resultStartMs + (clip.LengthMs / 2);
        return TrackOf(SequenceTrackKind.Video).Clips.Count(other => other != clip && (other.StartMs + other.EndMs) / 2 <= middle);
    }

    private static int BinarySearchNearest(IReadOnlyList<long> points, double value)
    {
        var low = 0;
        var high = points.Count - 1;
        while (low <= high)
        {
            var middle = (low + high) / 2;
            if (points[middle] < value)
            {
                low = middle + 1;
            }
            else
            {
                high = middle - 1;
            }
        }

        return low;
    }

    private static bool Run(IRelayCommand command)
    {
        if (!command.CanExecute(null))
        {
            return false;
        }

        command.Execute(null);
        return true;
    }
}
