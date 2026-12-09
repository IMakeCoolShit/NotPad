using NotPad.Core.Recording.Editing.Sequence;
using NotPad.Core.Recording.Editing.Sound;
using NotPad.ViewModels.Media;
using NotPad.Views;
using NotPad.Views.Controls;
using Xunit;

namespace NotPad.Tests;

/// <summary>
/// The editor's sizes worked out without a window: how much larger a big screen draws it, how tall the timeline is and
/// whether every compact track fits there, the media tiles' little waveform bars, and which tiles show an icon.
/// </summary>
public sealed class VideoEditorSizingTests
{
    [Theory]
    [InlineData(760, 540, 1)]
    [InlineData(1_000, 640, 1)]
    [InlineData(1_920, 1_080, 1)]
    [InlineData(2_000, 1_100, 1)]
    [InlineData(2_560, 1_440, 1.33)]
    [InlineData(3_840, 2_160, 1.5)]
    [InlineData(3_840, 1_080, 1)]
    public void UiScale_GrowsOnlyWhenTheWindowIsBiggerBothWays_AndNoMoreThanHalfAgain(int width, int height, double expected) =>
        Assert.Equal(expected, VideoEditorWindow.UiScale(width, height), 2);

    [Theory]
    [InlineData(540)]
    [InlineData(640)]
    public void TimelineHeight_OnAShortWindow_HoldsEveryCompactTrack_WithTwoRowsOfEffects(int windowHeight)
    {
        // The timeline's toolbar and its scroll bar take their share; the rest is the ruler and the six tracks.
        const double toolbarAndScrollbar = 56;
        var tracks = TimelineMetrics.RulerHeight(compact: true)
            + TimelineMetrics.TrackHeight(SequenceTrackKind.Text, 1, compact: true)
            + TimelineMetrics.TrackHeight(SequenceTrackKind.Effects, 2, compact: true)
            + TimelineMetrics.TrackHeight(SequenceTrackKind.Video, 1, compact: true)
            + TimelineMetrics.TrackHeight(SequenceTrackKind.RecordingSound, 1, compact: true)
            + TimelineMetrics.TrackHeight(SequenceTrackKind.Music, 1, compact: true)
            + TimelineMetrics.TrackHeight(SequenceTrackKind.Voice, 1, compact: true);

        Assert.True(windowHeight < VideoEditorWindow.COMPACT_TRACKS_HEIGHT);
        Assert.True(VideoEditorWindow.TimelineHeight(windowHeight) - toolbarAndScrollbar >= tracks, $"{VideoEditorWindow.TimelineHeight(windowHeight)} for {tracks}.");
        Assert.True(TimelineMetrics.RowHeight(SequenceTrackKind.Voice, empty: true, compact: true) >= TimelineMetrics.MIN_COMPACT_ROW_HEIGHT);
    }

    [Fact]
    public void TimelineHeight_RisesSmoothlyWithTheWindow()
    {
        var last = VideoEditorWindow.TimelineHeight(400);
        for (var height = 410; height <= 2_000; height += 10)
        {
            var timeline = VideoEditorWindow.TimelineHeight(height);
            Assert.True(timeline >= last, $"The timeline shrinks at {height}.");
            Assert.True(timeline - last <= 10, $"The timeline jumps at {height}.");
            last = timeline;
        }
    }

    [Fact]
    public void WaveformBars_FollowTheSound_AndASketchWithoutIt()
    {
        AudioPeaks peaks = new([-0.1f, -0.5f, -0.01f, -1f], [0.1f, 0.5f, 0.01f, 1f], 4_000);

        var quiet = MiniWaveform.BarShare(peaks, 0, 4);
        var louder = MiniWaveform.BarShare(peaks, 1, 4);
        Assert.True(quiet < louder, $"{quiet} then {louder}.");
        Assert.Equal(1, MiniWaveform.BarShare(peaks, 3, 4), 3);

        // A near-silent slice still draws a stub, never nothing.
        Assert.True(MiniWaveform.BarShare(peaks, 2, 4) > 0);

        // Without the sound, a fixed sketch: the same each time, every bar inside the tile.
        var sketch = Enumerable.Range(0, 30).Select(bar => MiniWaveform.BarShare(null, bar, 30)).ToList();
        Assert.Equal(sketch, Enumerable.Range(0, 30).Select(bar => MiniWaveform.BarShare(null, bar, 30)));
        Assert.All(sketch, share => Assert.InRange(share, 0.01, 1));
        Assert.True(sketch.Distinct().Count() > 5);
    }

    [Theory]
    [InlineData(nameof(MediaAssetKind.Clip), true)]
    [InlineData(nameof(MediaAssetKind.ImportClip), true)]
    [InlineData(nameof(MediaAssetKind.MusicFile), false)]
    [InlineData(nameof(MediaAssetKind.VoiceFile), false)]
    [InlineData(nameof(MediaAssetKind.RecordVoice), true)]
    [InlineData(nameof(MediaAssetKind.TextStyle), false)]
    [InlineData(nameof(MediaAssetKind.TitleCard), true)]
    [InlineData(nameof(MediaAssetKind.Transition), true)]
    [InlineData(nameof(MediaAssetKind.Blur), true)]
    public void Tiles_ShowAnIcon_OnlyWithoutAPictureWaveformOrSample(string kindName, bool showsIcon)
    {
        var kind = Enum.Parse<MediaAssetKind>(kindName);
        // A clip shows its picture once read (then no icon); music and voice files their waveform; text its sample.
        MediaAssetViewModel asset = new(kind, "Tile", "A tile", null, SequenceTrackKind.Video, "Add");

        Assert.Equal(showsIcon, asset.ShowsIcon);
        Assert.False(asset.HasThumbnail);
        Assert.Equal(kind is MediaAssetKind.MusicFile or MediaAssetKind.VoiceFile or MediaAssetKind.RecordVoice, asset.HasWaveform);
    }
}
