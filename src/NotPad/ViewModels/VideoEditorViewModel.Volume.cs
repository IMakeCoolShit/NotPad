using System.Globalization;
using CommunityToolkit.Mvvm.Input;
using NotPad.Core.Recording.Editing;
using NotPad.Core.Recording.Editing.Sound;

namespace NotPad.ViewModels;

/// <summary>
/// The Sound page's volume and sound fades: a part (the selection) or the whole recording made louder or quieter, and
/// the sound faded in or out at the edges of the part under the playhead. Both are heard while playing and saved.
/// </summary>
internal sealed partial class VideoEditorViewModel
{
    internal const string VOLUME_TITLE = "Changed the volume";
    internal const string LOUDER_TITLE = "Louder";
    internal const string QUIETER_TITLE = "Quieter";
    internal const string VOLUME_RESET_TITLE = "Volume as recorded";
    internal const string SOUND_FADE_IN_TITLE = "Sound fades in";
    internal const string SOUND_FADE_OUT_TITLE = "Sound fades out";
    internal const string VOLUME_CHANGE_TITLE_FORMAT = "Volume {0}";
    private const string SOUND_PAGE_HELP = "Select a part on the timeline to change just that part, or nothing to change the whole recording.";
    private const string SOUND_PAGE_NO_SOUND_HELP = "This recording has no sound, so there is nothing to change here.";
    private const string VOLUME_TARGET_WHOLE = "Changes the whole recording.";
    private const string VOLUME_TARGET_FORMAT = "Changes the selection, {0}.";
    private const string VOLUME_MIXED = "Mixed";
    private const string VOLUME_TEXT_FORMAT = "{0:0}%  ({1})";
    private const string DECIBELS_FORMAT = "{0:+0.0;-0.0;0} dB";
    private const string SILENT_TEXT = "silent";
    private const string FADE_PART_FORMAT = "The part under the playhead, {0}.";
    private const string FADE_NO_PART = "Move the playhead onto a kept part to fade its sound.";
    private const string FADE_DETAIL_FORMAT = "{0} · over {1}";
    private const string REMOVE_VOLUME_TIP = "Play this part at the volume it was recorded at";
    private const string REMOVE_FADE_TIP = "Take the sound fade away";
    private const string PERCENT_FORMAT = "{0:0}%";
    private const string FADE_IN_OFF = "Fade in at the start: off";
    private const string FADE_OUT_OFF = "Fade out at the end: off";
    private const string FADE_IN_ON_FORMAT = "Fade in at the start: {0}";
    private const string FADE_OUT_ON_FORMAT = "Fade out at the end: {0}";
    private const double PERCENT = 100;

    private static readonly IReadOnlyList<EditorChoice<long>> _soundFadeLengths =
    [
        new(500, "½ s", "A quick fade"),
        new(1_000, "1 s", "A gentle fade"),
        new(2_000, "2 s", "A slow fade"),
        new(4_000, "4 s", "A very slow fade"),
    ];

    private TimeRange? _fadePart;

    /// <summary>One line at the top of the Sound page.</summary>
    public string SoundPageHelpText => HasRecording && !CanMute && _soundOutcome != null ? SOUND_PAGE_NO_SOUND_HELP : SOUND_PAGE_HELP;

    /// <summary>True when the volume and fades can be changed: there is an edit, it is not saving, and there may be sound.</summary>
    public bool CanShapeSound => !IsSaving && Edits != null && _soundOutcome != AudioPeaksOutcome.NoAudio;

    /// <summary>What the volume controls act on: the selection, or the whole recording.</summary>
    public string VolumeTargetText => HasSelection
        ? string.Format(CultureInfo.CurrentCulture, VOLUME_TARGET_FORMAT, Range(Edits, SelectionRange!.Value.StartMs, SelectionRange!.Value.EndMs))
        : VOLUME_TARGET_WHOLE;

    /// <summary>
    /// The volume of what the controls act on, as a percentage of the recording (0 to 400); dragging the slider sets it,
    /// one undo step per drag.
    /// </summary>
    public double PartVolumePercent
    {
        get => Edits is { } edits ? Math.Round(edits.VolumeAt(VolumeTarget().StartMs) * PERCENT) : PERCENT;
        set
        {
            if (Edits == null || !CanShapeSound || Math.Abs(value - PartVolumePercent) < 0.5)
            {
                return;
            }

            var target = VolumeTarget();
            var gain = SoundShaping.Clamp(value / PERCENT);
            Apply(VOLUME_TITLE, edits => edits.SetVolume(target.StartMs, target.EndMs, gain), mergeWithLast: true);
        }
    }

    /// <summary>"120%  (+1.6 dB)" beside the slider; "Mixed" when the selection holds more than one volume.</summary>
    public string PartVolumeText
    {
        get
        {
            if (Edits is not { } edits)
            {
                return string.Empty;
            }

            var target = VolumeTarget();
            var gain = edits.VolumeAt(target.StartMs);
            if (edits.Volumes.Any(volume => volume.Range.StartMs < target.EndMs && target.StartMs < volume.Range.EndMs
                && (volume.Range.StartMs > target.StartMs || volume.Range.EndMs < target.EndMs)))
            {
                return VOLUME_MIXED;
            }

            var decibels = gain <= 0 ? SILENT_TEXT : string.Format(CultureInfo.CurrentCulture, DECIBELS_FORMAT, SoundShaping.ToDecibels(gain));
            return string.Format(CultureInfo.CurrentCulture, VOLUME_TEXT_FORMAT, gain * PERCENT, decibels);
        }
    }

    /// <summary>The lengths a sound fade can be.</summary>
    public IReadOnlyList<EditorChoice<long>> SoundFadeLengths => _soundFadeLengths;

    /// <summary>The part whose sound the fade buttons fade, in words; or how to pick one.</summary>
    public string SoundFadePartText => FadePart() is { } part
        ? string.Format(CultureInfo.CurrentCulture, FADE_PART_FORMAT, Range(Edits, part.StartMs, part.EndMs))
        : FADE_NO_PART;

    /// <summary>True when the part under the playhead fades its sound in.</summary>
    public bool PartFadesIn => FadePart() is { } part && Edits?.PartFadeAt(part.StartMs, FadeEdge.In) != null;

    /// <summary>True when the part under the playhead fades its sound out.</summary>
    public bool PartFadesOut => FadePart() is { } part && Edits?.PartFadeAt(part.EndMs, FadeEdge.Out) != null;

    /// <summary>"Fade in at the start: 1.0 s", or "off", over the fade-in lengths.</summary>
    public string SoundFadeInText => FadePart() is { } part && Edits?.PartFadeAt(part.StartMs, FadeEdge.In) is { } fade
        ? string.Format(CultureInfo.CurrentCulture, FADE_IN_ON_FORMAT, FormatLength(fade.LengthMs))
        : FADE_IN_OFF;

    /// <summary>"Fade out at the end: 1.0 s", or "off", over the fade-out lengths.</summary>
    public string SoundFadeOutText => FadePart() is { } part && Edits?.PartFadeAt(part.EndMs, FadeEdge.Out) is { } fade
        ? string.Format(CultureInfo.CurrentCulture, FADE_OUT_ON_FORMAT, FormatLength(fade.LengthMs))
        : FADE_OUT_OFF;

    /// <summary>Makes what the controls act on 3 dB louder.</summary>
    [RelayCommand(CanExecute = nameof(CanShapeSound))]
    private void Louder() => StepVolume(SoundShaping.STEP_DB, LOUDER_TITLE);

    /// <summary>Makes what the controls act on 3 dB quieter.</summary>
    [RelayCommand(CanExecute = nameof(CanShapeSound))]
    private void Quieter() => StepVolume(-SoundShaping.STEP_DB, QUIETER_TITLE);

    /// <summary>Plays what the controls act on at the volume it was recorded at again.</summary>
    [RelayCommand(CanExecute = nameof(CanShapeSound))]
    private void ResetVolume()
    {
        var target = VolumeTarget();
        Apply(VOLUME_RESET_TITLE, edits => edits.SetVolume(target.StartMs, target.EndMs, 1));
    }

    /// <summary>Fades the sound in at the start of the part under the playhead, over <paramref name="lengthMs"/>; again takes it away.</summary>
    [RelayCommand(CanExecute = nameof(CanShapeSound))]
    private void FadeSoundIn(long lengthMs) => ToggleFade(FadeEdge.In, lengthMs);

    /// <summary>Fades the sound out at the end of the part under the playhead, over <paramref name="lengthMs"/>; again takes it away.</summary>
    [RelayCommand(CanExecute = nameof(CanShapeSound))]
    private void FadeSoundOut(long lengthMs) => ToggleFade(FadeEdge.Out, lengthMs);

    /// <summary>A sound fade handle dragged on the sound lane: that edge's fade is now <paramref name="lengthMs"/> long (0 removes it).</summary>
    internal void SetPartFade(long edgeMs, FadeEdge edge, long lengthMs) =>
        Apply(edge == FadeEdge.In ? SOUND_FADE_IN_TITLE : SOUND_FADE_OUT_TITLE, edits => edits.WithPartFade(edgeMs, edge, lengthMs), mergeWithLast: true);

    /// <summary>The volume line dragged on the sound lane: <paramref name="part"/> now plays at <paramref name="gain"/>.</summary>
    internal void SetPartVolume(TimeRange part, double gain) =>
        Apply(VOLUME_TITLE, edits => edits.SetVolume(part.StartMs, part.EndMs, gain), mergeWithLast: true);

    private void StepVolume(double decibels, string title)
    {
        if (Edits is not { } current)
        {
            return;
        }

        var target = VolumeTarget();
        var gain = current.VolumeAt(target.StartMs);
        var next = gain <= 0 ? (decibels > 0 ? SoundShaping.FromDecibels(-24) : 0) : gain * SoundShaping.FromDecibels(decibels);
        if (Math.Abs(next - 1) < 0.02)
        {
            next = 1;
        }

        Apply(title, edits => edits.SetVolume(target.StartMs, target.EndMs, next));
    }

    private void ToggleFade(FadeEdge edge, long lengthMs)
    {
        if (FadePart() is not { } part || Edits is not { } edits)
        {
            return;
        }

        var edgeMs = edge == FadeEdge.In ? part.StartMs : part.EndMs;
        var existing = edits.PartFadeAt(edgeMs, edge);
        var length = existing is { } fade && Math.Abs(fade.LengthMs - lengthMs) < 10 ? 0 : Math.Max(lengthMs, SoundShaping.MIN_FADE_MS);
        var title = edge == FadeEdge.In ? SOUND_FADE_IN_TITLE : SOUND_FADE_OUT_TITLE;
        Apply(length == 0 ? Removing(title) : title, current => current.WithPartFade(edgeMs, edge, length));
    }

    /// <summary>The selection, or the whole recording without one.</summary>
    private TimeRange VolumeTarget() =>
        HasSelection ? new TimeRange(SelectionRange!.Value.StartMs, SelectionRange!.Value.EndMs) : new TimeRange(0, Edits?.SourceDurationMs ?? 0);

    /// <summary>The part the fade buttons act on: the one the selection starts in, else the one under the playhead.</summary>
    private TimeRange? FadePart()
    {
        if (Edits is not { } edits)
        {
            return null;
        }

        var at = HasSelection ? SelectionRange!.Value.StartMs : (long)PositionMs;
        foreach (var segment in edits.Segments)
        {
            if (segment.Contains(at))
            {
                return segment;
            }
        }

        return null;
    }

    /// <summary>The volumes and sound fades as Changes lists them.</summary>
    private static IEnumerable<EditorChange> ToVolumeChanges(EditDecisionList edits)
    {
        foreach (var volume in edits.Volumes)
        {
            var (start, end) = (volume.Range.StartMs, volume.Range.EndMs);
            var percent = string.Format(CultureInfo.CurrentCulture, PERCENT_FORMAT, volume.Gain * PERCENT);
            yield return new EditorChange(
                EditorChangeKind.Volume,
                start,
                end,
                string.Format(CultureInfo.CurrentCulture, VOLUME_CHANGE_TITLE_FORMAT, percent),
                Detail(edits, start, end) + RemovedSuffix(edits, volume.Range),
                REMOVE_VOLUME_TIP);
        }

        foreach (var fade in edits.PartFades)
        {
            var (start, end) = fade.Edge == FadeEdge.In ? (fade.EdgeMs, fade.EdgeMs + fade.LengthMs) : (fade.EdgeMs - fade.LengthMs, fade.EdgeMs);
            yield return new EditorChange(
                fade.Edge == FadeEdge.In ? EditorChangeKind.SoundFadeIn : EditorChangeKind.SoundFadeOut,
                start,
                end,
                fade.Edge == FadeEdge.In ? SOUND_FADE_IN_TITLE : SOUND_FADE_OUT_TITLE,
                string.Format(CultureInfo.CurrentCulture, FADE_DETAIL_FORMAT, Range(edits, start, end), FormatLength(fade.LengthMs)),
                REMOVE_FADE_TIP);
        }
    }

    /// <summary>Takes back a volume or a sound fade from Changes, or returns false when it is neither.</summary>
    private bool RemoveVolumeChange(EditorChange change)
    {
        Func<EditDecisionList, EditDecisionList>? operation = change.Kind switch
        {
            EditorChangeKind.Volume => edits => edits.SetVolume(change.StartMs, change.EndMs, 1),
            EditorChangeKind.SoundFadeIn => edits => edits.WithPartFade(change.StartMs, FadeEdge.In, 0),
            EditorChangeKind.SoundFadeOut => edits => edits.WithPartFade(change.EndMs, FadeEdge.Out, 0),
            _ => null
        };
        if (operation == null)
        {
            return false;
        }

        Apply(Removing(change.Title), operation);
        return true;
    }

    /// <summary>The volume page's words and values follow the edit, the selection and the playhead's part.</summary>
    private void RaiseVolumeChanged()
    {
        _fadePart = FadePart();
        OnPropertyChanged(nameof(CanShapeSound));
        OnPropertyChanged(nameof(VolumeTargetText));
        OnPropertyChanged(nameof(PartVolumePercent));
        OnPropertyChanged(nameof(PartVolumeText));
        OnPropertyChanged(nameof(SoundFadePartText));
        OnPropertyChanged(nameof(PartFadesIn));
        OnPropertyChanged(nameof(PartFadesOut));
        OnPropertyChanged(nameof(SoundFadeInText));
        OnPropertyChanged(nameof(SoundFadeOutText));
        LouderCommand.NotifyCanExecuteChanged();
        QuieterCommand.NotifyCanExecuteChanged();
        ResetVolumeCommand.NotifyCanExecuteChanged();
        FadeSoundInCommand.NotifyCanExecuteChanged();
        FadeSoundOutCommand.NotifyCanExecuteChanged();
        RaiseArrangeChanged();
    }

    /// <summary>The playhead moved: the fade words follow only when it crossed into another part.</summary>
    private void RefreshFadePart()
    {
        if (FadePart() != _fadePart)
        {
            RaiseVolumeChanged();
        }
    }
}
