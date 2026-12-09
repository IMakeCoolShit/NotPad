using Avalonia.Input;
using NotPad.Core.Recording;
using NotPad.Core.Recording.Editing;
using NotPad.Core.Recording.Editing.Playback;
using NotPad.ViewModels;
using NotPad.Views.Controls;
using Xunit;

namespace NotPad.Tests;

/// <summary>
/// A voice-over trimmed the same way in the save and the playback, and what a drag snaps to: the timeline's own drags
/// are in <see cref="VideoEditorViewModelTests"/>.
/// </summary>
public sealed class VoiceOverEditTests
{
    private const double DURATION_MS = 10_000;

    [Fact]
    public void TrimmedTo_KeepsTheWordsInPlace_AndStaysInsideTheFile()
    {
        VoiceOver voice = new(Guid.NewGuid(), "v.wav", "v.wav", 4_000, 2_000, FileLengthMs: 4_000);

        var trimmed = voice.TrimmedTo(3_000, 5_000);
        Assert.Equal(3_000, trimmed.AtResultMs);
        Assert.Equal(1_000, trimmed.FromMs);
        Assert.Equal(2_000, trimmed.LengthMs);
        Assert.True(trimmed.IsTrimmed);

        // Ends past the file come back to it, and bringing the ends back out restores the whole take.
        var whole = trimmed.TrimmedTo(0, 99_000);
        Assert.Equal(2_000, whole.AtResultMs);
        Assert.Equal(0, whole.FromMs);
        Assert.Equal(4_000, whole.LengthMs);
        Assert.False(whole.IsTrimmed);

        // Never shorter than the shortest voice-over.
        Assert.Equal(VoiceOver.MIN_LENGTH_MS, voice.TrimmedTo(3_000, 3_010).LengthMs);
    }

    [Fact]
    public void TrimmedVoice_IsCutTheSameWayInTheSaveAndThePlayback()
    {
        var voice = new VoiceOver(Guid.NewGuid(), "v.wav", "v.wav", 4_000, 2_000, FileLengthMs: 4_000).TrimmedTo(3_000, 4_500);
        var edits = EditDecisionList.Whole((long)DURATION_MS).WithVoice(voice);

        var save = string.Join(' ', Mp4Cutter.BuildArguments("in.mp4", edits, true, FfmpegArgumentsBuilder.LIBX264, "out.mp4", null, 240, 320));
        var playback = string.Join(' ', VoiceMixer.Arguments(new PlaybackVoices([voice], 0), 48_000, 2, 1));

        Assert.Contains("atrim=start=1:end=2.5,asetpts=PTS-STARTPTS", save, StringComparison.Ordinal);
        Assert.Contains("adelay=delays=3000", save, StringComparison.Ordinal);
        Assert.Contains("atrim=start=1:end=2.5,asetpts=PTS-STARTPTS", playback, StringComparison.Ordinal);
    }

    [Fact]
    public void Nearest_TakesTheClosestTargetWithinReach()
    {
        Assert.Equal(1_000, TimelineSnap.Nearest(1_040, [500, 1_000, 1_100], 100));
        Assert.Null(TimelineSnap.Nearest(1_300, [500, 1_000], 100));
        Assert.Equal(1_290, TimelineSnap.Nearest(1_300, [500, 1_000], 100, 1_290));
        Assert.True(TimelineSnap.IsOn(KeyModifiers.None));
        Assert.False(TimelineSnap.IsOn(KeyModifiers.Alt));
    }

    [Fact]
    public void SnapTargets_AreEdgesMarksCaptionsAndVoiceOvers()
    {
        var voice = new VoiceOver(Guid.NewGuid(), "v.wav", "v.wav", 1_000, 2_000, FileLengthMs: 1_000);
        var edits = EditDecisionList.Whole((long)DURATION_MS).Cut(4_000, 5_000).WithVoice(voice);

        var targets = VideoEditorViewModel.SnapTargetsOf(edits, 6_000, 7_000);

        Assert.Equal([0, 2_000, 3_000, 4_000, 5_000, 6_000, 7_000, 10_000], targets);
    }
}
