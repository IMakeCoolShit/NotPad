using NotPad.Core;
using NotPad.Core.Recording.Editing;
using NotPad.Core.Recording.Editing.Sequence;
using Xunit;

namespace NotPad.Tests;

/// <summary>
/// Captions, hidden areas, marks and close-ups are timeline items, as on CapCut's Text and Effects tracks: each keeps
/// its own start and length on the timeline whatever is trimmed, split, deleted, moved or sped up on the video track
/// under it, stops at the video's end, and an older project's items load where they showed.
/// </summary>
public sealed class TimelineAnchoredLooksTests : IDisposable
{
    private const long SOURCE_MS = 10_000;

    private static readonly Guid _captionId = new("5e0d1c1a-7a43-4d40-9a51-0d1d6b1f0001");
    private static readonly Guid _hiddenId = new("5e0d1c1a-7a43-4d40-9a51-0d1d6b1f0002");
    private static readonly Guid _markId = new("5e0d1c1a-7a43-4d40-9a51-0d1d6b1f0003");
    private static readonly Guid _zoomId = new("5e0d1c1a-7a43-4d40-9a51-0d1d6b1f0004");

    private readonly string _root = Path.Combine(Path.GetTempPath(), "notpad-anchored-looks-tests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public void Looks_KeepTheirTimelinePlace_WhateverIsDoneToTheClipsUnderThem()
    {
        TimeRange shown = new(2_000, 5_000);
        var edits = WithEveryLook(EditDecisionList.Whole(SOURCE_MS).Split(3_000).Split(6_000), shown);
        var changes = new (string Name, EditDecisionList Changed)[]
        {
            ("2x speed", edits.SpeedUp(3_000, 6_000, 2)),
            ("slow motion", edits.SpeedUp(0, 3_000, SpeedRange.SLOW_MOTION)),
            ("trim start", edits.Cut(0, 1_000)),
            ("trim both ends", edits.Trim(1_000, 9_000)),
            ("split", edits.Split(4_000)),
            ("ripple delete", edits.Cut(3_000, 6_000)),
            ("reorder", edits.MovePart(new TimeRange(6_000, SOURCE_MS), 0)),
            ("reorder and speed", edits.MovePart(new TimeRange(6_000, SOURCE_MS), 0).SpeedUp(3_000, 6_000, 4)),
        };

        foreach (var (name, changed) in changes)
        {
            Assert.True(changed.ResultDurationMs >= shown.EndMs, name);
            Assert.All(TimesOf(changed.Looks), time => Assert.Equal(shown, time));
            Assert.Equal(shown, changed.TextInResult(shown));
            Assert.Single(changed.Looks.CaptionsAt(shown.StartMs));
            Assert.Single(changed.Looks.CaptionsAt(shown.EndMs - 1));
            Assert.Empty(changed.Looks.CaptionsAt(shown.EndMs));
            Assert.Empty(changed.Looks.CaptionsAt(shown.StartMs - 1));
            var timing = PictureLooks.ZoomTiming(changed.Looks.Zooms[0], changed);
            Assert.Equal((shown.StartMs, shown.EndMs), (timing?.StartMs, timing?.EndMs));

            // One clip on the timeline each, where it is, however many cuts and moved parts it now runs over.
            var layout = SequenceLayout.Build(changed, SequenceLayoutOptions.Default);
            Assert.Equal(shown, Assert.Single(layout.ItemsOn(SequenceTrackKind.Text)).Result);
            Assert.All(layout.ItemsOn(SequenceTrackKind.Effects), item => Assert.Equal(shown, item.Result));
        }
    }

    [Fact]
    public void TextPastTheNewEnd_LengthensTheResult_BlackUnderIt_WhileEffectsStopAtTheVideosEnd()
    {
        var edits = WithEveryLook(EditDecisionList.Whole(SOURCE_MS), new TimeRange(6_000, 9_000));
        Assert.Equal((SOURCE_MS, SOURCE_MS, 0L), (edits.VideoDurationMs, edits.ResultDurationMs, edits.TailMs));

        // 8 s of video under a caption to 9 s: the result is 9 s, the last second black under the caption, as CapCut
        // does for text. The effects (hidden area, mark, close-up) stop at the video's end, and add no black.
        var shorter = edits.Cut(0, 2_000);
        Assert.Equal((8_000L, 9_000L, 1_000L), (shorter.VideoDurationMs, shorter.ResultDurationMs, shorter.TailMs));
        Assert.Equal(new TimeRange(6_000, 9_000), shorter.TextInResult(shorter.Looks.Captions[0].Shown));
        Assert.Equal(new TimeRange(6_000, 8_000), shorter.EffectInResult(shorter.Looks.Hidden[0].Shown));
        var layout = SequenceLayout.Build(shorter, SequenceLayoutOptions.Default);
        Assert.Equal(9_000, layout.DurationMs);
        Assert.Equal(new TimeRange(6_000, 9_000), Assert.Single(layout.ItemsOn(SequenceTrackKind.Text)).Result);
        Assert.All(layout.ItemsOn(SequenceTrackKind.Effects), item => Assert.Equal(new TimeRange(6_000, 8_000), item.Result));
        Assert.Equal(8_000, layout.ItemsOn(SequenceTrackKind.Video)[^1].Result.EndMs);
        Assert.Contains(8_000L, layout.SnapPointsMs);
        Assert.Equal(new TimeRange(6_000, 8_000), PictureLooks.ZoomTiming(shorter.Looks.Zooms[0], shorter) is { } timing ? new TimeRange(timing.StartMs, timing.EndMs) : default);

        // Past the video's end the picture shows the caption only, on black.
        var onBlack = shorter.LooksAt(8_500);
        Assert.Equal((1, 0, 0, 0), (onBlack.CaptionsAt(8_500).Count(), onBlack.HiddenAt(8_500).Count(), onBlack.MarksAt(8_500).Count(), onBlack.Zooms.Count));
        Assert.Same(shorter.Looks, shorter.LooksAt(7_500));

        // Wholly past the video: the caption still all there, on black; the effects play nowhere, kept for a longer video.
        var tooShort = shorter.Cut(2_000, 6_000);
        Assert.Equal((4_000L, 9_000L), (tooShort.VideoDurationMs, tooShort.ResultDurationMs));
        Assert.Equal(new TimeRange(6_000, 9_000), tooShort.TextInResult(tooShort.Looks.Captions[0].Shown));
        Assert.Null(tooShort.EffectInResult(tooShort.Looks.Hidden[0].Shown));
        Assert.Null(PictureLooks.ZoomTiming(tooShort.Looks.Zooms[0], tooShort));
        Assert.Equal(SOURCE_MS, tooShort.ToSourceMs(7_000));
        Assert.Null(tooShort.WhyNotSavable);

        // A longer video takes the black back; without the caption, or with the Text track hidden, there is none.
        Assert.Equal(0, tooShort.Restore(0, SOURCE_MS).TailMs);
        Assert.Equal(4_000, tooShort.WithLooks(tooShort.Looks.Without(text: true, effects: false)).ResultDurationMs);
        Assert.Equal(4_000, tooShort.WithSilenced(SequenceTrack.Text).ResultDurationMs);
        Assert.Equal(4_000, tooShort.WithSilenced(SequenceTrack.Text).ForOutput().ResultDurationMs);
    }

    [Fact]
    public void TakingAClipAway_LeavesTheLooksWhereTheyAre()
    {
        var edits = EditDecisionList.Whole(SOURCE_MS).WithClip(Guid.NewGuid(), "clip.mp4", "clip-1.mp4", ClipKind.Video, 4_000);
        edits = WithEveryLook(edits, new TimeRange(9_000, 12_000));

        var without = edits.WithoutClip(edits.Clips[0].Id);

        Assert.All(TimesOf(without.Looks), time => Assert.Equal(new TimeRange(9_000, 12_000), time));
        Assert.Equal((SOURCE_MS, 12_000L), (without.VideoDurationMs, without.ResultDurationMs));
        Assert.Equal(new TimeRange(9_000, SOURCE_MS), without.EffectInResult(without.Looks.Hidden[0].Shown));
    }

    [Fact]
    public void OlderLooks_InSourceTime_MoveToWhereTheyShowed_ThroughTheEditTheyWereKeptWith()
    {
        // Parts 0–3 s, 3–6 s at 2x and 6–10 s, the last moved first and 8–8.5 s cut from it: 6–8 s plays at 0–2 s,
        // 8.5–10 s at 2–3.5 s, 0–3 s at 3.5–6.5 s and 3–6 s at 6.5–8 s.
        var edits = EditDecisionList.Whole(SOURCE_MS).Split(3_000).Split(6_000).SpeedUp(3_000, 6_000, 2);
        edits = edits.MovePart(new TimeRange(6_000, SOURCE_MS), 0).Cut(8_000, 8_500);
        var sourceLooks = SourceTimeLooks();

        var looks = sourceLooks.InTimelineTime(edits);

        // Over the 2x part, then on into the part recorded after it, which now plays first: two stretches, two items,
        // the first on the timeline keeping the id.
        Assert.Equal(8_000, edits.ResultDurationMs);
        Assert.Equal(
            [(_captionId, new TimeRange(0, 1_000)), (StretchOf(looks, _captionId), new TimeRange(4_500, 8_000))],
            looks.Captions.Select(caption => (caption.Id, caption.Shown)));

        // Over the cut at 8–8.5 s: one stretch either side, which meet.
        Assert.Equal(new TimeRange(1_500, 2_500), Assert.Single(looks.Hidden).Shown);

        // Wholly cut away: it showed nowhere, so nothing is left of it.
        Assert.Empty(looks.Marks);

        // A close-up ran from its first moment to its last, gap and all.
        Assert.Equal(new TimeRange(0, 8_000), Assert.Single(looks.Zooms).Shown);

        // Shown exactly where it showed: at every moment of the result, the same items as before.
        for (long resultMs = 0; resultMs < edits.ResultDurationMs; resultMs += 25)
        {
            var sourceMs = edits.ToSourceMs(resultMs);
            Assert.Equal(sourceLooks.CaptionsAt(sourceMs).Any(), looks.CaptionsAt(resultMs).Any());
            Assert.Equal(sourceLooks.HiddenAt(sourceMs).Any(), looks.HiddenAt(resultMs).Any());
        }
    }

    [Fact]
    public async Task OldFormatProject_LoadsWithItsLooksWhereTheyShowed_AndIsWrittenBackInTheNewFormatAsync()
    {
        // A project kept by NotPad before captions were timeline items: version 1, every Shown in source time. Parts
        // 0–3 s, 3–6 s at 2x, 6–10 s, the last moved first.
        var sourceId = Guid.NewGuid();
        EditProjectStore store = new(_root, NullLogSink.Instance);
        var folder = store.FolderFor(sourceId);
        Directory.CreateDirectory(folder);
        await File.WriteAllTextAsync(Path.Combine(folder, "project.json"), $$"""
            {
              "Version": 1,
              "Edit": {
                "SourceDurationMs": 10000,
                "Kept": [ { "StartMs": 0, "EndMs": 10000 } ],
                "SplitPoints": [ 3000, 6000 ],
                "Muted": [],
                "Looks": {
                  "Hidden": [
                    { "Id": "{{_hiddenId}}", "Area": { "X": 0.5, "Y": 0.5, "Width": 0.2, "Height": 0.2 }, "Style": "Solid", "Shown": { "StartMs": 6500, "EndMs": 7500 } }
                  ],
                  "Crop": null,
                  "Captions": [
                    { "Id": "{{_captionId}}", "Text": "Hello", "Placement": "Bottom", "Size": "Large", "Shown": { "StartMs": 1000, "EndMs": 7000 } }
                  ],
                  "FadeIn": false,
                  "FadeOut": false,
                  "Marks": [],
                  "Zooms": [],
                  "FadeMs": 1000
                },
                "SpedUp": [ { "Range": { "StartMs": 3000, "EndMs": 6000 }, "Factor": 2, "Ramp": false } ],
                "Sound": null,
                "Volumes": [],
                "PartFades": [],
                "Transitions": [],
                "PartOrder": [ { "StartMs": 6000, "EndMs": 10000 }, { "StartMs": 0, "EndMs": 3000 }, { "StartMs": 3000, "EndMs": 6000 } ],
                "Music": null,
                "Clips": [],
                "Voices": []
              }
            }
            """);

        var loaded = await store.LoadAsync(sourceId, SOURCE_MS, CancellationToken.None);

        Assert.NotNull(loaded);
        Assert.Equal(8_500, loaded.ResultDurationMs);

        // 6–7 s, moved first, plays at 0–1 s; 1–3 s at 5–7 s and 3–6 s (2x) at 7–8.5 s.
        Assert.Equal(
            [(_captionId, new TimeRange(0, 1_000)), (StretchOf(loaded.Looks, _captionId), new TimeRange(5_000, 8_500))],
            loaded.Looks.Captions.Select(caption => (caption.Id, caption.Shown)));
        Assert.Equal(new TimeRange(500, 1_500), Assert.Single(loaded.Looks.Hidden).Shown);

        // Written back in the new format, it loads as it is: nothing moves twice.
        await store.SaveAsync(sourceId, loaded, CancellationToken.None);
        Assert.Contains($"\"Version\": {EditProjectStore.VERSION}", await File.ReadAllTextAsync(Path.Combine(folder, "project.json")), StringComparison.Ordinal);
        var again = await store.LoadAsync(sourceId, SOURCE_MS, CancellationToken.None);
        Assert.NotNull(again);
        Assert.True(again.IsSameEdit(loaded));
    }

    [Fact]
    public async Task NewFormatProject_RoundTrips_WithItsLooksInTimelineTimeAsync()
    {
        var sourceId = Guid.NewGuid();
        EditProjectStore store = new(_root, NullLogSink.Instance);
        var edits = WithEveryLook(EditDecisionList.Whole(SOURCE_MS).Split(4_000).SpeedUp(0, 4_000, 2), new TimeRange(1_000, 7_000));
        edits = edits.MovePart(new TimeRange(4_000, SOURCE_MS), 0);

        await store.SaveAsync(sourceId, edits, CancellationToken.None);
        var back = await store.LoadAsync(sourceId, SOURCE_MS, CancellationToken.None);

        Assert.NotNull(back);
        Assert.True(back.IsSameEdit(edits));
        Assert.All(TimesOf(back.Looks), time => Assert.Equal(new TimeRange(1_000, 7_000), time));
    }

    /// <summary>The id <see cref="PictureLooks.InTimelineTime"/> gave the second stretch of <paramref name="id"/>.</summary>
    private static Guid StretchOf(PictureLooks looks, Guid id) => looks.Captions.Single(caption => caption.Id != id).Id;

    private static IEnumerable<TimeRange> TimesOf(PictureLooks looks) =>
        looks.Captions.Select(item => item.Shown)
            .Concat(looks.Hidden.Select(item => item.Shown))
            .Concat(looks.Marks.Select(item => item.Shown))
            .Concat(looks.Zooms.Select(item => item.Shown));

    private static EditDecisionList WithEveryLook(EditDecisionList edits, TimeRange shown) => edits.WithLooks(edits.Looks
        .WithCaption(new Caption(_captionId, "Hello", CaptionPlacement.Bottom, CaptionSize.Large, shown))
        .WithHidden(new HiddenArea(_hiddenId, new PictureRect(0.5, 0.5, 0.2, 0.2), HideStyle.Solid, shown))
        .WithMark(new PictureMark(_markId, MarkShape.Box, new PictureRect(0.1, 0.1, 0.2, 0.2), ArrowTip.TopLeft, MarkColor.Red, MarkThickness.Thick, shown))
        .WithZoom(new PictureZoom(_zoomId, new PictureRect(0.2, 0.2, 0.3, 0.3), shown)));

    /// <summary>Looks as an older NotPad kept them, in source time.</summary>
    private static PictureLooks SourceTimeLooks() => PictureLooks.None
        .WithCaption(new Caption(_captionId, "Hello", CaptionPlacement.Bottom, CaptionSize.Large, new TimeRange(1_000, 7_000)))
        .WithHidden(new HiddenArea(_hiddenId, new PictureRect(0.5, 0.5, 0.2, 0.2), HideStyle.Solid, new TimeRange(7_500, 9_000)))
        .WithMark(new PictureMark(_markId, MarkShape.Box, new PictureRect(0.1, 0.1, 0.2, 0.2), ArrowTip.TopLeft, MarkColor.Red, MarkThickness.Thick, new TimeRange(8_100, 8_400)))
        .WithZoom(new PictureZoom(_zoomId, new PictureRect(0.2, 0.2, 0.3, 0.3), new TimeRange(1_000, 7_000)));
}
