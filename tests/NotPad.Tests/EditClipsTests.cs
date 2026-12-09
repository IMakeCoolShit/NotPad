using NotPad.Core;
using NotPad.Core.Data;
using NotPad.Core.Imaging;
using NotPad.Core.Models;
using NotPad.Core.Recording;
using NotPad.Core.Recording.Editing;
using NotPad.Core.Recording.Editing.Playback;
using NotPad.Core.Services;
using NotPad.Core.Storage;
using Xunit;

namespace NotPad.Tests;

/// <summary>Clips after the recording, and the edit kept between sessions.</summary>
/// <remarks>
/// The bug classes are source time that drifts when a clip comes or goes (a caption or cut landing on the wrong moment),
/// a clip leaving a trace once taken away, a kept edit that comes back different or on the wrong recording, and a
/// saved video whose length does not match what the editor showed. Real ffmpeg is used for the videos themselves.
/// </remarks>
public sealed class EditClipsTests : IAsyncLifetime
{
    private const long RECORDING_MS = 10_000;

    private readonly TestEnvironment _environment = new();
    private readonly NoteRepository _notes;
    private readonly AttachmentFileStore _fileStore;
    private readonly AttachmentService _attachments;
    private Guid _noteId;

    public EditClipsTests()
    {
        _notes = new NoteRepository(_environment.ConnectionFactory);
        _fileStore = new AttachmentFileStore(_environment.Paths, _environment.Log);
        _attachments = new AttachmentService(
            new AttachmentRepository(_environment.ConnectionFactory), _notes, _fileStore, _environment.Paths, _environment.Log);
    }

    public async Task InitializeAsync()
    {
        await _environment.MigrateAsync(CancellationToken.None);
        Note note = new() { Title = "host", Content = string.Empty, CreatedUtc = DateTime.UtcNow, UpdatedUtc = DateTime.UtcNow };
        await _notes.InsertAsync(note, CancellationToken.None);
        _noteId = note.Id;
    }

    public Task DisposeAsync()
    {
        _environment.Dispose();
        return Task.CompletedTask;
    }

    [Fact]
    public void WithClip_AppendsAPartOfItsOwn_PlayedLast()
    {
        var id = Guid.NewGuid();
        var edits = EditDecisionList.Whole(RECORDING_MS).WithClip(id, "b.mp4", "clip-b.mp4", ClipKind.Video, 4_000);

        Assert.Equal(14_000, edits.SourceDurationMs);
        Assert.Equal(RECORDING_MS, edits.RecordingDurationMs);
        Assert.Equal(14_000, edits.ResultDurationMs);
        Assert.Equal([new TimeRange(0, 10_000), new TimeRange(10_000, 14_000)], edits.Segments);
        Assert.True(edits.HasChanges);
        Assert.Equal(id, edits.ClipAt(12_000)?.Id);
        Assert.Null(edits.ClipAt(9_999));
    }

    [Fact]
    public void WithClip_AfterAMove_PlaysAfterEverything()
    {
        var edits = EditDecisionList.Whole(RECORDING_MS).Split(5_000);
        edits = edits.MovePart(new TimeRange(5_000, 10_000), 0).WithClip(Guid.NewGuid(), "b", "s", ClipKind.Video, 2_000);

        Assert.Equal([new TimeRange(5_000, 10_000), new TimeRange(0, 5_000), new TimeRange(10_000, 12_000)], edits.PartOrder);
    }

    [Fact]
    public void WithoutClip_LeavesNoTrace_AndMovesLaterTimesBack()
    {
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var whole = EditDecisionList.Whole(RECORDING_MS);
        var edits = whole.WithClip(first, "a", "sa", ClipKind.Video, 4_000).WithClip(second, "b", "sb", ClipKind.Picture, 5_000);
        var caption = new Caption(Guid.NewGuid(), "on b", CaptionPlacement.Bottom, CaptionSize.Medium, new TimeRange(15_000, 17_000));
        var onFirst = new Caption(Guid.NewGuid(), "on a", CaptionPlacement.Bottom, CaptionSize.Medium, new TimeRange(11_000, 12_000));
        edits = edits.WithLooks(edits.Looks.WithCaption(caption).WithCaption(onFirst))
            .Cut(12_000, 13_000)
            .SpeedUp(15_000, 16_000, 2)
            .WithTransition(14_000, TransitionKind.Crossfade, 500)
            .WithTransition(10_000, TransitionKind.Crossfade, 500);

        var removed = edits.WithoutClip(first);

        Assert.Equal(15_000, removed.SourceDurationMs);
        Assert.Equal([new TimeRange(0, 15_000)], removed.Kept);
        Assert.Equal([10_000L], removed.SplitPoints);

        // Captions are timeline items: taking a clip away, as in CapCut, leaves them where they are.
        Assert.Equal([caption, onFirst], removed.Looks.Captions);
        Assert.Equal([new SpeedRange(new TimeRange(11_000, 12_000), 2)], removed.SpedUp);
        var transition = Assert.Single(removed.Transitions);
        Assert.Equal(10_000, transition.AtMs);
        var clip = Assert.Single(removed.Clips);
        Assert.Equal(new TimeRange(10_000, 15_000), clip.Range);

        // Taking the last clip away too is the recording alone again: nothing left to save but the captions.
        var alone = removed.WithoutClip(second);
        Assert.Equal(RECORDING_MS, alone.SourceDurationMs);
        Assert.False(alone.WithLooks(PictureLooks.None).HasChanges);
    }

    [Fact]
    public async Task KeptEdit_ComesBackTheSame_OnlyForItsRecordingAsync()
    {
        EditProjectStore store = new(_environment.Paths.RootDirectory, NullLogSink.Instance);
        var source = Guid.NewGuid();
        var edits = EditDecisionList.Whole(RECORDING_MS)
            .Cut(1_000, 2_000)
            .Split(5_000)
            .Mute(6_000, 7_000)
            .SpeedUp(7_000, 8_000, 4)
            .SetVolume(3_000, 4_000, 0.5)
            .WithPartFade(5_000, FadeEdge.In, 400)
            .WithTransition(2_000, TransitionKind.DipToBlack, 400)
            .WithSound(new SoundCleanup(ReduceNoise: true))
            .WithMusic(new BackgroundMusic("C:/music.wav", "music.wav", 20_000, 0.7));
        edits = edits.WithLooks(edits.Looks
            .WithCaption(new Caption(Guid.NewGuid(), "Hello", CaptionPlacement.Top, CaptionSize.Large, new TimeRange(0, 3_000), new LookMotion(LookAnimation.Pop, 400), CaptionCard.Headline, "sub"))
            .WithMark(new PictureMark(Guid.NewGuid(), MarkShape.Arrow, new PictureRect(0.1, 0.1, 0.2, 0.2), ArrowTip.TopRight, MarkColor.Yellow, MarkThickness.Thick, new TimeRange(0, 2_000)))
            .WithZoom(new PictureZoom(Guid.NewGuid(), new PictureRect(0.2, 0.2, 0.4, 0.4), new TimeRange(3_000, 6_000)))
            .WithHidden(new HiddenArea(Guid.NewGuid(), new PictureRect(0.5, 0.5, 0.1, 0.1), HideStyle.Solid, new TimeRange(0, 9_000)))
            .WithCrop(new PictureRect(0, 0, 0.8, 0.8))
            .WithFades(fadeIn: true, fadeOut: false)
            .WithFadeLength(700));
        edits = edits.MovePart(edits.Segments[^1], 0);

        await store.SaveAsync(source, edits, CancellationToken.None);
        var back = await store.LoadAsync(source, RECORDING_MS, CancellationToken.None);

        Assert.NotNull(back);
        Assert.True(back.IsSameEdit(edits));
        Assert.True(store.Has(source));
        Assert.Null(await store.LoadAsync(source, RECORDING_MS + 5_000, CancellationToken.None));
        Assert.Null(await store.LoadAsync(Guid.NewGuid(), RECORDING_MS, CancellationToken.None));

        store.Forget(source);
        Assert.False(store.Has(source));
    }

    [Fact]
    public async Task KeptEdit_ClipWhoseVideoIsGone_IsDroppedAsync()
    {
        EditProjectStore store = new(_environment.Paths.RootDirectory, NullLogSink.Instance);
        var source = Guid.NewGuid();
        var edits = EditDecisionList.Whole(RECORDING_MS).WithClip(Guid.NewGuid(), "gone", "clip-gone.mp4", ClipKind.Video, 3_000).Cut(500, 900);

        await store.SaveAsync(source, edits, CancellationToken.None);
        var back = await store.LoadAsync(source, RECORDING_MS, CancellationToken.None);

        Assert.NotNull(back);
        Assert.Empty(back.Clips);
        Assert.Equal(RECORDING_MS, back.SourceDurationMs);
        Assert.Equal([new TimeRange(0, 500), new TimeRange(900, RECORDING_MS)], back.Kept);
    }

    [Fact]
    public async Task KeptEdit_Unreadable_IsSetAsideAsync()
    {
        EditProjectStore store = new(_environment.Paths.RootDirectory, NullLogSink.Instance);
        var source = Guid.NewGuid();
        Directory.CreateDirectory(store.FolderFor(source));
        await File.WriteAllTextAsync(Path.Combine(store.FolderFor(source), "project.json"), "{ not json");

        Assert.Null(await store.LoadAsync(source, RECORDING_MS, CancellationToken.None));
    }

    [Fact]
    public void GuideSeen_IsRemembered()
    {
        EditProjectStore store = new(_environment.Paths.RootDirectory, NullLogSink.Instance);
        Assert.False(store.IsGuideSeen);

        store.RememberGuideSeen();

        Assert.True(new EditProjectStore(_environment.Paths.RootDirectory, NullLogSink.Instance).IsGuideSeen);
    }

    [Fact]
    public void SegmentArguments_OtherShape_FitsOverABlurredFill()
    {
        var same = string.Join(' ', ClipReel.SegmentArguments("in.mp4", isPicture: false, hasAudio: true, (1280, 720), 1920, 1080, 3_000, "out.mp4"));
        var other = string.Join(' ', ClipReel.SegmentArguments("in.png", isPicture: true, hasAudio: false, (800, 800), 1920, 1080, 5_000, "out.mp4"));

        Assert.DoesNotContain("boxblur", same, StringComparison.Ordinal);
        Assert.Contains("[0:a:0]", same, StringComparison.Ordinal);
        Assert.Contains("boxblur", other, StringComparison.Ordinal);
        Assert.Contains("anullsrc", other, StringComparison.Ordinal);
        Assert.Contains("-loop 1", other, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AddClips_ThenSave_ResultHasEveryClipAtTheRecordingsSizeAsync()
    {
        if (TestFfmpeg.Path == null)
        {
            return;
        }

        var recording = await AddMp4Async("recording.mp4", 3, 320, 240);
        var other = await AddMp4Async("other.mp4", 2, 640, 360);
        var picturePath = Path.Combine(_environment.Paths.RootDirectory, "still.png");
        await File.WriteAllBytesAsync(picturePath, new SkiaImageCodec().EncodePng(Enumerable.Repeat((byte)200, 40 * 60 * 4).ToArray(), 40, 60, 40 * 4, 0));
        var service = NewService();

        var choices = await service.ListClipChoicesAsync(_noteId, recording.Id, CancellationToken.None);
        var choice = Assert.Single(choices);
        Assert.Equal(ClipKind.Video, choice.Kind);
        Assert.Equal(other.DisplayName, choice.Name);

        var recordingMs = 3_000;
        var (segment, length) = await service.MakeClipAsync(recording, choice, recordingMs, null, CancellationToken.None);
        Assert.InRange(length, 1_900, 2_100);
        var (pictureSegment, pictureLength) = await service.MakeClipAsync(
            recording, new ClipChoice("still.png", picturePath, ClipKind.Picture, null), recordingMs, null, CancellationToken.None);
        Assert.Equal(ClipReel.PICTURE_MS, pictureLength);

        var edits = EditDecisionList.Whole(recordingMs)
            .WithClip(Guid.NewGuid(), choice.Name, segment, ClipKind.Video, length)
            .WithClip(Guid.NewGuid(), "still.png", pictureSegment, ClipKind.Picture, pictureLength);
        edits = edits.Trim(500, edits.SourceDurationMs - 1_000).WithTransition(edits.Clips[0].Range.StartMs, TransitionKind.Crossfade, 300);

        using (var frames = await service.OpenWithClipsAsync(recording, edits, CancellationToken.None))
        {
            Assert.Equal(320, frames.Width);
            Assert.Equal(240, frames.Height);
            Assert.InRange(frames.DurationMs, edits.SourceDurationMs - 150, edits.SourceDurationMs + 150);
        }

        var saved = await service.SaveAsync(recording, edits, VideoSaveOptions.Default, _noteId, "recording (edited).mp4", null, CancellationToken.None);

        Assert.Equal(320, saved.Width);
        Assert.InRange(saved.DurationMs ?? 0, edits.ResultDurationMs - 250, edits.ResultDurationMs + 250);
        Assert.True(_fileStore.Exists(recording.FileName));
    }

    [Theory]
    [InlineData((int)SaveShape.Tall, 1080, 1920)]
    [InlineData((int)SaveShape.Square, 1080, 1080)]
    [InlineData((int)SaveShape.Wide, 1920, 1080)]
    public async Task SaveForAShape_FillsThatPicture_OverABlurAsync(int shapeValue, int width, int height)
    {
        var shape = (SaveShape)shapeValue;
        if (TestFfmpeg.Path == null)
        {
            return;
        }

        var recording = await AddMp4Async("recording.mp4", 2, 320, 240);
        var edits = EditDecisionList.Whole(2_000).Cut(500, 1_000);

        var saved = await NewService().SaveAsync(
            recording, edits, new VideoSaveOptions(Shape: shape), _noteId, "recording (edited).mp4", null, CancellationToken.None);

        Assert.Equal((width, height), (saved.Width, saved.Height));
        Assert.InRange(saved.DurationMs ?? 0, 1_300, 1_700);
    }

    [Fact]
    public async Task SaveAsGif_AddsAPictureWithoutSoundAsync()
    {
        if (TestFfmpeg.Path == null)
        {
            return;
        }

        var recording = await AddMp4Async("recording.mp4", 2, 320, 240);

        var saved = await NewService().SaveAsync(
            recording, EditDecisionList.Whole(2_000).Trim(0, 1_000), new VideoSaveOptions(Shape: SaveShape.Gif), _noteId, "recording (edited).mp4", null,
            CancellationToken.None);

        Assert.Equal(AttachmentKind.Image, saved.Kind);
        Assert.Equal("image/gif", saved.ContentType);
        Assert.StartsWith("recording (edited)", saved.DisplayName, StringComparison.Ordinal);
        Assert.Equal(320, saved.Width);
    }

    [Fact]
    public void ShapeArguments_GifHasNoSound_ShapesFitOverBlur()
    {
        var edits = EditDecisionList.Whole(2_000).WithMusic(new BackgroundMusic("m.wav", "m.wav", 5_000));
        var gif = string.Join(' ', Mp4Cutter.BuildArguments("in.mp4", edits, true, FfmpegArgumentsBuilder.LIBX264, "out.gif", new VideoSaveOptions(Shape: SaveShape.Gif), 240, 320));
        var tall = string.Join(' ', Mp4Cutter.BuildArguments("in.mp4", edits, true, FfmpegArgumentsBuilder.LIBX264, "out.mp4", new VideoSaveOptions(Shape: SaveShape.Tall), 240, 320));

        Assert.Contains("palettegen", gif, StringComparison.Ordinal);
        Assert.Contains("-an", gif, StringComparison.Ordinal);
        Assert.DoesNotContain("m.wav", gif, StringComparison.Ordinal);
        Assert.Contains("1080:1920", tall, StringComparison.Ordinal);
        Assert.Contains("boxblur", tall, StringComparison.Ordinal);
        Assert.Contains("m.wav", tall, StringComparison.Ordinal);
    }

    [Fact]
    public async Task MovingZoom_SavesAndComesBack_WithItsGlideInTheFilterAsync()
    {
        var edits = EditDecisionList.Whole(4_000);
        edits = edits.WithLooks(edits.Looks.WithZoom(
            new PictureZoom(Guid.NewGuid(), new PictureRect(0, 0, 0.5, 0.5), new TimeRange(0, 4_000), new PictureRect(0.5, 0.5, 0.5, 0.5))));
        var arguments = string.Join(' ', Mp4Cutter.BuildArguments("in.mp4", edits, false, FfmpegArgumentsBuilder.LIBX264, "out.mp4", null, 240, 320));

        Assert.Contains("perspective", arguments, StringComparison.Ordinal);
        Assert.Contains("(0+0.5*", arguments, StringComparison.Ordinal);

        EditProjectStore store = new(_environment.Paths.RootDirectory, NullLogSink.Instance);
        var source = Guid.NewGuid();
        await store.SaveAsync(source, edits, CancellationToken.None);
        var back = await store.LoadAsync(source, 4_000, CancellationToken.None);
        Assert.True(Assert.Single(back!.Looks.Zooms).Moves);

        if (TestFfmpeg.Path == null)
        {
            return;
        }

        var recording = await AddMp4Async("recording.mp4", 4, 320, 240);
        var saved = await NewService().SaveAsync(recording, edits, VideoSaveOptions.Default, _noteId, "recording (edited).mp4", null, CancellationToken.None);
        Assert.InRange(saved.DurationMs ?? 0, 3_750, 4_250);
    }

    [Fact]
    public async Task Excerpt_OfThePartAfterAClip_IsThatStretchOfTheWorkingVideo_AndSavesAsync()
    {
        if (TestFfmpeg.Path == null)
        {
            return;
        }

        var recording = await AddMp4Async("recording.mp4", 3, 320, 240);
        var service = NewService();

        // A duplicate of 1-2 s of the recording, with nothing added yet: the recording's own stretch is made first.
        var edits = EditDecisionList.Whole(3_000).Split(1_000).Split(2_000);
        var (segment, length) = await service.MakeExcerptAsync(recording, edits, new TimeRange(1_000, 2_000), null, CancellationToken.None);
        Assert.InRange(length, 950, 1_050);
        var withCopy = edits.WithClip(Guid.NewGuid(), "copy", segment, ClipKind.Video, length);
        withCopy = withCopy.MovePart(withCopy.Clips[0].Range, 2);

        var saved = await service.SaveAsync(recording, withCopy, VideoSaveOptions.Default, _noteId, "recording (edited).mp4", null, CancellationToken.None);
        Assert.InRange(saved.DurationMs ?? 0, 3_750, 4_250);
    }

    [Fact]
    public async Task Join_AskedForTwiceAtOnce_GivesOneWholeVideoAsync()
    {
        if (TestFfmpeg.Path == null)
        {
            return;
        }

        var recording = await AddMp4Async("recording.mp4", 2, 320, 240);
        var other = await AddMp4Async("other.mp4", 2, 320, 240);
        var service = NewService();
        var choice = Assert.Single(await service.ListClipChoicesAsync(_noteId, recording.Id, CancellationToken.None));
        var (segment, length) = await service.MakeClipAsync(recording, choice, 2_000, null, CancellationToken.None);
        var edits = EditDecisionList.Whole(2_000).WithClip(Guid.NewGuid(), choice.Name, segment, ClipKind.Video, length);

        // The editor opening the joined video while a save asks for it too: two ffmpegs on one file broke it.
        var opening = Enumerable.Range(0, 4).Select(_ => service.OpenWithClipsAsync(recording, edits, CancellationToken.None)).ToList();
        foreach (var frames in await Task.WhenAll(opening))
        {
            Assert.InRange(frames.DurationMs, 3_850, 4_150);
            frames.Dispose();
        }

        var saved = await service.SaveAsync(recording, edits, VideoSaveOptions.Default, _noteId, "recording (edited).mp4", null, CancellationToken.None);
        Assert.InRange(saved.DurationMs ?? 0, 3_750, 4_250);
    }

    [Fact]
    public async Task VoiceOver_IsMixedAtItsMoment_UnderMusicThatDucks_AndComesBackAsync()
    {
        VoiceOver voice = new(Guid.NewGuid(), "voice.mp4", "voice.mp4", 1_000, 1_500, 1.5);
        var edits = EditDecisionList.Whole(3_000).WithMusic(new BackgroundMusic("m.wav", "m.wav", 5_000)).WithVoice(voice);
        var arguments = string.Join(' ', Mp4Cutter.BuildArguments("in.mp4", edits, true, FfmpegArgumentsBuilder.LIBX264, "out.mp4", null, 240, 320));
        var playback = string.Join(' ', VoiceMixer.Arguments(new PlaybackVoices([voice], 1_000), 48_000, 2, 1));

        Assert.Contains("voice.mp4", arguments, StringComparison.Ordinal);
        Assert.Contains("adelay=delays=1500", arguments, StringComparison.Ordinal);
        Assert.Contains("sidechaincompress", arguments, StringComparison.Ordinal);
        Assert.Contains("adelay=delays=1500", playback, StringComparison.Ordinal);
        Assert.Contains("atrim=start=1", playback, StringComparison.Ordinal);
        Assert.Equal(1_500, Assert.Single(edits.WithVoice(voice with { AtResultMs = -5 }).WithVoice(voice).Voices).AtResultMs);
        Assert.Empty(edits.WithoutVoice(voice.Id).Voices);

        EditProjectStore store = new(_environment.Paths.RootDirectory, NullLogSink.Instance);
        var source = Guid.NewGuid();
        await store.SaveAsync(source, edits, CancellationToken.None);
        var back = await store.LoadAsync(source, 3_000, CancellationToken.None);
        Assert.Equal(voice, Assert.Single(back!.Voices));

        if (TestFfmpeg.Path == null)
        {
            return;
        }

        var recording = await AddMp4Async("recording.mp4", 3, 320, 240);
        var voicePath = Path.Combine(_environment.Paths.RootDirectory, "voice.mp4");
        await TestFfmpeg.MakeClipAsync(voicePath, 1, 64, 48, 30, withAudio: true, fragmented: false, CancellationToken.None);
        var spoken = EditDecisionList.Whole(3_000).WithVoice((voice with { Path = voicePath }).TrimmedTo(1_700, 2_300));

        var saved = await NewService().SaveAsync(recording, spoken, VideoSaveOptions.Default, _noteId, "recording (edited).mp4", null, CancellationToken.None);

        Assert.InRange(saved.DurationMs ?? 0, 2_750, 3_250);
    }

    private RecordingEditService NewService() =>
        new(_fileStore,
            _attachments,
            new Mp4Cutter(new FfmpegCapabilities(NullLogSink.Instance, TimeProvider.System), NullLogSink.Instance),
            () => TestFfmpeg.Path,
            NullLogSink.Instance,
            new EditProjectStore(_environment.Paths.RootDirectory, NullLogSink.Instance),
            new Mp4Exporter(new SkiaImageCodec(), NullLogSink.Instance));

    private async Task<Attachment> AddMp4Async(string name, int seconds, int width, int height)
    {
        var storedName = FileNameSanitizer.CreateStoredName(Guid.NewGuid(), AppConstants.MP4_EXTENSION);
        await TestFfmpeg.MakeClipAsync(_fileStore.GetFullPath(storedName), seconds, width, height, 30, withAudio: true, fragmented: false, CancellationToken.None);
        return await _attachments.AddRecordingAsync(
            _noteId,
            name,
            new RecordingResult(storedName, _fileStore.GetSize(storedName), width, height, 0, seconds * 1_000, false, RecordingOutcome.Committed));
    }
}
