using System.Globalization;
using CommunityToolkit.Mvvm.Input;
using NotPad.Core.Recording.Editing;
using NotPad.Services;

namespace NotPad.ViewModels;

/// <summary>
/// The Sound page's voice-overs: words from a sound file spoken over the video from the playhead on, at their own
/// volume, with the music lowered under them. Heard while playing, saved with the video, listed in Changes and undone
/// like any edit.
/// </summary>
internal sealed partial class VideoEditorViewModel
{
    internal const string ADD_VOICE_TITLE = "Add voice-over";
    internal const string VOICE_VOLUME_TITLE = "Voice-over volume";
    internal const string VOICE_CHANGE_FORMAT = "Voice-over: {0}";
    internal const string MOVE_VOICE_TITLE = "Move voice-over";
    internal const string TRIM_VOICE_TITLE = "Trim voice-over";
    private const string TRIMMED_DETAIL_SUFFIX = " · trimmed";
    internal const string VOICE_UNREADABLE_MESSAGE = "That file could not be read as a voice-over.";
    internal const string VOICE_TOO_SHORT_MESSAGE = "That voice-over is too short to hear.";
    private const string PICK_VOICE_TITLE = "Add a voice-over";
    private const string VOICE_DETAIL_FORMAT = "From {0} · {1} long · {2}%";
    private const string NO_VOICE_TEXT = "No voice-over yet. Move the playhead to where the words should start, then record your voice or add a sound file.";
    private const string ONE_VOICE_TEXT = "One voice-over, on its own lane under the timeline: drag it to move it, drag its ends to trim it, drag its line up or down for its volume.";
    private const string VOICES_FORMAT = "{0} voice-overs, on their own lane under the timeline: drag one to move it, drag its ends to trim it, drag its line up or down for its volume.";
    private const string ADD_VOICE_TIP = "Pick a sound file to be spoken from the playhead on";
    private const string VOICE_NEEDS_MP4_TIP = "Voice-overs can be added to MP4 videos; this recording is saved as a .nxrec";
    private const string REMOVE_VOICE_TIP = "Take this voice-over away";

    /// <summary>True when a voice-over can be added: an MP4 being edited, not saving.</summary>
    public bool CanAddVoice => CanAddMusic;

    public string AddVoiceToolTip => _streamSource == null && Edits != null ? VOICE_NEEDS_MP4_TIP : ADD_VOICE_TIP;

    public bool HasVoices => Edits?.Voices.Count > 0;

    /// <summary>What the voice-overs are, or what to do without any.</summary>
    public string VoiceSummaryText => Edits?.Voices.Count is > 0 and var count
        ? count == 1 ? ONE_VOICE_TEXT : string.Format(CultureInfo.CurrentCulture, VOICES_FORMAT, count)
        : NO_VOICE_TEXT;

    /// <summary>Every voice-over's volume as a percentage (0 to 200); one undo step per drag.</summary>
    public double VoiceVolumePercent
    {
        get => Math.Round((Edits?.Voices.LastOrDefault()?.ClampedVolume ?? 1) * MUSIC_PERCENT);
        set
        {
            if (Edits is not { Voices.Count: > 0 } || IsSaving || Math.Abs(value - VoiceVolumePercent) < 0.5)
            {
                return;
            }

            var volume = Math.Clamp(value / MUSIC_PERCENT, 0, VoiceOver.MAX_VOLUME);
            Apply(VOICE_VOLUME_TITLE, edits => edits.Voices.Aggregate(edits, (next, voice) => next.WithVoice(voice with { Volume = volume })), mergeWithLast: true);
        }
    }

    /// <summary>"100%" beside the voice-over slider.</summary>
    public string VoiceVolumeText => string.Format(CultureInfo.CurrentCulture, PERCENT_FORMAT, VoiceVolumePercent);

    /// <summary>Asks for a sound file and has it spoken from the playhead on.</summary>
    [RelayCommand(CanExecute = nameof(CanAddVoice))]
    private async Task AddVoiceAsync()
    {
        var paths = await Dialogs.OpenFilesAsync(PICK_VOICE_TITLE, allowMultiple: false, FilePickerFilters.MusicFiles);
        if (paths.Count > 0)
        {
            await AddVoiceFromFileAsync(paths[0], PlayheadResultMs());
        }
    }

    /// <summary>Speaks <paramref name="path"/>'s sound from <paramref name="atResultMs"/> of the result, after checking it has some.</summary>
    internal async Task<bool> AddVoiceFromFileAsync(string path, long atResultMs, string? name = null, string? title = null)
    {
        if (!CanAddVoice || _streamSource is not { } mp4)
        {
            return false;
        }

        var info = await Mp4Probe.ProbeSoundAsync(mp4.FfmpegPath, path, Log, _lifetime.Token);
        var problem = !info.HasAudio ? VoiceOver.NO_SOUND_MESSAGE
            : info.DurationMs is not { } length ? VOICE_UNREADABLE_MESSAGE
            : length < VoiceOver.MIN_LENGTH_MS ? VOICE_TOO_SHORT_MESSAGE
            : null;
        if (problem != null || _disposed || Edits == null)
        {
            ErrorText = problem ?? string.Empty;
            return false;
        }

        var volume = Edits.Voices.LastOrDefault()?.Volume ?? 1;
        VoiceOver voice = new(Guid.NewGuid(), path, name ?? Path.GetFileName(path), info.DurationMs!.Value, Math.Max(0, atResultMs), volume, FileLengthMs: info.DurationMs!.Value);
        return Apply(title ?? ADD_VOICE_TITLE, edits => edits.WithVoice(voice));
    }

    /// <summary>Moves the voice-over <paramref name="id"/> to start at <paramref name="atResultMs"/> of the result: one undo step.</summary>
    public bool MoveVoice(Guid id, long atResultMs) =>
        Edits?.Voices.FirstOrDefault(voice => voice.Id == id) is { } voice && voice.AtResultMs != Math.Max(0, atResultMs)
        && Apply(MOVE_VOICE_TITLE, edits => edits.WithVoice(voice with { AtResultMs = Math.Max(0, atResultMs) }));

    /// <summary>
    /// Trims (or brings back) the ends of the voice-over <paramref name="id"/> so it plays from
    /// <paramref name="resultStartMs"/> to <paramref name="resultEndMs"/> of the result, its words staying put.
    /// </summary>
    public bool TrimVoice(Guid id, long resultStartMs, long resultEndMs)
    {
        if (Edits?.Voices.FirstOrDefault(voice => voice.Id == id) is not { } voice)
        {
            return false;
        }

        var trimmed = voice.TrimmedTo(resultStartMs, resultEndMs);
        return trimmed != voice && Apply(TRIM_VOICE_TITLE, edits => edits.WithVoice(trimmed));
    }

    /// <summary>Sets one voice-over's volume (0 to <see cref="VoiceOver.MAX_VOLUME"/>), as dragged on its lane.</summary>
    public bool SetVoiceVolume(Guid id, double volume)
    {
        var clamped = Math.Round(Math.Clamp(volume, 0, VoiceOver.MAX_VOLUME), 2);
        return Edits?.Voices.FirstOrDefault(voice => voice.Id == id) is { } voice && Math.Abs(voice.Volume - clamped) > 0.001
            && Apply(VOICE_VOLUME_TITLE, edits => edits.WithVoice(voice with { Volume = clamped }));
    }

    /// <summary>The voice-overs, as Changes lists them: one row each, over the stretch it is spoken.</summary>
    private static IEnumerable<EditorChange> ToVoiceChanges(EditDecisionList edits)
    {
        foreach (var voice in edits.Voices.OrderBy(voice => voice.AtResultMs))
        {
            var startMs = edits.ToSourceMs(voice.AtResultMs);
            var endMs = Math.Max(startMs, edits.ToSourceMs(Math.Min(voice.InResult.EndMs, edits.ResultDurationMs)));
            var detail = string.Format(
                CultureInfo.CurrentCulture, VOICE_DETAIL_FORMAT, FormatLength(voice.AtResultMs), FormatLength(voice.LengthMs), Math.Round(voice.ClampedVolume * MUSIC_PERCENT))
                + (voice.IsTrimmed ? TRIMMED_DETAIL_SUFFIX : string.Empty);
            yield return new EditorChange(
                EditorChangeKind.Voice, startMs, endMs, string.Format(CultureInfo.CurrentCulture, VOICE_CHANGE_FORMAT, voice.Name), detail, REMOVE_VOICE_TIP, voice.Id);
        }
    }

    /// <summary>Takes a voice-over away from Changes, or returns false when the change is not one.</summary>
    private bool RemoveVoiceChange(EditorChange change)
    {
        if (change.Kind != EditorChangeKind.Voice || change.LookId is not { } id)
        {
            return false;
        }

        Apply(Removing(change.Title), edits => edits.WithoutVoice(id));
        return true;
    }

    /// <summary>Where the playhead is in the result; a playhead in a cut counts from where the result goes on.</summary>
    private long PlayheadResultMs()
    {
        if (Edits is not { } edits)
        {
            return 0;
        }

        var at = (long)PositionMs;
        if (edits.ToResultMs(at) is { } resultMs)
        {
            return resultMs;
        }

        var next = edits.Kept.Where(range => range.StartMs >= at).Select(range => (long?)range.StartMs).FirstOrDefault();
        return next is { } start ? edits.ToResultMs(start) ?? edits.ResultDurationMs : edits.ResultDurationMs;
    }

    /// <summary>The voice-over section follows the edit.</summary>
    private void RaiseVoicesChanged()
    {
        OnPropertyChanged(nameof(CanAddVoice));
        OnPropertyChanged(nameof(AddVoiceToolTip));
        OnPropertyChanged(nameof(HasVoices));
        OnPropertyChanged(nameof(VoiceSummaryText));
        OnPropertyChanged(nameof(VoiceVolumePercent));
        OnPropertyChanged(nameof(VoiceVolumeText));
        AddVoiceCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(RecordVoiceToolTip));
        RecordVoiceCommand.NotifyCanExecuteChanged();
    }
}
