using CommunityToolkit.Mvvm.ComponentModel;
using NotPad.Core.Recording.Editing;
using NotPad.Core.Recording.Editing.Sound;

namespace NotPad.ViewModels;

/// <summary>
/// What the lanes need besides the edit: the moments a drag snaps to, and the voice-overs' waveforms.
/// </summary>
internal sealed partial class VideoEditorViewModel
{
    private readonly Dictionary<string, AudioPeaks> _voicePeaks = [];
    private readonly HashSet<string> _voicePeaksAsked = [];

    /// <summary>Each voice-over file's waveform, by path, as it is read; a new dictionary each time one arrives.</summary>
    [ObservableProperty]
    public partial IReadOnlyDictionary<string, AudioPeaks> VoicePeaks { get; private set; } = new Dictionary<string, AudioPeaks>();

    /// <summary>
    /// The moments (source time) a drag on the lanes snaps to: the start and end, every part and clip edge, the marks
    /// set, and where each caption, drawing, close-up and voice-over starts and ends. The playhead is added by the lanes.
    /// </summary>
    public IReadOnlyList<long> SnapTargets { get; private set; } = [];

    /// <summary>The snap points for <paramref name="edits"/>, worked out once per edit.</summary>
    internal static IReadOnlyList<long> SnapTargetsOf(EditDecisionList edits, long? inMs, long? outMs)
    {
        HashSet<long> targets = [0, edits.SourceDurationMs];
        foreach (var range in edits.Segments)
        {
            targets.Add(range.StartMs);
            targets.Add(range.EndMs);
        }

        foreach (var clip in edits.Clips)
        {
            targets.Add(clip.Range.StartMs);
        }

        var looks = edits.Looks;
        foreach (var inResult in looks.Captions.Select(item => edits.TextInResult(item.Shown))
            .Concat(looks.Marks.Select(item => edits.EffectInResult(item.Shown)))
            .Concat(looks.Zooms.Select(item => edits.EffectInResult(item.Shown)))
            .Concat(looks.Hidden.Select(item => edits.EffectInResult(item.Shown))))
        {
            // On the timeline: snapped to where in the recording those moments play now.
            if (inResult is { } played)
            {
                targets.Add(edits.ToSourceMs(played.StartMs));
                targets.Add(edits.ToSourceMs(played.EndMs));
            }
        }

        foreach (var voice in edits.Voices)
        {
            targets.Add(edits.ToSourceMs(voice.AtResultMs));
            targets.Add(edits.ToSourceMs(voice.InResult.EndMs));
        }

        if (inMs is { } start)
        {
            targets.Add(start);
        }

        if (outMs is { } end)
        {
            targets.Add(end);
        }

        return [.. targets.Order()];
    }

    /// <summary>The lanes follow the edit: new snap points, and a waveform read for each new voice-over file.</summary>
    private void RaiseLanesChanged()
    {
        SnapTargets = Edits is { } edits ? SnapTargetsOf(edits, InMs, OutMs) : [];
        OnPropertyChanged(nameof(SnapTargets));
        if (Edits is not { } current || _streamSource is not { } mp4)
        {
            return;
        }

        foreach (var voice in current.Voices)
        {
            if (_voicePeaksAsked.Add(voice.Path))
            {
                var (path, length) = (voice.Path, voice.WholeLengthMs);
                _ = ExecuteGuardedAsync(() => LoadVoicePeaksAsync(mp4.FfmpegPath, path, length), nameof(LoadVoicePeaksAsync));
            }
        }
    }

    private async Task LoadVoicePeaksAsync(string ffmpegPath, string path, long lengthMs)
    {
        var result = await AudioPeakReader.ReadAsync(ffmpegPath, path, lengthMs, Log, _lifetime.Token);
        if (_disposed || result.Peaks is not { } peaks)
        {
            return;
        }

        _voicePeaks[path] = peaks;
        VoicePeaks = new Dictionary<string, AudioPeaks>(_voicePeaks);
    }
}
