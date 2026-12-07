using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using NotPad.Core;
using NotPad.Core.Models;
using NotPad.Core.Recording;
using NotPad.ViewModels;
using NotPad.Views;
using NotPad.Views.Controls;
using Xunit;

namespace NotPad.Tests;

/// <summary>
/// The recording editor's sound section through the real shell: the waveform of an MP4 with sound, the "no sound" line
/// for a silent MP4 or a .nxrec, and an MP4 playing with its picture moving and the playhead following.
/// </summary>
public sealed class SoundLaneTests
{
    private const int WIDTH = 64;
    private const int HEIGHT = 48;
    private const int FRAME_COUNT = 20;
    private const int FRAME_SPACING_MS = 100;
    private const int MP4_SECONDS = 3;
    private const int MP4_WIDTH = 320;
    private const int MP4_HEIGHT = 240;

    [Fact]
    public Task Mp4WithSound_ShowsItsWaveformUnderTheTimelineAsync() =>
        HeadlessShell.RunAsync(async (_, viewModel, services) =>
        {
            if (TestFfmpeg.Path == null)
            {
                return;
            }

            var noteId = await ActiveNoteAsync(viewModel);
            var original = await AddMp4Async(services, noteId, withAudio: true);
            await viewModel.Attachments.LoadAsync(noteId, CancellationToken.None);

            var (window, editor) = await OpenFromTileAsync(viewModel, original.Id);
            await HeadlessShell.SettleUntilAsync(() => editor.HasSound);

            var lane = LaneOf(window);
            using (window.CaptureRenderedFrame())
            {
                Assert.True(lane.IsShowingWaveform);
                Assert.True(lane.DrawnColumns > 0);
            }

            Assert.Equal(string.Empty, editor.SoundStatusText);
            Assert.True(editor.TogglePlayCommand.CanExecute(null));

            // With sound, M mutes and the volume is there to set.
            Assert.True(editor.CanMute);
            HeadlessShell.Press(window, PhysicalKey.M, RawInputModifiers.None);
            Assert.True(editor.IsMuted);
            Assert.True(window.FindControl<Slider>("VolumeSlider")!.IsEffectivelyVisible);
            window.Close();
        });

    [Fact]
    public Task Mp4WithoutSound_SaysThereIsNoSoundAsync() =>
        HeadlessShell.RunAsync(async (_, viewModel, services) =>
        {
            if (TestFfmpeg.Path == null)
            {
                return;
            }

            var noteId = await ActiveNoteAsync(viewModel);
            var original = await AddMp4Async(services, noteId, withAudio: false);
            await viewModel.Attachments.LoadAsync(noteId, CancellationToken.None);

            var (window, editor) = await OpenFromTileAsync(viewModel, original.Id);
            await HeadlessShell.SettleUntilAsync(() => !editor.IsSoundLoading && editor.SoundStatusText == VideoEditorViewModel.NO_SOUND_TEXT);

            var lane = LaneOf(window);
            using (window.CaptureRenderedFrame())
            {
                Assert.False(lane.IsShowingWaveform);
                Assert.Equal(VideoEditorViewModel.NO_SOUND_TEXT, lane.StatusText);
            }

            Assert.False(editor.HasSound);

            // Nothing to mute: M does nothing, the speaker is greyed and says why, and there is no volume to set.
            HeadlessShell.Press(window, PhysicalKey.M, RawInputModifiers.None);
            Assert.False(editor.IsMuted);
            var mute = window.FindControl<Button>("MuteButton")!;
            Assert.False(mute.IsEffectivelyEnabled);
            Assert.Contains("no sound", ToolTip.GetTip(mute) as string, StringComparison.Ordinal);
            Assert.False(window.FindControl<Slider>("VolumeSlider")!.IsEffectivelyVisible);
            window.Close();
        });

    [Fact]
    public Task Nxrec_SaysThereIsNoSoundAsync() =>
        HeadlessShell.RunAsync(async (_, viewModel, services) =>
        {
            var noteId = await ActiveNoteAsync(viewModel);
            var original = await AddNxrecAsync(services, noteId);
            await viewModel.Attachments.LoadAsync(noteId, CancellationToken.None);

            var (window, editor) = await OpenFromTileAsync(viewModel, original.Id);

            var lane = LaneOf(window);
            using (window.CaptureRenderedFrame())
            {
                Assert.False(lane.IsShowingWaveform);
                Assert.Equal(VideoEditorViewModel.NO_SOUND_TEXT, lane.StatusText);
            }

            Assert.False(editor.HasSound);
            window.Close();
        });

    [Fact]
    public Task Mp4_Plays_SkippingTheCutAndStoppingAtTheEndAsync() =>
        HeadlessShell.RunAsync(async (_, viewModel, services) =>
        {
            if (TestFfmpeg.Path == null)
            {
                return;
            }

            var noteId = await ActiveNoteAsync(viewModel);
            var original = await AddMp4Async(services, noteId, withAudio: true);
            await viewModel.Attachments.LoadAsync(noteId, CancellationToken.None);

            var (window, editor) = await OpenFromTileAsync(viewModel, original.Id);
            await HeadlessShell.SettleUntilAsync(() => editor.HasSound);
            editor.IsMuted = true;

            // Cut [1000, 2000): playing from the start must never put the playhead inside it.
            editor.SeekTo(1_000);
            HeadlessShell.Press(window, PhysicalKey.I, RawInputModifiers.None);
            editor.SeekTo(2_000);
            HeadlessShell.Press(window, PhysicalKey.O, RawInputModifiers.None);
            HeadlessShell.Press(window, PhysicalKey.Delete, RawInputModifiers.None);
            Assert.Equal(2, editor.KeptRanges.Count);
            editor.SeekTo(0);

            var sawInCut = false;
            var sawAfterCut = false;
            void Watch(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
            {
                if (e.PropertyName == nameof(VideoEditorViewModel.PositionMs) && editor.IsPlaying)
                {
                    sawInCut |= editor.PositionMs >= 1_050 && editor.PositionMs < 1_950;
                    sawAfterCut |= editor.PositionMs >= 2_000;
                }
            }

            editor.PropertyChanged += Watch;
            editor.TogglePlayCommand.Execute(null);
            Assert.True(editor.IsPlaying);
            await HeadlessShell.SettleUntilAsync(() => editor.Preview is WriteableBitmap { PixelSize.Width: MP4_WIDTH } && editor.PositionMs > 200);
            await HeadlessShell.SettleUntilAsync(() => !editor.IsPlaying);
            editor.PropertyChanged -= Watch;

            Assert.False(sawInCut);
            Assert.True(sawAfterCut);
            Assert.Equal(editor.DurationMs, editor.PositionMs, 1);
            window.Close();
        });

    [Fact]
    public Task Waveform_SeeksTheEditorAndZoomsWithTheTimelineAsync() =>
        HeadlessShell.RunAsync(async (_, viewModel, services) =>
        {
            if (TestFfmpeg.Path == null)
            {
                return;
            }

            var noteId = await ActiveNoteAsync(viewModel);
            var original = await AddMp4Async(services, noteId, withAudio: true);
            await viewModel.Attachments.LoadAsync(noteId, CancellationToken.None);

            var (window, editor) = await OpenFromTileAsync(viewModel, original.Id);
            await HeadlessShell.SettleUntilAsync(() => editor.HasSound);
            var lane = LaneOf(window);
            var timeline = Assert.Single(window.GetVisualDescendants().OfType<EditTimeline>());
            var scroll = window.GetVisualDescendants().OfType<ScrollBar>().Single(bar => bar.Name == "TimelineScroll");
            Assert.Same(editor.Viewport, lane.Viewport);
            Assert.Same(editor.Viewport, timeline.Viewport);
            Assert.False(scroll.IsVisible);

            // A click two thirds of the way along the waveform puts the editor's playhead there.
            var x = EditTimeline.XAtMs(2_000, lane.Bounds.Width, editor.DurationMs);
            var point = lane.TranslatePoint(new Point(x, lane.Bounds.Height / 2), window)!.Value;
            window.MouseDown(point, MouseButton.Left, RawInputModifiers.None);
            window.MouseUp(point, MouseButton.Left, RawInputModifiers.None);
            await HeadlessShell.SettleUntilAsync(() => Math.Abs(editor.PositionMs - 2_000) < 1);

            // Ctrl+wheel over the waveform zooms both lanes; the scroll bar appears for the rest.
            window.MouseWheel(point, new Vector(0, 1), RawInputModifiers.Control);
            Dispatcher.UIThread.RunJobs();
            Assert.True(editor.Viewport.IsZoomed);
            Assert.True(scroll.IsVisible);
            Assert.Equal(editor.Viewport.MaxStartMs, scroll.Maximum);
            Assert.NotEqual("Whole recording", editor.ZoomText);

            // 0 shows the whole recording again; + and - zoom from the keyboard.
            HeadlessShell.Press(window, PhysicalKey.Digit0, RawInputModifiers.None);
            Assert.False(editor.Viewport.IsZoomed);
            Assert.False(scroll.IsVisible);
            HeadlessShell.Press(window, PhysicalKey.Equal, RawInputModifiers.None);
            Assert.True(editor.Viewport.IsZoomed);
            HeadlessShell.Press(window, PhysicalKey.Minus, RawInputModifiers.None);
            Assert.False(editor.Viewport.IsZoomed);

            // The picture is bounded by twice the recording's own size, not by whichever bitmap is showing.
            var image = window.GetVisualDescendants().OfType<Image>().Single(item => item.Name == "PreviewImage");
            Assert.Equal(MP4_WIDTH * VideoEditorViewModel.PREVIEW_UPSCALE_LIMIT, image.MaxWidth);
            Assert.Equal(MP4_HEIGHT * VideoEditorViewModel.PREVIEW_UPSCALE_LIMIT, image.MaxHeight);
            window.Close();
        });

    private static WaveformLane LaneOf(Window window) => Assert.Single(window.GetVisualDescendants().OfType<WaveformLane>());

    private static async Task<(VideoEditorWindow Window, VideoEditorViewModel Editor)> OpenFromTileAsync(MainWindowViewModel viewModel, Guid attachmentId)
    {
        VideoEditorWindow? opened = null;
        void Capture(VideoEditorWindow window, RoutedEventArgs _) => opened = window;
        using var subscription = Window.WindowOpenedEvent.AddClassHandler<VideoEditorWindow>(Capture);

        var tile = Assert.Single(viewModel.Attachments.Items, item => item.Id == attachmentId);
        tile.EditVideoCommand.Execute(null);
        await HeadlessShell.SettleUntilAsync(() => opened?.DataContext is VideoEditorViewModel { DurationMs: > 0, IsLoading: false });
        Dispatcher.UIThread.RunJobs();

        return (opened!, (VideoEditorViewModel)opened!.DataContext!);
    }

    private static async Task<Guid> ActiveNoteAsync(MainWindowViewModel viewModel)
    {
        if (viewModel.Attachments.NoteId is { } noteId)
        {
            return noteId;
        }

        IShellHost host = viewModel;
        await host.OpenNoteForCaptureAsync(CancellationToken.None);
        return viewModel.Attachments.NoteId ?? throw new InvalidOperationException("No note to attach to.");
    }

    private static async Task<Attachment> AddNxrecAsync(AppServices services, Guid noteId)
    {
        var storedName = FileNameSanitizer.CreateStoredName(Guid.NewGuid(), AppConstants.RECORDING_EXTENSION);
        var frame = services.Codec.EncodeJpeg(new byte[WIDTH * HEIGHT * 4], WIDTH, HEIGHT, WIDTH * 4, 80, 0);
        long size;
        await using (var staging = services.FileStore.BeginWrite(storedName))
        {
            using (var writer = RecordingWriter.Create(staging.Stream, WIDTH, HEIGHT, RecordingCodec.Jpeg, DateTime.UtcNow, leaveOpen: true))
            {
                for (var index = 0; index < FRAME_COUNT; index++)
                {
                    writer.WriteFrame(index * FRAME_SPACING_MS, frame);
                }

                writer.Complete(FRAME_COUNT * FRAME_SPACING_MS);
            }

            size = await staging.CommitAsync();
        }

        return await services.Attachments.AddRecordingAsync(
            noteId,
            "clip",
            new RecordingResult(storedName, size, WIDTH, HEIGHT, FRAME_COUNT, FRAME_COUNT * FRAME_SPACING_MS, false, RecordingOutcome.Committed));
    }

    private static async Task<Attachment> AddMp4Async(AppServices services, Guid noteId, bool withAudio)
    {
        var storedName = FileNameSanitizer.CreateStoredName(Guid.NewGuid(), AppConstants.MP4_EXTENSION);
        await TestFfmpeg.MakeClipAsync(
            services.FileStore.GetFullPath(storedName), MP4_SECONDS, MP4_WIDTH, MP4_HEIGHT, 30, withAudio, fragmented: false, CancellationToken.None);
        return await services.Attachments.AddRecordingAsync(
            noteId,
            "demo.mp4",
            new RecordingResult(
                storedName, services.FileStore.GetSize(storedName), MP4_WIDTH, MP4_HEIGHT, 0, MP4_SECONDS * 1_000, false, RecordingOutcome.Committed));
    }
}
