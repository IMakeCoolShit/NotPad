using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using NotPad.Converters;
using NotPad.Core.Recording.Editing;
using NotPad.Core.Recording.Editing.Sound;

namespace NotPad.ViewModels;

/// <summary>
/// Editing the sound of an MP4: muting a part (the picture stays, the sound goes quiet) and finding the quiet parts, the
/// pauses of a screen recording, to remove them all at once or one by one. Every change shows in the Changes panel.
/// </summary>
/// <remarks>
/// Both need sound: a .nxrec has none, and a silent MP4 none either; the buttons then stay off and say why. The quiet
/// parts are worked out from the waveform the sound lane already drew, so finding them reads nothing more from disk.
/// </remarks>
internal sealed partial class VideoEditorViewModel
{
    internal const string MUTE_PART_TEXT = "Mute part";
    internal const string UNMUTE_PART_TEXT = "Unmute part";
    private const string MUTE_PART_TIP = "Silence the sound of the selected part in the saved video; the picture stays";
    private const string UNMUTE_PART_TIP_FORMAT = "Turn the sound back on for {0}";
    private const string MUTE_NOTHING_SELECTED_TIP = "Select a part first (click a part, or use Mark start and Mark end), then press Mute part";
    private const string NO_SOUND_EDIT_TIP = "This recording has no sound to edit";
    private const string SOUND_STILL_LOADING_TIP = "The sound is still being read; this works once it is";
    private const string MUTED_FORMAT = "Muted {0}";
    private const string UNMUTED_FORMAT = "Sound back on {0}";
    private const string FIND_QUIET_TIP = "Find the stretches where nothing is heard, like pauses in a screen recording, and remove them";
    private const string QUIET_NEEDS_WAVEFORM_TIP = "The sound could not be read, so its quiet parts cannot be found";
    private const string QUIET_FOUND_ONE_TEXT = "Found 1 quiet part · {0}";
    private const string QUIET_FOUND_FORMAT = "Found {0} quiet parts · {1} in all";
    private const string QUIET_NONE_FORMAT = "No quiet parts longer than {0} were found. Try a shorter length, or a louder level.";
    private const string REMOVE_ONE_QUIET_TEXT = "Remove the quiet part";
    private const string REMOVE_ALL_QUIET_FORMAT = "Remove all {0} quiet parts";
    private const string REMOVED_QUIET_ONE_FORMAT = "Removed quiet part {0}";
    private const string REMOVED_QUIET_ALL_FORMAT = "Removed {0} quiet parts ({1})";

    /// <summary>The levels "Quieter than" offers, in decibels below the loudest a file can hold.</summary>
    private static readonly IReadOnlyList<QuietLevelOption> _quietLevels =
    [
        new(-50, "Almost silent", "Only near-total silence counts as quiet"),
        new(-40, "Very quiet", "Pauses with a little background hum count as quiet (recommended)"),
        new(-30, "Quiet", "Soft background noise counts as quiet too; may catch very soft speech"),
    ];

    /// <summary>The lengths "Longer than" offers.</summary>
    private static readonly IReadOnlyList<QuietLengthOption> _quietLengths =
    [
        new(500, "Half a second", "half a second"),
        new(1_000, "1 second", "1 second"),
        new(2_000, "2 seconds", "2 seconds"),
        new(3_000, "3 seconds", "3 seconds"),
        new(5_000, "5 seconds", "5 seconds"),
    ];

    private IReadOnlyList<EditorQuietPart> _quietParts = [];

    /// <summary>"Quieter than": how quiet a stretch must be to count; "Very quiet" to start with.</summary>
    [ObservableProperty]
    public partial QuietLevelOption SelectedQuietLevel { get; set; } = _quietLevels[1];

    /// <summary>"Longer than": how long a stretch must stay quiet to count; a second to start with.</summary>
    [ObservableProperty]
    public partial QuietLengthOption SelectedQuietLength { get; set; } = _quietLengths[1];

    /// <summary>True while the quiet parts are shown on the sound lane: from Find quiet parts until they are hidden.</summary>
    [ObservableProperty]
    public partial bool IsQuietShown { get; set; }

    public IReadOnlyList<QuietLevelOption> QuietLevels => _quietLevels;

    public IReadOnlyList<QuietLengthOption> QuietLengths => _quietLengths;

    /// <summary>The quiet parts found with the current settings, in time order; empty while they are not shown.</summary>
    public IReadOnlyList<EditorQuietPart> QuietParts => _quietParts;

    /// <summary>The quiet parts as ranges, for the sound lane to mark.</summary>
    public IReadOnlyList<TimeRange> QuietRanges => [.. _quietParts.Select(part => part.Range)];

    public bool HasQuietParts => _quietParts.Count > 0;

    /// <summary>"Found 5 quiet parts · 12.3 s in all", or that none were found and what to try.</summary>
    public string QuietSummaryText =>
        _quietParts.Count == 1 ? string.Format(CultureInfo.CurrentCulture, QUIET_FOUND_ONE_TEXT, FormatLength(_quietParts[0].Range.LengthMs))
        : _quietParts.Count > 1 ? string.Format(CultureInfo.CurrentCulture, QUIET_FOUND_FORMAT, _quietParts.Count, FormatLength(QuietTotalMs()))
        : string.Format(CultureInfo.CurrentCulture, QUIET_NONE_FORMAT, SelectedQuietLength.Phrase);

    /// <summary>"Remove all 5 quiet parts", or "Remove the quiet part" when there is one.</summary>
    public string RemoveAllQuietText => _quietParts.Count == 1
        ? REMOVE_ONE_QUIET_TEXT
        : string.Format(CultureInfo.CurrentCulture, REMOVE_ALL_QUIET_FORMAT, _quietParts.Count);

    /// <summary>True when the recording has sound to edit: an MP4 whose sound was read, or plays though it could not be drawn.</summary>
    public bool HasSoundToEdit => SoundPeaks != null || CanMute;

    /// <summary>The quiet parts can be looked for once the waveform has been read.</summary>
    public bool CanFindQuiet => HasRecording && !IsSaving && SoundPeaks != null;

    public string FindQuietToolTip =>
        CanFindQuiet ? FIND_QUIET_TIP
        : IsSoundLoading ? SOUND_STILL_LOADING_TIP
        : CanMute ? QUIET_NEEDS_WAVEFORM_TIP
        : NO_SOUND_EDIT_TIP;

    /// <summary>Where the sound is muted, for the sound lane to draw flat and hatched.</summary>
    public IReadOnlyList<TimeRange> MutedRanges => Edits?.Muted ?? [];

    /// <summary>"Unmute part" when what it acts on is already muted, otherwise "Mute part".</summary>
    public string MutePartText => MutePartTarget() is { Unmute: true } ? UNMUTE_PART_TEXT : MUTE_PART_TEXT;

    /// <summary>What Mute part does, or why it is off.</summary>
    public string MutePartToolTip =>
        !HasSoundToEdit ? (IsSoundLoading ? SOUND_STILL_LOADING_TIP : NO_SOUND_EDIT_TIP)
        : MutePartTarget() is not { } target ? MUTE_NOTHING_SELECTED_TIP
        : target.Unmute ? string.Format(CultureInfo.CurrentCulture, UNMUTE_PART_TIP_FORMAT, Range(target.Range.StartMs, target.Range.EndMs))
        : MUTE_PART_TIP;

    /// <summary>True when the lane menu was opened over a muted stretch, so it offers to turn the sound back on.</summary>
    public bool MenuOnMuted => Edits is { } edits && MenuMs is { } ms && edits.MutedRangeAt(ms) != null;

    /// <summary>True when the lane menu offers "Mute this part": there is sound, and the menu is on a kept, unmuted part.</summary>
    public bool MenuOffersMute => HasSoundToEdit && !MenuOnMuted && !MenuOnCut;

    /// <summary>
    /// Mutes the selected part, or turns its sound back on when all of it is muted already; with nothing selected and the
    /// playhead on a muted stretch, turns that stretch's sound back on. Undo takes it back either way.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanMutePart))]
    private void MutePart()
    {
        if (MutePartTarget() is { } target)
        {
            SetMuted(target.Range, mute: !target.Unmute);
        }
    }

    /// <summary>From the lane menu: mutes the selection or the part under the pointer.</summary>
    [RelayCommand(CanExecute = nameof(CanMuteHere))]
    private void MuteHere()
    {
        if (MenuPart() is { } part)
        {
            SetMuted(part, mute: true);
        }
    }

    /// <summary>From the lane menu: turns the sound back on for the muted stretch under the pointer.</summary>
    [RelayCommand(CanExecute = nameof(CanUnmuteHere))]
    private void UnmuteHere()
    {
        if (Edits is { } edits && MenuMs is { } ms && edits.MutedRangeAt(ms) is { } muted)
        {
            SetMuted(muted, mute: false);
        }
    }

    /// <summary>Find quiet parts: shows them on the sound lane, with the settings last used.</summary>
    [RelayCommand(CanExecute = nameof(CanFindQuiet))]
    private void FindQuietParts() => IsQuietShown = true;

    [RelayCommand]
    private void HideQuietParts() => IsQuietShown = false;

    /// <summary>Removes every quiet part found, as one step Undo can take back.</summary>
    [RelayCommand(CanExecute = nameof(CanRemoveQuiet))]
    private void RemoveAllQuietParts()
    {
        var parts = _quietParts;
        if (parts.Count == 0)
        {
            return;
        }

        var title = parts.Count == 1
            ? string.Format(CultureInfo.CurrentCulture, REMOVED_QUIET_ONE_FORMAT, Range(parts[0].Range.StartMs, parts[0].Range.EndMs))
            : string.Format(CultureInfo.CurrentCulture, REMOVED_QUIET_ALL_FORMAT, parts.Count, FormatLength(QuietTotalMs()));
        if (Apply(title, edits => parts.Aggregate(edits, (next, part) => next.Cut(part.Range.StartMs, part.Range.EndMs))))
        {
            ClearMarks();
        }
    }

    /// <summary>Removes one quiet part, as one step Undo can take back.</summary>
    [RelayCommand]
    private void RemoveQuietPart(EditorQuietPart? part)
    {
        if (part != null && CanRemoveQuiet())
        {
            Apply(string.Format(CultureInfo.CurrentCulture, REMOVED_QUIET_ONE_FORMAT, Range(part.Range.StartMs, part.Range.EndMs)),
                edits => edits.Cut(part.Range.StartMs, part.Range.EndMs));
        }
    }

    /// <summary>Moves the playhead to a quiet part, to hear what is around it.</summary>
    [RelayCommand]
    private void JumpToQuietPart(EditorQuietPart? part)
    {
        if (part != null)
        {
            JumpTo(part.Range.StartMs);
        }
    }

    private bool CanMutePart() => !IsSaving && HasSoundToEdit && MutePartTarget() != null;

    private bool CanMuteHere() => !IsSaving && HasSoundToEdit && !MenuOnMuted && MenuPart() != null;

    private bool CanUnmuteHere() => !IsSaving && MenuOnMuted;

    private bool CanRemoveQuiet() => !IsSaving && _quietParts.Count > 0;

    private long QuietTotalMs() => _quietParts.Sum(part => part.Range.LengthMs);

    /// <summary>
    /// What Mute part acts on: the selection (to turn back on when all of it is muted), else the muted stretch under the
    /// playhead; null when there is neither.
    /// </summary>
    private (TimeRange Range, bool Unmute)? MutePartTarget()
    {
        if (Edits is not { } edits)
        {
            return null;
        }

        if (HasSelection)
        {
            return (new TimeRange(SelectionRange!.Value.StartMs, SelectionRange!.Value.EndMs), edits.IsMuted(SelectionRange!.Value.StartMs, SelectionRange!.Value.EndMs));
        }

        return edits.MutedRangeAt((long)PositionMs) is { } muted ? (muted, true) : null;
    }

    private void SetMuted(TimeRange range, bool mute)
    {
        var title = string.Format(CultureInfo.CurrentCulture, mute ? MUTED_FORMAT : UNMUTED_FORMAT, Range(range.StartMs, range.EndMs));

        // The selection stays, so the same button can turn the sound back on at once.
        Apply(title, edits => mute ? edits.Mute(range.StartMs, range.EndMs) : edits.Unmute(range.StartMs, range.EndMs));
        RaiseSoundEditsChanged();
    }

    /// <summary>Works the quiet parts out again: the edit, the waveform or a setting changed, or they were shown or hidden.</summary>
    private void RefreshQuietParts()
    {
        _quietParts = IsQuietShown && SoundPeaks is { } peaks && Edits is { } edits
            ? [.. QuietPartFinder.Find(peaks, edits.Kept, QuietPartFinder.LevelFromDecibels(SelectedQuietLevel.Decibels), SelectedQuietLength.Ms)
                .Select(range => new EditorQuietPart(
                    range,
                    DurationConverter.FormatTenths(range.StartMs) + RANGE_SEPARATOR + DurationConverter.FormatTenths(range.EndMs),
                    FormatLength(range.LengthMs)))]
            : [];

        OnPropertyChanged(nameof(QuietParts));
        OnPropertyChanged(nameof(QuietRanges));
        OnPropertyChanged(nameof(HasQuietParts));
        OnPropertyChanged(nameof(QuietSummaryText));
        OnPropertyChanged(nameof(RemoveAllQuietText));
        OnPropertyChanged(nameof(HintText));
        RemoveAllQuietPartsCommand.NotifyCanExecuteChanged();
    }

    /// <summary>Says again what the sound tools can do: the sound was read, a save started or ended, the edit moved.</summary>
    private void RaiseSoundEditsChanged()
    {
        OnPropertyChanged(nameof(HasSoundToEdit));
        OnPropertyChanged(nameof(CanFindQuiet));
        OnPropertyChanged(nameof(FindQuietToolTip));
        OnPropertyChanged(nameof(MutePartText));
        OnPropertyChanged(nameof(MutePartToolTip));
        RaiseSaveOptionsChanged();
        OnPropertyChanged(nameof(ShowWithoutSound));
        FindQuietPartsCommand.NotifyCanExecuteChanged();
        MutePartCommand.NotifyCanExecuteChanged();
        RemoveAllQuietPartsCommand.NotifyCanExecuteChanged();
    }

    partial void OnSoundPeaksChanged(AudioPeaks? value)
    {
        RaiseSoundEditsChanged();
        RefreshQuietParts();
    }

    partial void OnSoundStatusTextChanged(string value) => RaiseSoundEditsChanged();

    partial void OnIsSoundLoadingChanged(bool value) => RaiseSoundEditsChanged();

    partial void OnIsQuietShownChanged(bool value) => RefreshQuietParts();

    partial void OnSelectedQuietLevelChanged(QuietLevelOption value)
    {
        // A combo box clearing its selection must not leave the search without a level.
        if (value == null)
        {
            SelectedQuietLevel = _quietLevels[1];
            return;
        }

        RefreshQuietParts();
    }

    partial void OnSelectedQuietLengthChanged(QuietLengthOption value)
    {
        if (value == null)
        {
            SelectedQuietLength = _quietLengths[1];
            return;
        }

        RefreshQuietParts();
    }
}

/// <summary>One "Quieter than" choice: a level in decibels below full scale, its name, and what it catches.</summary>
internal sealed record QuietLevelOption(double Decibels, string Label, string Description);

/// <summary>One "Longer than" choice: a length, its name in the list, and how it reads in a sentence.</summary>
internal sealed record QuietLengthOption(long Ms, string Label, string Phrase);

/// <summary>One quiet part found: where it is, and the words for its row in the list.</summary>
internal sealed record EditorQuietPart(TimeRange Range, string RangeText, string LengthText);
