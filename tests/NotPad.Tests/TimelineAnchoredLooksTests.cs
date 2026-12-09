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
            Assert.Equal(shown, changed.LookInResult(shown));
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
    public void Looks_PastTheNewEnd_AreClippedThere_AndKeptWhole_SoALongerVideoBringsThemBack()
    {
        var edits = WithEveryLook(EditDecisionList.Whole(SOURCE_MS), new TimeRange(6_000, 9_000));

        var shorter = edits.Cut(0, 2_000);
        Assert.Equal(8_000, shorter.ResultDurationMs);
        Assert.Equal(new TimeRange(6_000, 8_000), shorter.LookInResult(shorter.Looks.Captions[0].Shown));
        Assert.Equal(new TimeRange(6_000, 9_000), shorter.Looks.Captions[0].Shown);
        Assert.Equal(new TimeRange(6_000, 8_000), Assert.Single(SequenceLayout.Build(shorter, SequenceLayoutOptions.Default).ItemsOn(SequenceTrackKind.Text)).Result);

        var tooShort = shorter.Cut(2_000, 6_000);
        Assert.Equal(4_000, tooShort.ResultDurationMs);
        Assert.Null(tooShort.LookInResult(tooShort.Looks.Captions[0].Shown));
        Assert.Null(PictureLooks.ZoomTiming(tooShort.Looks.Zooms[0], tooShort));
        Assert.Empty(SequenceLayout.Build(tooShort, SequenceLayoutOptions.Default).ItemsOn(SequenceTrackKind.Text));
        Assert.Single(tooShort.Looks.Captions);

        var back = tooShort.Restore(0, SOURCE_MS);
        Assert.Equal(new TimeRange(6_000, 9_000), back.LookInResult(back.Looks.Captions[0].Shown));
    }

    [Fact]
    public void TakingAClipAway_LeavesTheLooksWhereTheyAre()
    {
        var edits = EditDecisionList.Whole(SOURCE_MS).WithClip(Guid.NewGuid(), "clip.mp4", "clip-1.mp4", ClipKind.Video, 4_000);
        edits = WithEveryLook(edits, new TimeRange(9_000, 12_000));

        var without = edits.WithoutClip(edits.Clips[0].Id);

        Assert.All(TimesOf(without.Looks), time => Assert.Equal(new TimeRange(9_000, 12_000), time));
        Assert.Equal(new TimeRange(9_000, SOURCE_MS), without.LookInResult(without.Looks.Captions[0].Shown));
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
