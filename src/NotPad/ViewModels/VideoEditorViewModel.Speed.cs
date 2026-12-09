using System.Globalization;
using CommunityToolkit.Mvvm.Input;
using NotPad.Core.Recording.Editing;

namespace NotPad.ViewModels;

/// <summary>
/// Changing a part's speed (half speed for slow motion; 1.5, 2, 4 or 8 times as fast; eased in and out on request) and cleaning the sound up (less background noise, an even volume).
/// A sped-up part plays faster in the preview, shortens the result and its readouts, and is saved faster; its sound
/// keeps its pitch up to four times as fast and is silent past that. The sound clean-up is heard while playing, through
/// the same filters a save uses.
/// </summary>
internal sealed partial class VideoEditorViewModel
{
    internal const string SPED_UP_TITLE_FORMAT = "Sped up {0}";
    internal const string SLOW_MOTION_TITLE_FORMAT = "Slow motion {0}";
    internal const string EASED_TITLE = "Speed eased in and out";
    internal const string RAMP_DETAIL_SUFFIX = " · eased in and out";
    private const string EASE_TIP = "Glide into this clip's speed and back out of it (a smooth speed ramp), instead of jumping";
    private const string EASE_NEEDS_SPEED_TIP = "Pick a speed for this clip first; then it can ease in and out of it";
    internal const string NORMAL_SPEED_TITLE = "Normal speed";
    internal const string NOISE_TITLE = "Less background noise";
    internal const string EVEN_VOLUME_TITLE = "Even volume";
    private const string SPED_UP_DETAIL_FORMAT = "{0} · now {1}";
    private const string SILENT_DETAIL_SUFFIX = " · silent";
    private const string REMOVE_SPEED_TIP = "Play this part at normal speed again";
    private const string REMOVE_NOISE_TIP = "Keep the background noise as recorded";
    private const string REMOVE_EVEN_TIP = "Keep the volume as recorded";
    internal const string SOUND_FIX_DETAIL = "Whole recording";
    private const string SPEED_UP_TIP = "Play the selected part faster (for a boring stretch, like waiting for something to load), or slower to show off a moment";
    private const string NO_SELECTION_FOR_SPEED_TIP =
        "Select a part of the timeline first (click a part, or use Mark start and Mark end), then speed it up";
    private const string SPEED_TARGET_FORMAT = "The selection, {0} ({1}).";
    private const string SPEED_RESULT_FORMAT = "{0} makes it {1}.";
    private const string CLEAN_UP_TIP = "Make the sound clearer: less background noise, an even volume";
    private const string NO_CLEAN_UP_TIP = "This recording has no sound to clean up";
    private const string NO_CLEAN_UP_RECORDING_TIP = "A screen recording without sound has nothing to clean up";

    private static readonly IReadOnlyList<EditorChoice<double>> _speedUpChoices =
    [
        new(SpeedRange.SLOW_MOTION, "½x slow", "Slow motion: half as fast, for a moment worth seeing twice. The sound is kept, at its own pitch."),
        new(1.5, "1.5x", "A little faster: one and a half times as fast. The sound is kept, at its own pitch."),
        new(2, "2x", "Twice as fast. The sound is kept, at its own pitch."),
        new(4, "4x", "Four times as fast. The sound is kept, at its own pitch."),
        new(8, "8x", "Eight times as fast. Too quick to follow, so it plays silent."),
    ];

    /// <summary>The speeds offered for a part: slow motion, and faster.</summary>
    public IReadOnlyList<EditorChoice<double>> SpeedUpChoices => _speedUpChoices;

    /// <summary>
    /// The speed buttons of the Speed tab, the one the selected clip plays at marked, as every major editor shows the
    /// clip's current speed.
    /// </summary>
    public IReadOnlyList<SpeedChoice> ClipSpeedChoices =>
        [.. _speedUpChoices.Select(choice => new SpeedChoice(choice, SelectionSpeedFactor is { } factor && Math.Abs(factor - choice.Value) < 1e-9))];

    /// <summary>The one speed the whole selection plays at: 1 as recorded, or null with nothing selected or more than one speed in it.</summary>
    public double? SelectionSpeedFactor
    {
        get
        {
            if (SelectionRange is not { } range)
            {
                return null;
            }

            var speeds = SelectedSpeeds().ToList();
            return speeds.Count switch
            {
                0 => 1,
                1 when speeds[0].Range.StartMs <= range.StartMs && speeds[0].Range.EndMs >= range.EndMs => speeds[0].Factor,
                _ => null
            };
        }
    }

    /// <summary>
    /// The selected clip's "Ease in and out": true when its speed glides in and out (a speed ramp) rather than jumps.
    /// Ticking it eases the clip's speed at once, as one undo step and one row in Changes; a new speed for the clip keeps
    /// it eased.
    /// </summary>
    public bool SelectionSpeedEased
    {
        get => SelectedSpeeds().Any(speed => speed.Ramp);
        set
        {
            if (value != SelectionSpeedEased && CanEaseSpeed && SelectionRange is { } range)
            {
                Apply(value ? EASED_TITLE : Removing(EASED_TITLE), edits => edits.WithSpeedRamp(range.StartMs, range.EndMs, value));
            }

            // A refused change (nothing sped up, or saving) must put the box back as it was.
            OnPropertyChanged(nameof(SelectionSpeedEased));
        }
    }

    /// <summary>Easing is offered once part of the selection plays at another speed.</summary>
    public bool CanEaseSpeed => !IsSaving && SelectionIsSpedUp;

    public string EaseSpeedToolTip => SelectionIsSpedUp ? EASE_TIP : EASE_NEEDS_SPEED_TIP;

    public bool CanSpeedUp => !IsSaving && HasSelection;

    public string SpeedUpToolTip => HasSelection ? SPEED_UP_TIP : NO_SELECTION_FOR_SPEED_TIP;

    /// <summary>"The selection, 0:02.0 – 0:06.0 (4.0 s)." over the speed choices.</summary>
    public string SpeedUpTargetText => HasSelection
        ? string.Format(CultureInfo.CurrentCulture, SPEED_TARGET_FORMAT, Range(Edits, SelectionRange!.Value.StartMs, SelectionRange!.Value.EndMs), FormatLength(SelectionRange!.Value.EndMs - SelectionRange!.Value.StartMs))
        : NO_SELECTION_FOR_SPEED_TIP;

    /// <summary>True when part of the selection plays faster, so it can be put back to normal speed.</summary>
    public bool SelectionIsSpedUp =>
        HasSelection && Edits is { } edits && edits.SpedUp.Any(speed => speed.Range.StartMs < SelectionRange!.Value.EndMs && SelectionRange!.Value.StartMs < speed.Range.EndMs);

    /// <summary>Where the result plays faster, for the timeline to show.</summary>
    public IReadOnlyList<SpeedRange> SpedUpRanges => Edits?.SpedUp ?? [];

    /// <summary>True when the recording has sound a save can clean up: an MP4 whose sound has been found.</summary>
    public bool CanCleanUpSound => !IsSaving && IsVideoSource && CanMute;

    public string CleanUpSoundToolTip => CanCleanUpSound ? CLEAN_UP_TIP : IsVideoSource ? NO_CLEAN_UP_TIP : NO_CLEAN_UP_RECORDING_TIP;

    /// <summary>True once the saved sound will be cleaned up in some way, so the button shows it.</summary>
    public bool IsSoundCleanedUp => Edits is { Sound.IsEmpty: false };

    /// <summary>Takes steady background noise down when saved; one undo step either way.</summary>
    public bool ReduceNoise
    {
        get => Edits?.Sound.ReduceNoise ?? false;
        set => SetSoundCleanup(Edits is { } edits ? edits.Sound with { ReduceNoise = value } : null, NOISE_TITLE, value);
    }

    /// <summary>Evens the volume out when saved; one undo step either way.</summary>
    public bool EvenVolume
    {
        get => Edits?.Sound.EvenVolume ?? false;
        set => SetSoundCleanup(Edits is { } edits ? edits.Sound with { EvenVolume = value } : null, EVEN_VOLUME_TITLE, value);
    }

    /// <summary>Plays the selection <paramref name="factor"/> times faster: one undo step, one row in Changes.</summary>
    [RelayCommand(CanExecute = nameof(CanSpeedUpBy))]
    private void SpeedUpSelection(double factor)
    {
        if (!HasSelection)
        {
            return;
        }

        var (start, end) = (SelectionRange!.Value.StartMs, SelectionRange!.Value.EndMs);
        var ramp = SelectionSpeedEased;
        Apply(SpeedTitle(factor), edits => edits.SpeedUp(start, end, factor, ramp));
    }

    /// <summary>Plays the selection as recorded again.</summary>
    [RelayCommand(CanExecute = nameof(CanNormalSpeed))]
    private void NormalSpeedSelection()
    {
        if (HasSelection)
        {
            var (start, end) = (SelectionRange!.Value.StartMs, SelectionRange!.Value.EndMs);
            Apply(NORMAL_SPEED_TITLE, edits => edits.NormalSpeed(start, end));
        }
    }

    /// <summary>The lane menu's Speed up: the selection the menu was opened in, or the part under the pointer.</summary>
    [RelayCommand(CanExecute = nameof(CanSpeedUpHere))]
    private void SpeedUpHere(double factor)
    {
        if (MenuPart() is { } part)
        {
            var ramp = Edits is { } edits && edits.SpedUp.Any(speed => speed.Ramp && speed.Range.StartMs < part.EndMs && part.StartMs < speed.Range.EndMs);
            Apply(SpeedTitle(factor), current => current.SpeedUp(part.StartMs, part.EndMs, factor, ramp));
        }
    }

    /// <summary>"Sped up 4x", or "Slow motion 0.5x": what a speed is called in Changes and the history.</summary>
    internal static string SpeedTitle(double factor) =>
        string.Format(CultureInfo.CurrentCulture, factor < 1 ? SLOW_MOTION_TITLE_FORMAT : SPED_UP_TITLE_FORMAT, SpeedRange.Label(factor));

    /// <summary>True when the lane menu was opened over a kept part that plays faster, so it offers normal speed again.</summary>
    public bool MenuOnSpedUp => MenuSpeed() != null;

    /// <summary>The lane menu's Back to normal speed: the whole sped-up stretch under the pointer plays as recorded again.</summary>
    [RelayCommand(CanExecute = nameof(CanNormalSpeedHere))]
    private void NormalSpeedHere()
    {
        if (MenuSpeed() is { } speed)
        {
            Apply(NORMAL_SPEED_TITLE, edits => edits.NormalSpeed(speed.Range.StartMs, speed.Range.EndMs));
        }
    }

    private bool CanNormalSpeedHere() => !IsSaving && MenuSpeed() != null;

    /// <summary>The speed changes touching the selection.</summary>
    private IEnumerable<SpeedRange> SelectedSpeeds() =>
        SelectionRange is { } range && Edits is { } edits
            ? edits.SpedUp.Where(speed => speed.Range.StartMs < range.EndMs && range.StartMs < speed.Range.EndMs)
            : [];

    /// <summary>The sped-up stretch the lane menu was opened over, or null over a part at normal speed or a cut.</summary>
    private SpeedRange? MenuSpeed()
    {
        if (Edits is not { } edits || MenuMs is not { } ms || MenuOnCut)
        {
            return null;
        }

        foreach (var speed in edits.SpedUp)
        {
            if (speed.Range.Contains(ms))
            {
                return speed;
            }
        }

        return null;
    }

    private bool CanSpeedUpBy(double factor) => CanSpeedUp && SpeedRange.IsOffered(factor);

    private bool CanNormalSpeed() => !IsSaving && SelectionIsSpedUp;

    private bool CanSpeedUpHere(double factor) => CanEditPartHere() && SpeedRange.IsOffered(factor);

    /// <summary>"4.0 s → 1.0 s" in words for the speed choices: what the chosen speed does to the selection.</summary>
    public static string SpeedResultText(long lengthMs, double factor) =>
        string.Format(CultureInfo.CurrentCulture, SPEED_RESULT_FORMAT, SpeedRange.Label(factor), FormatLength((long)Math.Round(lengthMs / factor)));

    private void SetSoundCleanup(SoundCleanup? sound, string title, bool on)
    {
        if (sound != null && Edits is { } edits && edits.Sound != sound)
        {
            Apply(on ? title : Removing(title), current => current.WithSound(sound));
        }

        // A refused change (while saving) must put the box back as it was.
        OnPropertyChanged(nameof(ReduceNoise));
        OnPropertyChanged(nameof(EvenVolume));
    }

    /// <summary>The sped-up parts and the sound clean-up as Changes lists them.</summary>
    private static IEnumerable<EditorChange> ToSpeedAndSoundChanges(EditDecisionList edits)
    {
        foreach (var speed in edits.SpedUp)
        {
            var (start, end) = (speed.Range.StartMs, speed.Range.EndMs);
            var detail = string.Format(
                CultureInfo.CurrentCulture, SPED_UP_DETAIL_FORMAT, Range(edits, start, end), FormatLength(ResultLengthOf(edits, speed.Range)))
                + RemovedSuffix(edits, speed.Range);
            yield return new EditorChange(
                EditorChangeKind.SpedUp,
                start,
                end,
                SpeedTitle(speed.Factor),
                (SpeedRange.KeepsSound(speed.Factor) ? detail : detail + SILENT_DETAIL_SUFFIX) + (speed.Ramp ? RAMP_DETAIL_SUFFIX : string.Empty),
                REMOVE_SPEED_TIP);
        }

        if (edits.Sound.ReduceNoise)
        {
            yield return new EditorChange(EditorChangeKind.NoiseReduced, 0, edits.SourceDurationMs, NOISE_TITLE, SOUND_FIX_DETAIL, REMOVE_NOISE_TIP);
        }

        if (edits.Sound.EvenVolume)
        {
            yield return new EditorChange(EditorChangeKind.VolumeEvened, 0, edits.SourceDurationMs, EVEN_VOLUME_TITLE, SOUND_FIX_DETAIL, REMOVE_EVEN_TIP);
        }
    }

    /// <summary>Takes back a sped-up part or a sound clean-up from Changes, or returns false when it is neither.</summary>
    private bool RemoveSpeedOrSoundChange(EditorChange change)
    {
        Func<EditDecisionList, EditDecisionList>? operation = change.Kind switch
        {
            EditorChangeKind.SpedUp => edits => edits.NormalSpeed(change.StartMs, change.EndMs),
            EditorChangeKind.NoiseReduced => edits => edits.WithSound(edits.Sound with { ReduceNoise = false }),
            EditorChangeKind.VolumeEvened => edits => edits.WithSound(edits.Sound with { EvenVolume = false }),
            _ => null
        };
        if (operation == null)
        {
            return false;
        }

        Apply(Removing(change.Title), operation);
        return true;
    }

    private void RaiseSpeedAndSoundChanged()
    {
        OnPropertyChanged(nameof(CanSpeedUp));
        OnPropertyChanged(nameof(SpeedUpToolTip));
        OnPropertyChanged(nameof(SpeedUpTargetText));
        OnPropertyChanged(nameof(SelectionIsSpedUp));
        OnPropertyChanged(nameof(SelectionSpeedEased));
        OnPropertyChanged(nameof(SelectionSpeedFactor));
        OnPropertyChanged(nameof(ClipSpeedChoices));
        OnPropertyChanged(nameof(CanEaseSpeed));
        OnPropertyChanged(nameof(EaseSpeedToolTip));
        OnPropertyChanged(nameof(SpedUpRanges));
        OnPropertyChanged(nameof(CanCleanUpSound));
        OnPropertyChanged(nameof(CleanUpSoundToolTip));
        OnPropertyChanged(nameof(IsSoundCleanedUp));
        OnPropertyChanged(nameof(ReduceNoise));
        OnPropertyChanged(nameof(EvenVolume));
        OnPropertyChanged(nameof(SoundPageHelpText));
        RaiseVolumeChanged();
        RaiseEffectsChanged();
        RaiseMusicChanged();
        RaiseVoicesChanged();
        SpeedUpSelectionCommand.NotifyCanExecuteChanged();
        NormalSpeedSelectionCommand.NotifyCanExecuteChanged();
        SpeedUpHereCommand.NotifyCanExecuteChanged();
    }

    /// <summary>The speed the clock runs at for <paramref name="sourceMs"/>: the speed chosen, times the part's own.</summary>
    private double ClockSpeedAt(long sourceMs) => SelectedSpeed.Value * (Edits?.SpeedAt(sourceMs) ?? 1);

}

/// <summary>One speed button of the Speed tab: the speed, and whether the selected clip plays at it now.</summary>
internal sealed record SpeedChoice(EditorChoice<double> Choice, bool IsCurrent)
{
    private const string CURRENT_SUFFIX = " This clip plays at this speed now.";

    public double Value => Choice.Value;

    public string Label => Choice.Label;

    public string Description => IsCurrent ? Choice.Description + CURRENT_SUFFIX : Choice.Description;
}
