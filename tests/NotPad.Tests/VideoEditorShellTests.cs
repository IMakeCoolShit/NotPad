using System.Globalization;
using System.Security.Cryptography;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Headless;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using NotPad.Core;
using NotPad.Core.Models;
using NotPad.Core.Recording;
using NotPad.Core.Recording.Editing;
using NotPad.ViewModels;
using NotPad.Views;
using NotPad.Views.Controls;
using NotPad.Views.Dialogs;
using Xunit;

namespace NotPad.Tests;

/// <summary>
/// The recording editor through the real shell: opened from a tile or the viewer, edited with its keys, saved as a
/// new attachment beside an untouched original, and asking before unsaved cuts are dropped.
/// </summary>
public sealed class VideoEditorShellTests
{
    private const int WIDTH = 64;
    private const int HEIGHT = 48;
    private const int FRAME_COUNT = 20;
    private const int FRAME_SPACING_MS = 100;
    private const int DURATION_MS = FRAME_COUNT * FRAME_SPACING_MS;
    private const int MP4_SECONDS = 3;

    [Fact]
    public Task Nxrec_TrimAndCutWithKeys_SavesANewRecordingAndLeavesTheOriginalAsync() =>
        HeadlessShell.RunAsync(async (_, viewModel, services) =>
        {
            var noteId = await ActiveNoteAsync(viewModel);
            var original = await AddNxrecAsync(services, noteId);
            await viewModel.Attachments.LoadAsync(noteId, CancellationToken.None);
            var hashBefore = Hash(services, original);

            var (window, editor) = await OpenFromTileAsync(viewModel, original.Id);

            // Trim to [200, 1800), then cut [600, 1000): 1200 ms of the 2000 kept.
            Mark(window, editor, 200, 1_800);
            HeadlessShell.Press(window, PhysicalKey.T, RawInputModifiers.None);
            Mark(window, editor, 600, 1_000);
            HeadlessShell.Press(window, PhysicalKey.Delete, RawInputModifiers.None);
            Assert.Equal(2, editor.KeptRanges.Count);

            // Undo puts the cut back and redo takes it out again.
            HeadlessShell.Press(window, PhysicalKey.Z, RawInputModifiers.Control);
            Assert.Single(editor.KeptRanges);
            HeadlessShell.Press(window, PhysicalKey.Y, RawInputModifiers.Control);
            Assert.Equal(2, editor.KeptRanges.Count);

            PressClosingKey(window, PhysicalKey.S, RawInputModifiers.Control);
            await HeadlessShell.SettleUntilAsync(() => !window.IsVisible && viewModel.Attachments.Items.Count == 2);

            var attachments = await services.Attachments.ListAsync(noteId);
            var saved = Assert.Single(attachments, attachment => attachment.Id != original.Id);
            Assert.Equal(AttachmentKind.Recording, saved.Kind);
            Assert.Equal(1_200, saved.DurationMs);

            // The editor has closed, so the shell is what says the save landed, and as a new file.
            Assert.Equal(
                string.Format(CultureInfo.CurrentCulture, AttachmentsPanelViewModel.EDIT_SAVED_FORMAT, saved.DisplayName),
                viewModel.StatusBar.WarningText);
            using (var reader = RecordingReader.OpenFile(services.FileStore.GetFullPath(saved.FileName)))
            {
                Assert.Equal(1_200, reader.DurationMs);
            }

            Assert.Equal(hashBefore, Hash(services, original));
        });

    [Fact]
    public Task Nxrec_SplitTwice_ClickTheMiddlePart_Delete_SavesWithoutItAsync() =>
        HeadlessShell.RunAsync(async (_, viewModel, services) =>
        {
            var noteId = await ActiveNoteAsync(viewModel);
            var original = await AddNxrecAsync(services, noteId);
            await viewModel.Attachments.LoadAsync(noteId, CancellationToken.None);

            var (window, editor) = await OpenFromTileAsync(viewModel, original.Id);
            editor.SeekTo(600);
            HeadlessShell.Press(window, PhysicalKey.S, RawInputModifiers.None);
            editor.SeekTo(1_000);
            HeadlessShell.Press(window, PhysicalKey.S, RawInputModifiers.None);
            Assert.Equal(3, editor.Segments.Count);

            var timeline = window.FindControl<EditTimeline>("Timeline")!;
            var middle = timeline.TranslatePoint(
                new Point(EditTimeline.XAtMs(800, timeline.Bounds.Width, editor.DurationMs), EditTimeline.TRACK_TOP + 20), window)!.Value;
            window.MouseDown(middle, MouseButton.Left, RawInputModifiers.None);
            window.MouseUp(middle, MouseButton.Left, RawInputModifiers.None);
            Assert.Equal((600L, 1_000L), (editor.InMs!.Value, editor.OutMs!.Value));

            HeadlessShell.Press(window, PhysicalKey.Delete, RawInputModifiers.None);
            Assert.Equal(2, editor.KeptRanges.Count);
            Assert.Single(editor.Cuts);

            PressClosingKey(window, PhysicalKey.S, RawInputModifiers.Control);
            await HeadlessShell.SettleUntilAsync(() => !window.IsVisible && viewModel.Attachments.Items.Count == 2);

            var saved = Assert.Single(await services.Attachments.ListAsync(noteId), attachment => attachment.Id != original.Id);
            Assert.Equal(DURATION_MS - 400, saved.DurationMs);
        });

    [Fact]
    public Task Mp4_TrimAndCut_SavesANewVideoOfTheKeptLengthAsync() =>
        HeadlessShell.RunAsync(async (_, viewModel, services) =>
        {
            if (TestFfmpeg.Path == null)
            {
                return;
            }

            var noteId = await ActiveNoteAsync(viewModel);
            var original = await AddMp4Async(services, noteId);
            await viewModel.Attachments.LoadAsync(noteId, CancellationToken.None);
            var hashBefore = Hash(services, original);

            var (window, editor) = await OpenFromTileAsync(viewModel, original.Id);

            // Trim to [500, 2500), then cut [1000, 1500): 1500 ms kept.
            Mark(window, editor, 500, 2_500);
            HeadlessShell.Press(window, PhysicalKey.T, RawInputModifiers.None);
            Mark(window, editor, 1_000, 1_500);
            HeadlessShell.Press(window, PhysicalKey.Delete, RawInputModifiers.None);

            editor.SaveCommand.Execute(null);
            await HeadlessShell.SettleUntilAsync(() => !window.IsVisible && viewModel.Attachments.Items.Count == 2);

            var saved = Assert.Single(await services.Attachments.ListAsync(noteId), attachment => attachment.Id != original.Id);
            Assert.Equal(AppConstants.MP4_CONTENT_TYPE, saved.ContentType);
            Assert.InRange(saved.DurationMs ?? 0, 1_300, 1_700);
            Assert.True(services.FileStore.Exists(saved.FileName));
            Assert.Equal(hashBefore, Hash(services, original));
        });

    [Fact]
    public Task Close_WithUnsavedCuts_KeepsTheEdit_AndOpeningAgainCarriesOnAsync()
    {
        ScriptedDialogs dialogs = new() { ConfirmAnswer = false };
        return HeadlessShell.RunAsync(
            async (_, viewModel, services) =>
            {
                var noteId = await ActiveNoteAsync(viewModel);
                var original = await AddNxrecAsync(services, noteId);
                await viewModel.Attachments.LoadAsync(noteId, CancellationToken.None);

                var (window, editor) = await OpenFromTileAsync(viewModel, original.Id);
                Mark(window, editor, 400, 800);
                HeadlessShell.Press(window, PhysicalKey.Delete, RawInputModifiers.None);
                Assert.True(editor.HasUnsavedEdits);
                Assert.Equal("Close", editor.CloseText);

                // Nothing to lose: the edit is kept, so closing does not ask.
                window.Close();
                await HeadlessShell.SettleUntilAsync(() => !window.IsVisible);
                Assert.Empty(dialogs.Confirms);
                Assert.Single(await services.Attachments.ListAsync(noteId));
                await HeadlessShell.SettleUntilAsync(() => services.RecordingEdits.HasKeptEdit(original.Id));

                var (again, carried) = await OpenFromTileAsync(viewModel, original.Id);
                await HeadlessShell.SettleUntilAsync(() => carried.Cuts.Count == 1);
                Assert.Equal(new TimeRange(400, 800), new TimeRange(carried.Cuts[0].StartMs, carried.Cuts[0].EndMs));
                Assert.Equal(VideoEditorViewModel.RESUMED_NOTICE, carried.HintText);
                Assert.False(carried.ShowGuide);
                Assert.True(carried.UndoCommand.CanExecute(null));
                again.CloseWithoutAsking();
            },
            dialogs);
    }

    [Fact]
    public Task RemoveAll_AsksOverTheEditorNotTheShellAsync() =>
        HeadlessShell.RunAsync(async (shell, viewModel, services) =>
        {
            var noteId = await ActiveNoteAsync(viewModel);
            var original = await AddNxrecAsync(services, noteId);
            await viewModel.Attachments.LoadAsync(noteId, CancellationToken.None);

            var (window, editor) = await OpenFromTileAsync(viewModel, original.Id);
            Mark(window, editor, 400, 800);
            HeadlessShell.Press(window, PhysicalKey.Delete, RawInputModifiers.None);

            _ = editor.RemoveAllChangesCommand.ExecuteAsync(null);
            await HeadlessShell.SettleUntilAsync(() => window.OwnedWindows.OfType<ConfirmDialog>().Any());

            var question = Assert.Single(window.OwnedWindows.OfType<ConfirmDialog>());
            Assert.Empty(shell.OwnedWindows.OfType<ConfirmDialog>());
            question.Close(false);
            await HeadlessShell.PumpAsync(50);
            Assert.True(window.IsVisible);
            Assert.Single(editor.Cuts);
            window.CloseWithoutAsking();
        });

    [Fact]
    public Task Close_WithNoEdits_ClosesWithoutAskingAsync()
    {
        ScriptedDialogs dialogs = new();
        return HeadlessShell.RunAsync(
            async (_, viewModel, services) =>
            {
                var noteId = await ActiveNoteAsync(viewModel);
                var original = await AddNxrecAsync(services, noteId);
                await viewModel.Attachments.LoadAsync(noteId, CancellationToken.None);

                var (window, _) = await OpenFromTileAsync(viewModel, original.Id);
                PressClosingKey(window, PhysicalKey.Escape, RawInputModifiers.None);
                await HeadlessShell.SettleUntilAsync(() => !window.IsVisible);
                Assert.Empty(dialogs.Confirms);
            },
            dialogs);
    }

    [Fact]
    public Task Viewer_EditButton_OpensTheShownRecordingInTheEditorAsync() =>
        HeadlessShell.RunAsync(async (_, viewModel, services) =>
        {
            var noteId = await ActiveNoteAsync(viewModel);
            var original = await AddNxrecAsync(services, noteId);
            await viewModel.Attachments.LoadAsync(noteId, CancellationToken.None);

            ViewerWindow? viewer = null;
            void CaptureViewer(ViewerWindow window, RoutedEventArgs _) => viewer = window;
            using var viewerSubscription = Window.WindowOpenedEvent.AddClassHandler<ViewerWindow>(CaptureViewer);
            await viewModel.OpenViewerAsync([original], original.Id);
            await HeadlessShell.SettleUntilAsync(() => viewer?.DataContext is ViewerWindowViewModel { CanEditRecording: true });

            VideoEditorWindow? opened = null;
            void CaptureEditor(VideoEditorWindow window, RoutedEventArgs _) => opened = window;
            using var editorSubscription = Window.WindowOpenedEvent.AddClassHandler<VideoEditorWindow>(CaptureEditor);
            ((ViewerWindowViewModel)viewer!.DataContext!).EditCurrentRecordingCommand.Execute(null);
            await HeadlessShell.SettleUntilAsync(() => opened?.DataContext is VideoEditorViewModel { DurationMs: > 0 });

            Assert.Contains(original.DisplayName, ((VideoEditorViewModel)opened!.DataContext!).Title, StringComparison.Ordinal);
            opened.Close();
            viewer.Close();
        });

    [Fact]
    public Task Viewer_EditAfterSwitchingNotes_SavesTheEditOnTheRecordingsOwnNoteAsync() =>
        HeadlessShell.RunAsync(async (_, viewModel, services) =>
        {
            var noteId = await ActiveNoteAsync(viewModel);
            var original = await AddNxrecAsync(services, noteId);
            await viewModel.Attachments.LoadAsync(noteId, CancellationToken.None);

            ViewerWindow? viewer = null;
            void CaptureViewer(ViewerWindow window, RoutedEventArgs _) => viewer = window;
            using var viewerSubscription = Window.WindowOpenedEvent.AddClassHandler<ViewerWindow>(CaptureViewer);
            await viewModel.OpenViewerAsync([original], original.Id);
            await HeadlessShell.SettleUntilAsync(() => viewer?.DataContext is ViewerWindowViewModel { CanEditRecording: true });

            // The viewer stays open while the shell moves to another note, whose tiles the panel now shows.
            await viewModel.NewNoteCommand.ExecuteAsync(null);
            await HeadlessShell.SettleUntilAsync(() => viewModel.Attachments.NoteId is { } shown && shown != noteId);

            VideoEditorWindow? opened = null;
            void CaptureEditor(VideoEditorWindow window, RoutedEventArgs _) => opened = window;
            using var editorSubscription = Window.WindowOpenedEvent.AddClassHandler<VideoEditorWindow>(CaptureEditor);
            ((ViewerWindowViewModel)viewer!.DataContext!).EditCurrentRecordingCommand.Execute(null);
            await HeadlessShell.SettleUntilAsync(() => opened?.DataContext is VideoEditorViewModel { DurationMs: > 0 });

            var editor = (VideoEditorViewModel)opened!.DataContext!;
            Mark(opened, editor, 0, 1_000);
            HeadlessShell.Press(opened, PhysicalKey.T, RawInputModifiers.None);
            PressClosingKey(opened, PhysicalKey.S, RawInputModifiers.Control);
            await HeadlessShell.SettleUntilAsync(() => !opened.IsVisible);

            var saved = Assert.Single(await services.Attachments.ListAsync(noteId), attachment => attachment.Id != original.Id);
            Assert.Equal(1_000, saved.DurationMs);
            Assert.DoesNotContain(viewModel.Attachments.Items, tile => tile.Id == saved.Id);
            viewer.Close();
        });

    [Fact]
    public Task NarrowestWindow_CutNotice_KeepsTheTransportBarOneLineTallAsync() =>
        HeadlessShell.RunAsync(async (_, viewModel, services) =>
        {
            var noteId = await ActiveNoteAsync(viewModel);
            var original = await AddNxrecAsync(services, noteId);
            await viewModel.Attachments.LoadAsync(noteId, CancellationToken.None);

            var (window, editor) = await OpenFromTileAsync(viewModel, original.Id);
            window.Width = window.MinWidth;
            window.Height = window.MinHeight;
            Mark(window, editor, 400, 1_600);
            await HeadlessShell.PumpAsync(50);
            var transport = window.GetVisualDescendants().OfType<Border>().Single(border => border.Classes.Contains("transportBar"));
            var heightOutsideCut = transport.Bounds.Height;

            HeadlessShell.Press(window, PhysicalKey.Delete, RawInputModifiers.None);
            editor.SeekTo(1_000);
            await HeadlessShell.PumpAsync(50);

            Assert.True(editor.ShowCutNotice);
            Assert.Equal(heightOutsideCut, transport.Bounds.Height);
            window.CloseWithoutAsking();
        });

    [Fact]
    public Task EveryButtonAndTheTimeline_HaveAReadableName_AndTabReachesTheToolbarAsync() =>
        HeadlessShell.RunAsync(async (_, viewModel, services) =>
        {
            var noteId = await ActiveNoteAsync(viewModel);
            var original = await AddNxrecAsync(services, noteId);
            await viewModel.Attachments.LoadAsync(noteId, CancellationToken.None);

            var (window, _) = await OpenFromTileAsync(viewModel, original.Id);
            // A control's own template parts (the volume slider's track) are read as that control, not as buttons.
            var buttons = window.GetVisualDescendants().OfType<Button>().Where(button => button.TemplatedParent == null).ToList();
            Assert.NotEmpty(buttons);
            foreach (var button in buttons)
            {
                // A screen reader reads the name, or else text content; a glyph such as "|<" or a panel is no name.
                var name = AutomationProperties.GetName(button) is { Length: > 0 } given ? given : button.Content as string;
                Assert.True(name?.Any(char.IsLetter) == true, $"A button has no readable name: {button.Content}");
            }

            Assert.Equal("Timeline", AutomationProperties.GetName(window.FindControl<EditTimeline>("Timeline")!));
            Assert.All(buttons.Where(button => button.Classes.Contains("toolbar")), button => Assert.True(button.Focusable));
            window.Close();
        });

    [Fact]
    public Task TransportKeys_JumpToTheEnds_ChangeSpeed_AndMuteAsync() =>
        HeadlessShell.RunAsync(async (_, viewModel, services) =>
        {
            var noteId = await ActiveNoteAsync(viewModel);
            var original = await AddNxrecAsync(services, noteId);
            await viewModel.Attachments.LoadAsync(noteId, CancellationToken.None);

            var (window, editor) = await OpenFromTileAsync(viewModel, original.Id);

            HeadlessShell.Press(window, PhysicalKey.End, RawInputModifiers.None);
            Assert.Equal(DURATION_MS, editor.PositionMs);
            HeadlessShell.Press(window, PhysicalKey.Home, RawInputModifiers.None);
            Assert.Equal(0, editor.PositionMs);

            HeadlessShell.Press(window, PhysicalKey.Period, RawInputModifiers.Shift);
            Assert.Equal(1.25, editor.SelectedSpeed.Value);
            HeadlessShell.Press(window, PhysicalKey.Comma, RawInputModifiers.Shift);
            HeadlessShell.Press(window, PhysicalKey.Comma, RawInputModifiers.Shift);
            Assert.Equal(0.75, editor.SelectedSpeed.Value);

            // A .nxrec has no sound: M does nothing, and the greyed button says why.
            HeadlessShell.Press(window, PhysicalKey.M, RawInputModifiers.None);
            Assert.False(editor.IsMuted);
            var mute = window.FindControl<Button>("MuteButton")!;
            Assert.False(mute.IsEffectivelyEnabled);
            Assert.True(ToolTip.GetShowOnDisabled(mute));
            Assert.Contains("no sound", ToolTip.GetTip(mute) as string, StringComparison.Ordinal);

            // J, K and L: the shuttle.
            HeadlessShell.Press(window, PhysicalKey.L, RawInputModifiers.None);
            Assert.True(editor.IsPlaying);
            HeadlessShell.Press(window, PhysicalKey.K, RawInputModifiers.None);
            Assert.False(editor.IsPlaying);
            editor.SeekTo(1_500);
            HeadlessShell.Press(window, PhysicalKey.J, RawInputModifiers.None);
            Assert.Equal(500, editor.PositionMs);
            window.Close();
        });

    [Fact]
    public Task Unopenable_LeavesOnlyCloseInTheToolbarAsync() =>
        HeadlessShell.RunAsync(async (_, viewModel, services) =>
        {
            if (TestFfmpeg.Path == null)
            {
                return;
            }

            var noteId = await ActiveNoteAsync(viewModel);
            var storedName = FileNameSanitizer.CreateStoredName(Guid.NewGuid(), AppConstants.MP4_EXTENSION);
            await File.WriteAllBytesAsync(services.FileStore.GetFullPath(storedName), new byte[4_096]);
            var broken = await services.Attachments.AddRecordingAsync(noteId, "broken.mp4",
                new RecordingResult(storedName, 4_096, WIDTH, HEIGHT, 0, DURATION_MS, false, RecordingOutcome.Committed));
            await viewModel.Attachments.LoadAsync(noteId, CancellationToken.None);

            VideoEditorWindow? opened = null;
            void Capture(VideoEditorWindow window, RoutedEventArgs _) => opened = window;
            using (Window.WindowOpenedEvent.AddClassHandler<VideoEditorWindow>(Capture))
            {
                Assert.Single(viewModel.Attachments.Items, item => item.Id == broken.Id).EditVideoCommand.Execute(null);
                await HeadlessShell.SettleUntilAsync(() => opened?.DataContext is VideoEditorViewModel { IsLoading: false, LoadFailureText.Length: > 0 });
            }

            var window = opened!;
            var visibleButtons = window.GetVisualDescendants().OfType<Button>()
                .Where(button => button.TemplatedParent == null && button.IsEffectivelyVisible)
                .Select(button => button.Content as string)
                .ToList();
            Assert.Equal(["Close"], visibleButtons);
            window.Close();
        });

    [Fact]
    public void LaneHeights_GrowModestlyOnABigWindow_AndSlimOnAShortOne()
    {
        var small = VideoEditorWindow.LaneHeights(640);
        var big = VideoEditorWindow.LaneHeights(1_080);
        var huge = VideoEditorWindow.LaneHeights(4_000);
        var shortest = VideoEditorWindow.LaneHeights(540);

        Assert.True(big.Timeline > small.Timeline && big.Sound > small.Sound);
        Assert.True(shortest.Timeline < small.Timeline && shortest.Sound < small.Sound && shortest.Music < small.Music && shortest.Voice < small.Voice);
        Assert.Equal(shortest, VideoEditorWindow.LaneHeights(420));
        Assert.True(huge.Timeline <= 2 * small.Timeline && huge.Sound <= 2 * small.Sound);
    }

    [Fact]
    public void LaneHeights_OnA1080pWindow_LeaveThePictureItsRoom_AndATallerOneGrowsEveryLane()
    {
        var fullHd = VideoEditorWindow.LaneHeights(1_080);
        var tall = VideoEditorWindow.LaneHeights(1_440);

        Assert.True(fullHd.Timeline + fullHd.Sound + fullHd.Music + fullHd.Voice <= 262, $"{fullHd}");
        Assert.True(tall.Timeline > fullHd.Timeline && tall.Sound > fullHd.Sound && tall.Music > fullHd.Music && tall.Voice > fullHd.Voice);
    }

    [Fact]
    public void FoldedLanes_KeepTheTimeline_AndSlimTheSoundMusicAndVoice()
    {
        var open = VideoEditorWindow.LaneHeights(540);
        var folded = VideoEditorWindow.LaneHeights(540, folded: true);

        Assert.Equal(open.Timeline, folded.Timeline);
        Assert.True(folded.Sound < open.Sound / 2 && folded.Music < open.Music && folded.Voice < open.Voice, $"{folded}");
    }

    [Fact]
    public void ToolsWidth_GrowsWithABigWindow_WithinItsBounds()
    {
        Assert.Equal(280, VideoEditorWindow.ToolsWidth(760));
        Assert.Equal(300, VideoEditorWindow.ToolsWidth(1_000));
        Assert.InRange(VideoEditorWindow.ToolsWidth(1_920), 440, 480);
        Assert.Equal(560, VideoEditorWindow.ToolsWidth(2_560));
    }

    [Fact]
    public Task WindowSize_NarrowKeepsTheToolbarsWords_TallGrowsTheLanesAsync() =>
        HeadlessShell.RunAsync(async (_, viewModel, services) =>
        {
            var noteId = await ActiveNoteAsync(viewModel);
            var original = await AddNxrecAsync(services, noteId);
            await viewModel.Attachments.LoadAsync(noteId, CancellationToken.None);

            var (window, _) = await OpenFromTileAsync(viewModel, original.Id);
            var root = window.FindControl<Panel>("Root")!;
            var timeline = window.FindControl<EditTimeline>("Timeline")!;

            window.Width = window.MinWidth;
            await HeadlessShell.PumpAsync(50);
            Assert.Contains("compact", root.Classes);
            var labels = new[] { "UndoButton", "RedoButton", "ToolsButton", "ChangesButton" }
                .SelectMany(name => window.FindControl<Button>(name)!.GetVisualDescendants().OfType<TextBlock>())
                .ToList();
            Assert.Equal(["Undo", "Redo", "Tools", "Changes"], labels.Select(label => label.Text));
            Assert.All(labels, label => Assert.True(label.IsEffectivelyVisible));
            var shortTimeline = timeline.Bounds.Height;

            window.Width = 1_600;
            window.Height = 1_000;
            await HeadlessShell.PumpAsync(50);
            Assert.DoesNotContain("compact", root.Classes);
            Assert.All(labels, label => Assert.True(label.IsEffectivelyVisible));
            Assert.True(timeline.Bounds.Height > shortTimeline);
            window.Close();
        });

    [Fact]
    public Task LaneMenu_RightClickOnALane_OffersWhatCanBeDoneThere_ButTheHeaderOpensNothingAsync() =>
        HeadlessShell.RunAsync(async (_, viewModel, services) =>
        {
            var noteId = await ActiveNoteAsync(viewModel);
            var original = await AddNxrecAsync(services, noteId);
            await viewModel.Attachments.LoadAsync(noteId, CancellationToken.None);

            var (window, editor) = await OpenFromTileAsync(viewModel, original.Id);
            editor.SeekTo(1_000);
            HeadlessShell.Press(window, PhysicalKey.S, RawInputModifiers.None);
            var timeline = window.FindControl<EditTimeline>("Timeline")!;
            var menu = window.FindControl<ContextMenu>("LaneMenu")!;

            var header = window.FindControl<TextBlock>("ZoomLabel")!;
            var onHeader = header.TranslatePoint(new Point(4, 4), window)!.Value;
            window.MouseDown(onHeader, MouseButton.Right, RawInputModifiers.None);
            window.MouseUp(onHeader, MouseButton.Right, RawInputModifiers.None);
            await HeadlessShell.PumpAsync(50);
            Assert.False(menu.IsOpen);

            var x = EditTimeline.XAtMs(500, timeline.Bounds.Width, DURATION_MS);
            var onPart = timeline.TranslatePoint(new Point(x, timeline.Bounds.Height - 10), window)!.Value;
            window.MouseDown(onPart, MouseButton.Right, RawInputModifiers.None);
            window.MouseUp(onPart, MouseButton.Right, RawInputModifiers.None);
            await HeadlessShell.PumpAsync(50);
            Assert.True(menu.IsOpen);

            var items = menu.Items.OfType<MenuItem>().ToList();
            var delete = Assert.Single(items, item => Equals(item.Header, "Delete this part"));
            Assert.True(delete.IsEffectivelyEnabled);
            Assert.Equal("S", Assert.Single(items, item => Equals(item.Header, "Split here")).InputGesture?.ToString());
            Assert.False(Assert.Single(items, item => Equals(item.Header, "Restore this cut")).IsVisible);

            delete.Command!.Execute(null);
            menu.Close();
            Assert.Equal(DURATION_MS - 1_000, editor.Edits!.ResultDurationMs);
            window.CloseWithoutAsking();
        });

    [Fact]
    public Task SmallestWindow_LeavesThePictureRoomToBeSeenAsync() =>
        HeadlessShell.RunAsync(async (_, viewModel, services) =>
        {
            var noteId = await ActiveNoteAsync(viewModel);
            var original = await AddNxrecAsync(services, noteId);
            await viewModel.Attachments.LoadAsync(noteId, CancellationToken.None);

            var (window, _) = await OpenFromTileAsync(viewModel, original.Id);
            window.Width = window.MinWidth;
            window.Height = window.MinHeight;
            await HeadlessShell.PumpAsync(50);

            var picture = window.FindControl<Image>("PreviewImage")!.FindAncestorOfType<Border>()!;
            Assert.True(picture.Bounds.Height >= 0.4 * window.MinHeight, $"The picture's area is {picture.Bounds.Height} tall.");

            // With Tools open beside it, the picture keeps most of the width and all of its height.
            Click(window, window.FindControl<Button>("ToolsButton")!);
            await HeadlessShell.PumpAsync(50);
            Assert.True(window.FindControl<Border>("ChangesPanel")!.IsEffectivelyVisible);
            Assert.True(picture.Bounds.Width >= 0.6 * window.MinWidth, $"The picture's area is {picture.Bounds.Width} wide.");
            Assert.True(picture.Bounds.Height >= 0.4 * window.MinHeight, $"The picture's area is {picture.Bounds.Height} tall.");
            window.CloseWithoutAsking();
        });

    [Fact]
    public Task AccentButtons_ReadAtWcagAa_InBothThemesAsync() =>
        HeadlessShell.RunAsync(async (_, viewModel, services) =>
        {
            var noteId = await ActiveNoteAsync(viewModel);
            var original = await AddNxrecAsync(services, noteId);
            await viewModel.Attachments.LoadAsync(noteId, CancellationToken.None);

            var (window, editor) = await OpenFromTileAsync(viewModel, original.Id);
            Mark(window, editor, 400, 1_600);
            HeadlessShell.Press(window, PhysicalKey.Delete, RawInputModifiers.None);
            editor.SeekTo(200);
            editor.ShowToolTabCommand.Execute(EditorToolTab.Edit);
            if (!editor.ShowChangesPanel)
            {
                editor.ToggleToolsCommand.Execute(null);
            }

            Assert.True(editor.CanSave);
            var previous = Application.Current!.RequestedThemeVariant;
            try
            {
                foreach (var theme in new[] { ThemeVariant.Light, ThemeVariant.Dark })
                {
                    Application.Current.RequestedThemeVariant = theme;
                    await HeadlessShell.PumpAsync(50);

                    // Every filled button and picked tab or segment, as the editor draws it now: words on fill.
                    var checkedCount = 0;
                    foreach (var control in window.GetLogicalDescendants().OfType<TemplatedControl>().Where(IsAccent))
                    {
                        control.ApplyTemplate();
                        var presenter = control.GetVisualDescendants().OfType<ContentPresenter>().First();
                        var ratio = Contrast(Solid(presenter.Foreground), Solid(presenter.Background));
                        Assert.True(ratio >= 4.5, $"{Describe(control)} in {theme} reads at {ratio:0.00}:1.");
                        checkedCount++;
                    }

                    Assert.True(checkedCount >= 6, $"Only {checkedCount} accent controls were checked in {theme}.");

                    // The states not on screen now: hovered, a toggle lit or pressed, and a live microphone.
                    Color Brush(string key) =>
                        window.TryFindResource(key, theme, out var found) && found is ISolidColorBrush brush ? brush.Color : throw new InvalidOperationException(key);
                    Assert.True(Contrast(Brush("EditorOnAccentBrush"), Brush("EditorAccentFillHoverBrush")) >= 4.5, $"Hover in {theme}");
                    Assert.True(Contrast(Brush("EditorAccentTextBrush"), Brush("AccentTintStrongBrush")) >= 4.5, $"Lit toggle in {theme}");
                    Assert.True(Contrast(Brush("EditorOnAccentBrush"), Brush("EditorRecordFillBrush")) >= 4.5, $"Recording in {theme}");
                }
            }
            finally
            {
                Application.Current.RequestedThemeVariant = previous;
            }

            window.CloseWithoutAsking();

            static bool IsAccent(TemplatedControl control) => control.IsEffectivelyEnabled && control switch
            {
                Button button => button.Classes.Contains("primary") || button.Classes.Contains("save") || button.Classes.Contains("play")
                    || (button.Classes.Contains("saveMore") && button.Classes.Contains("ready")),
                ListBoxItem { IsSelected: true } item => item.FindAncestorOfType<ListBox>() is { } list
                    && (list.Classes.Contains("segments") || list.Classes.Contains("toolTabs")),
                _ => false,
            };

            static string Describe(Control control) =>
                AutomationProperties.GetName(control) is { Length: > 0 } name ? name : control.Name ?? control.GetType().Name;
        });

    [Theory]
    [InlineData(1_000, 640)]
    [InlineData(760, 540)]
    public Task ShortWindow_ToolsRunDownBesideTheTransport_WithNothingOverlappingAsync(int width, int height) =>
        HeadlessShell.RunAsync(async (_, viewModel, services) =>
        {
            var noteId = await ActiveNoteAsync(viewModel);
            var original = await AddNxrecAsync(services, noteId);
            await viewModel.Attachments.LoadAsync(noteId, CancellationToken.None);

            var (window, editor) = await OpenFromTileAsync(viewModel, original.Id);
            window.Width = width;
            window.Height = height;
            await HeadlessShell.PumpAsync(50);

            // A cut, so the transport also shows where the playhead falls in the result.
            Mark(window, editor, 400, 1_600);
            HeadlessShell.Press(window, PhysicalKey.Delete, RawInputModifiers.None);
            editor.SeekTo(1_800);
            if (!editor.ShowChangesPanel)
            {
                editor.ToggleToolsCommand.Execute(null);
            }

            await HeadlessShell.PumpAsync(50);
            var panel = window.FindControl<Border>("ChangesPanel")!;
            var transport = window.FindControl<Border>("TransportBar")!;
            var speed = window.FindControl<ComboBox>("SpeedBox")!;
            var lanes = window.FindControl<EditTimeline>("Timeline")!;
            var oneRow = transport.Bounds.Height;
            Assert.True(window.FindControl<Border>("ResultClock")!.IsEffectivelyVisible);

            Rect InWindow(Visual visual) => new(visual.TranslatePoint(default, window)!.Value, visual.Bounds.Size);
            var panelRect = InWindow(panel);
            var transportRect = InWindow(transport);
            Assert.Equal(transportRect.Bottom, panelRect.Bottom, 1);
            Assert.True(transportRect.Right <= panelRect.X + 0.5, $"The transport ({transportRect}) runs under Tools ({panelRect}).");
            Assert.True(InWindow(lanes).Y >= panelRect.Bottom, "The lanes start under Tools.");
            Assert.True(InWindow(speed).Y >= panelRect.Bottom && speed.IsEffectivelyVisible, "The speed is not in the lanes' header.");
            foreach (var control in transport.GetVisualDescendants().OfType<Control>().Where(control => control.IsEffectivelyVisible && control is Button or TextBlock))
            {
                var rect = InWindow(control);
                Assert.True(rect.X >= transportRect.X - 0.5 && rect.Right <= transportRect.Right + 0.5, $"{control} ({rect}) spills out of the transport ({transportRect}).");
            }

            var buttons = transport.GetVisualDescendants().OfType<Button>().Where(button => button.IsEffectivelyVisible).Select(InWindow).ToList();
            Assert.All(buttons, a => Assert.DoesNotContain(buttons, b => a != b && a.Intersects(b)));

            // Tools put away, or a tall window: the transport spans the window again, its settings back in it.
            editor.ToggleToolsCommand.Execute(null);
            await HeadlessShell.PumpAsync(50);
            Assert.Equal(window.Bounds.Width, transport.Bounds.Width, 1);
            Assert.Contains(transport, speed.GetVisualAncestors());
            Assert.Equal(oneRow, transport.Bounds.Height, 1);
            editor.ToggleToolsCommand.Execute(null);
            window.Height = 1_080;
            await HeadlessShell.PumpAsync(50);
            Assert.True(panel.IsEffectivelyVisible);
            Assert.Equal(window.Bounds.Width, transport.Bounds.Width, 1);
            Assert.Contains(transport, speed.GetVisualAncestors());
            window.CloseWithoutAsking();
        });

    [Fact]
    public Task WideWindow_ToolsRunDownBesideTheTransport_WhichKeepsItsSettingsAsync() =>
        HeadlessShell.RunAsync(async (_, viewModel, services) =>
        {
            var noteId = await ActiveNoteAsync(viewModel);
            var original = await AddNxrecAsync(services, noteId);
            await viewModel.Attachments.LoadAsync(noteId, CancellationToken.None);

            var (window, editor) = await OpenFromTileAsync(viewModel, original.Id);
            window.Width = 1_920;
            window.Height = 1_080;
            if (!editor.ShowChangesPanel)
            {
                editor.ToggleToolsCommand.Execute(null);
            }

            await HeadlessShell.PumpAsync(50);
            var panel = window.FindControl<Border>("ChangesPanel")!;
            var transport = window.FindControl<Border>("TransportBar")!;
            Rect InWindow(Visual visual) => new(visual.TranslatePoint(default, window)!.Value, visual.Bounds.Size);
            var panelRect = InWindow(panel);
            var transportRect = InWindow(transport);
            Assert.Equal(transportRect.Bottom, panelRect.Bottom, 1);
            Assert.True(transportRect.Right <= panelRect.X + 0.5, $"The transport ({transportRect}) runs under Tools ({panelRect}).");
            Assert.True(panel.Bounds.Width > 400, $"Tools is only {panel.Bounds.Width} wide on a big window.");
            Assert.Contains(transport, window.FindControl<ComboBox>("SpeedBox")!.GetVisualAncestors());
            window.CloseWithoutAsking();
        });

    [Fact]
    public Task ShortWindow_ToolsOpen_FoldTheSoundLanes_ButNotOnTheSoundPageAsync() =>
        HeadlessShell.RunAsync(async (_, viewModel, services) =>
        {
            var noteId = await ActiveNoteAsync(viewModel);
            var original = await AddNxrecAsync(services, noteId);
            await viewModel.Attachments.LoadAsync(noteId, CancellationToken.None);

            var (window, editor) = await OpenFromTileAsync(viewModel, original.Id);
            window.Width = 760;
            window.Height = 540;
            await HeadlessShell.PumpAsync(50);
            var timeline = window.FindControl<EditTimeline>("Timeline")!;
            var sound = window.FindControl<SoundLaneView>("SoundLane")!.Waveform;
            if (editor.ShowChangesPanel)
            {
                editor.ToggleToolsCommand.Execute(null);
            }

            await HeadlessShell.PumpAsync(50);
            var (closedTimeline, closedSound) = (timeline.Height, sound.Height);

            editor.ShowToolTabCommand.Execute(EditorToolTab.Text);
            await HeadlessShell.PumpAsync(50);
            Assert.True(editor.ShowChangesPanel);
            Assert.Equal(closedTimeline, timeline.Height);
            Assert.True(sound.Height < closedSound / 2, $"The sound lane is {sound.Height} tall with Tools open.");

            editor.ShowToolTabCommand.Execute(EditorToolTab.Sound);
            await HeadlessShell.PumpAsync(50);
            Assert.Equal(closedSound, sound.Height);
            window.CloseWithoutAsking();
        });

    [Fact]
    public Task SaveOptions_OnTheSmallestWindow_FitInsideItAsync() =>
        HeadlessShell.RunAsync(async (_, viewModel, services) =>
        {
            if (TestFfmpeg.Path == null)
            {
                return;
            }

            var noteId = await ActiveNoteAsync(viewModel);
            var original = await AddMp4Async(services, noteId);
            await viewModel.Attachments.LoadAsync(noteId, CancellationToken.None);

            var (window, editor) = await OpenFromTileAsync(viewModel, original.Id);
            window.Width = window.MinWidth;
            window.Height = window.MinHeight;
            await HeadlessShell.PumpAsync(50);

            // Phones: the longest list, with Fill the frame under it.
            editor.SelectedShape = editor.ShapeChoices.First(choice => choice.Value == SaveShape.Tall);
            var button = window.FindControl<Button>("SaveOptionsButton")!;
            button.Flyout!.ShowAt(button);
            await HeadlessShell.PumpAsync(100);
            try
            {
                var scroller = window.FindControl<ScrollViewer>("SaveOptionsScroller")!;
                Assert.True(scroller.IsEffectivelyVisible);
                var top = scroller.PointToScreen(default);
                var bottom = scroller.PointToScreen(new Point(scroller.Bounds.Width, scroller.Bounds.Height));
                var client = window.PointToScreen(default);
                var clientEnd = window.PointToScreen(new Point(window.Bounds.Width, window.Bounds.Height));
                Assert.True(top.X >= client.X && top.Y >= client.Y && bottom.X <= clientEnd.X && bottom.Y <= clientEnd.Y,
                    $"The options ({top} to {bottom}) run past the window ({client} to {clientEnd}).");
                Assert.True(window.FindControl<CheckBox>("FillFrameBox")!.IsEffectivelyVisible);
                Assert.True(scroller.Extent.Height <= scroller.Viewport.Height + 0.5, "The options need scrolling on the smallest window.");
            }
            finally
            {
                button.Flyout.Hide();
            }

            window.CloseWithoutAsking();
        });

    [Fact]
    public Task ChangesPanel_ListsTheEdit_TheCrossRemovesOne_AndANarrowWindowFoldsItAwayAsync() =>
        HeadlessShell.RunAsync(async (_, viewModel, services) =>
        {
            var noteId = await ActiveNoteAsync(viewModel);
            var original = await AddNxrecAsync(services, noteId);
            await viewModel.Attachments.LoadAsync(noteId, CancellationToken.None);

            var (window, editor) = await OpenFromTileAsync(viewModel, original.Id);
            window.Width = 1_000;
            await HeadlessShell.PumpAsync(50);
            var panel = window.FindControl<Border>("ChangesPanel")!;
            var list = window.FindControl<ItemsControl>("ChangesList")!;
            Click(window, window.FindControl<Button>("ChangesButton")!);
            await HeadlessShell.PumpAsync(50);
            Assert.True(panel.IsEffectivelyVisible);
            Assert.True(window.FindControl<TextBlock>("NoChangesText")!.IsEffectivelyVisible);
            Assert.Equal(0, list.ItemCount);

            Mark(window, editor, 400, 800);
            HeadlessShell.Press(window, PhysicalKey.Delete, RawInputModifiers.None);
            Mark(window, editor, 1_200, 1_600);
            HeadlessShell.Press(window, PhysicalKey.Delete, RawInputModifiers.None);
            await HeadlessShell.PumpAsync(50);
            Assert.Equal(2, list.ItemCount);
            Assert.False(window.FindControl<TextBlock>("NoChangesText")!.IsEffectivelyVisible);

            // A click on the second change's row moves the playhead there.
            editor.SeekTo(0);
            var second = list.ContainerFromIndex(1)!;
            var row = second.GetVisualDescendants().OfType<Button>().First(button => button.Classes.Contains("changeRow"));
            Click(window, row);
            await HeadlessShell.PumpAsync(50);
            Assert.Equal(1_200, editor.PositionMs);

            // Its cross takes back the first cut only, and the row just goes.
            var first = list.ContainerFromIndex(0)!;
            Click(window, first.GetVisualDescendants().OfType<Button>().Single(button => AutomationProperties.GetName(button) == "Remove"));
            await HeadlessShell.PumpAsync(50);
            Assert.Equal(1, list.ItemCount);
            Assert.Equal([new TimeRange(1_200, 1_600)], editor.Cuts.Select(cut => new TimeRange(cut.StartMs, cut.EndMs)));

            // Undo with the key brings it back.
            HeadlessShell.Press(window, PhysicalKey.Z, RawInputModifiers.Control);
            await HeadlessShell.PumpAsync(50);
            Assert.Equal(2, list.ItemCount);

            window.Width = window.MinWidth;
            await HeadlessShell.PumpAsync(50);
            Assert.False(panel.IsEffectivelyVisible);
            Click(window, window.FindControl<Button>("ChangesButton")!);
            await HeadlessShell.PumpAsync(50);
            Assert.True(panel.IsEffectivelyVisible);
            window.CloseWithoutAsking();
        });

    [Fact]
    public Task SaveFrame_Mp4_AddsAPngPictureToTheNoteAsync() =>
        HeadlessShell.RunAsync(async (_, viewModel, services) =>
        {
            if (TestFfmpeg.Path == null)
            {
                return;
            }

            var noteId = await ActiveNoteAsync(viewModel);
            var original = await AddMp4Async(services, noteId);
            await viewModel.Attachments.LoadAsync(noteId, CancellationToken.None);

            var (window, editor) = await OpenFromTileAsync(viewModel, original.Id);
            editor.SeekTo(500);
            Click(window, window.FindControl<Button>("SaveFrameButton")!);
            await HeadlessShell.SettleUntilAsync(() => editor.HasToast);

            var saved = Assert.Single(await services.Attachments.ListAsync(noteId), item => item.Kind == AttachmentKind.Image);
            Assert.Equal("image/png", saved.ContentType);
            Assert.EndsWith("frame at 0:00.5", saved.DisplayName, StringComparison.Ordinal);
            Assert.True(window.FindControl<Border>("Toast")!.IsEffectivelyVisible);
            window.CloseWithoutAsking();
        });
    [Fact]
    public Task Guide_ShowsOnOpening_GoesAtTheFirstEdit_AndTheHelpButtonBringsItBackAsync() =>
        HeadlessShell.RunAsync(async (_, viewModel, services) =>
        {
            var noteId = await ActiveNoteAsync(viewModel);
            var original = await AddNxrecAsync(services, noteId);
            await viewModel.Attachments.LoadAsync(noteId, CancellationToken.None);

            var (window, editor) = await OpenFromTileAsync(viewModel, original.Id);
            var guide = window.FindControl<Border>("Guide")!;
            Assert.True(guide.IsEffectivelyVisible);
            Assert.False(window.FindControl<TextBlock>("HintLine")!.IsEffectivelyVisible);

            // The Split button, clicked: an edit, so the guide goes.
            editor.SeekTo(1_000);
            var split = window.FindControl<Button>("SplitButton")!;
            var onSplit = split.TranslatePoint(new Point(split.Bounds.Width / 2, split.Bounds.Height / 2), window)!.Value;
            window.MouseDown(onSplit, MouseButton.Left, RawInputModifiers.None);
            window.MouseUp(onSplit, MouseButton.Left, RawInputModifiers.None);
            await HeadlessShell.PumpAsync(50);
            Assert.Equal(2, editor.Segments.Count);
            Assert.False(guide.IsEffectivelyVisible);

            window.FindControl<Button>("HelpButton")!.Command!.Execute(null);
            await HeadlessShell.PumpAsync(50);
            Assert.True(guide.IsEffectivelyVisible);
            window.CloseWithoutAsking();
        });

    [Fact]
    public Task Toolbar_ToolsHaveWordsNotKeyBadges_AndSayWhyTheyAreOffAsync() =>
        HeadlessShell.RunAsync(async (_, viewModel, services) =>
        {
            var noteId = await ActiveNoteAsync(viewModel);
            var original = await AddNxrecAsync(services, noteId);
            await viewModel.Attachments.LoadAsync(noteId, CancellationToken.None);

            var (window, _) = await OpenFromTileAsync(viewModel, original.Id);
            window.Width = 1_100;
            await HeadlessShell.PumpAsync(50);

            foreach (var (name, label) in new[]
            {
                ("SplitButton", "Split"), ("DeletePartButton", "Delete part"), ("KeepOnlyButton", "Keep only"), ("JoinButton", "Join"),
                ("RestoreButton", "Restore"), ("MarkInButton", "Mark start"), ("MarkOutButton", "Mark end"), ("ChangesButton", "Changes"),
            })
            {
                var button = window.FindControl<Button>(name)!;
                var words = button.GetVisualDescendants().OfType<TextBlock>().Where(text => text.IsEffectivelyVisible).Select(text => text.Text).ToList();
                Assert.Equal(label, words[0]);
                Assert.True(ToolTip.GetShowOnDisabled(button) || button.IsEffectivelyEnabled, name);
            }

            // Nothing is selected, so Delete part is off, and its tooltip says how to select.
            var delete = window.FindControl<Button>("DeletePartButton")!;
            Assert.False(delete.IsEffectivelyEnabled);
            Assert.Contains("click a part", ToolTip.GetTip(delete) as string, StringComparison.Ordinal);
            window.Close();
        });

    [Fact]
    public Task Nxrec_HideAreaDrawnWithTheMouse_AndACrop_SaveAsASmallerRecordingAsync() =>
        HeadlessShell.RunAsync(async (_, viewModel, services) =>
        {
            var noteId = await ActiveNoteAsync(viewModel);
            var original = await AddNxrecAsync(services, noteId);
            await viewModel.Attachments.LoadAsync(noteId, CancellationToken.None);

            var (window, editor) = await OpenFromTileAsync(viewModel, original.Id);
            window.Width = 1_000;
            window.Height = 640;
            await HeadlessShell.PumpAsync(50);

            // Hide area on the Picture page, then a drag across the picture draws the box; the guide steps aside for it.
            await OpenToolPageAsync(window, "Picture");
            Click(window, window.FindControl<Button>("HideAreaButton")!);
            await HeadlessShell.PumpAsync(50);
            Assert.Equal(PictureEditMode.Hide, editor.PictureMode);
            Assert.False(window.FindControl<Border>("Guide")!.IsEffectivelyVisible);
            var image = window.FindControl<Image>("PreviewImage")!;
            Point At(double x, double y) => image.TranslatePoint(new Point(image.Bounds.Width * x, image.Bounds.Height * y), window)!.Value;
            window.MouseDown(At(0.2, 0.2), MouseButton.Left, RawInputModifiers.None);
            window.MouseMove(At(0.4, 0.4), RawInputModifiers.LeftMouseButton);
            window.MouseMove(At(0.6, 0.7), RawInputModifiers.LeftMouseButton);
            window.MouseUp(At(0.6, 0.7), MouseButton.Left, RawInputModifiers.None);
            await HeadlessShell.PumpAsync(50);

            var area = Assert.Single(editor.HiddenAreas).Area;
            Assert.Equal((0.2, 0.2, 0.4, 0.5), (Math.Round(area.X, 2), Math.Round(area.Y, 2), Math.Round(area.Width, 2), Math.Round(area.Height, 2)));
            Assert.True(window.FindControl<Border>("HiddenAreaCard")!.IsEffectivelyVisible);

            // Delete with a look selected and no time selection takes away the look, not a part.
            HeadlessShell.Press(window, PhysicalKey.Delete, RawInputModifiers.None);
            Assert.Empty(editor.HiddenAreas);
            Assert.Empty(editor.Cuts);
            HeadlessShell.Press(window, PhysicalKey.Z, RawInputModifiers.Control);
            Assert.Single(editor.HiddenAreas);

            Click(window, window.FindControl<Button>("CropButton")!);
            await HeadlessShell.PumpAsync(50);
            Assert.True(window.FindControl<ListBox>("CropShapes")!.IsEffectivelyVisible);
            editor.SetCrop(new PictureRect(0, 0, 0.5, 0.5));
            Click(window, window.FindControl<Button>("CropDoneButton")!);
            await HeadlessShell.PumpAsync(50);
            Assert.Equal(PictureEditMode.None, editor.PictureMode);

            PressClosingKey(window, PhysicalKey.S, RawInputModifiers.Control);
            await HeadlessShell.SettleUntilAsync(() => !window.IsVisible && viewModel.Attachments.Items.Count == 2);
            var saved = Assert.Single(await services.Attachments.ListAsync(noteId), attachment => attachment.Id != original.Id);
            using var reader = RecordingReader.OpenFile(services.FileStore.GetFullPath(saved.FileName));
            Assert.Equal((WIDTH / 2, HEIGHT / 2), (reader.Width, reader.Height));
            Assert.Equal(DURATION_MS, reader.DurationMs);
        });

    [Fact]
    public Task Nxrec_SmallWindow_ArrowZoomAndSpeedUp_FromTheButtons_StripsNeverCoverThePicture_AndSaveAsync() =>
        HeadlessShell.RunAsync(async (_, viewModel, services) =>
        {
            var noteId = await ActiveNoteAsync(viewModel);
            var original = await AddNxrecAsync(services, noteId);
            await viewModel.Attachments.LoadAsync(noteId, CancellationToken.None);

            var (window, editor) = await OpenFromTileAsync(viewModel, original.Id);
            window.Width = 760;
            window.Height = 540;
            await HeadlessShell.PumpAsync(50);
            var image = window.FindControl<Image>("PreviewImage")!;
            Point At(double x, double y) => image.TranslatePoint(new Point(image.Bounds.Width * x, image.Bounds.Height * y), window)!.Value;
            Rect OnWindow(Control control) => new(control.TranslatePoint(default, window)!.Value, control.Bounds.Size);
            void Drag(Point from, Point to)
            {
                window.MouseDown(from, MouseButton.Left, RawInputModifiers.None);
                window.MouseMove(new Point((from.X + to.X) / 2, (from.Y + to.Y) / 2), RawInputModifiers.LeftMouseButton);
                window.MouseMove(to, RawInputModifiers.LeftMouseButton);
                window.MouseUp(to, MouseButton.Left, RawInputModifiers.None);
            }

            // Tools, Picture, then Arrow; Tools sits beside the picture, never over it, and a drag up and to the left points
            // the arrow there.
            await OpenToolPageAsync(window, "Picture");
            var panel = window.FindControl<Border>("ChangesPanel")!;
            Assert.True(panel.IsEffectivelyVisible);
            Click(window, window.FindControl<Button>("DrawArrowButton")!);
            await HeadlessShell.PumpAsync(50);
            Assert.True(panel.IsEffectivelyVisible);
            Assert.False(OnWindow(panel).Intersects(OnWindow(image)), "Tools covers the picture");
            Assert.True(window.FindControl<TextBlock>("DrawingModeHint")!.IsEffectivelyVisible);
            Drag(At(0.7, 0.7), At(0.3, 0.3));
            await HeadlessShell.PumpAsync(50);

            var mark = Assert.Single(editor.Marks);
            Assert.Equal((MarkShape.Arrow, ArrowTip.TopLeft), (mark.Shape, mark.Tip));
            var card = window.FindControl<Border>("MarkCard")!;
            Assert.True(card.IsEffectivelyVisible);
            Assert.False(OnWindow(card).Intersects(OnWindow(image)), "The arrow's card covers the picture");
            Assert.Equal("Picture", (window.FindControl<ListBox>("ToolTabStrip")!.SelectedItem as EditorChoice)?.Label);
            Click(window, window.FindControl<Button>("RemoveMarkButton")!);
            await HeadlessShell.PumpAsync(50);
            Assert.Empty(editor.Marks);
            HeadlessShell.Press(window, PhysicalKey.Z, RawInputModifiers.Control);
            await HeadlessShell.PumpAsync(50);
            Assert.Single(editor.Marks);
            editor.DeselectLookCommand.Execute(null);

            // A hidden area's strip, too, sits above the picture at this size.
            await OpenToolPageAsync(window, "Picture");
            Click(window, window.FindControl<Button>("HideAreaButton")!);
            await HeadlessShell.PumpAsync(50);
            Drag(At(0.1, 0.1), At(0.3, 0.3));
            await HeadlessShell.PumpAsync(50);
            var hiddenCard = window.FindControl<Border>("HiddenAreaCard")!;
            Assert.True(hiddenCard.IsEffectivelyVisible);
            Assert.False(OnWindow(hiddenCard).Intersects(OnWindow(image)), "The hidden area's card covers the picture");
            editor.DeselectLookCommand.Execute(null);

            // Zoom in over the first half: the drawn box is kept to the picture's shape.
            Mark(window, editor, 0, DURATION_MS / 2);
            await OpenToolPageAsync(window, "Picture");
            Click(window, window.FindControl<Button>("ZoomPictureButton")!);
            await HeadlessShell.PumpAsync(50);
            Assert.Equal(PictureEditMode.Zoom, editor.PictureMode);
            Drag(At(0.5, 0.5), At(0.9, 0.7));
            await HeadlessShell.PumpAsync(50);
            var zoom = Assert.Single(editor.Zooms);
            Assert.Equal(new TimeRange(0, DURATION_MS / 2), zoom.Shown);
            Assert.True(window.FindControl<Border>("ZoomCard")!.IsEffectivelyVisible);
            editor.DeselectLookCommand.Execute(null);

            // Speed up the second half four times: three quarters of that half come off the result.
            Mark(window, editor, DURATION_MS / 2, DURATION_MS);
            await OpenToolPageAsync(window, "Edit");
            var fourTimes = window.FindControl<ItemsControl>("SpeedUpChoices")!.GetVisualDescendants().OfType<Button>()
                .Single(button => AutomationProperties.GetName(button) == "4x");
            Click(window, fourTimes);
            await HeadlessShell.PumpAsync(50);
            Assert.Equal((DURATION_MS / 2) + (DURATION_MS / 8), editor.Edits!.ResultDurationMs);
            Assert.Single(window.FindControl<EditTimeline>("Timeline")!.SpedUpRanges!);

            PressClosingKey(window, PhysicalKey.S, RawInputModifiers.Control);
            await HeadlessShell.SettleUntilAsync(() => !window.IsVisible && viewModel.Attachments.Items.Count == 2);
            var saved = Assert.Single(await services.Attachments.ListAsync(noteId), attachment => attachment.Id != original.Id);
            using var reader = RecordingReader.OpenFile(services.FileStore.GetFullPath(saved.FileName));
            Assert.InRange(reader.DurationMs, (DURATION_MS / 2) + (DURATION_MS / 8) - FRAME_SPACING_MS, (DURATION_MS / 2) + (DURATION_MS / 8) + FRAME_SPACING_MS);
        });

    [Fact]
    public Task Mp4_CaptionAndFades_FromTheButtons_SaveAndTypingInTheTextBoxIsNotAToolKeyAsync() =>
        HeadlessShell.RunAsync(async (_, viewModel, services) =>
        {
            if (TestFfmpeg.Path == null)
            {
                return;
            }

            var noteId = await ActiveNoteAsync(viewModel);
            var original = await AddMp4Async(services, noteId);
            await viewModel.Attachments.LoadAsync(noteId, CancellationToken.None);

            var (window, editor) = await OpenFromTileAsync(viewModel, original.Id);
            window.Width = 1_000;
            window.Height = 640;
            await HeadlessShell.PumpAsync(50);

            await OpenToolPageAsync(window, "Text");
            editor.NewCaptionText = "Hello";
            await HeadlessShell.PumpAsync(50);
            Click(window, window.FindControl<Button>("AddCaptionButton")!);
            Assert.Equal("Hello", Assert.Single(editor.Captions).Text);
            await HeadlessShell.PumpAsync(50);

            // In the caption's own box, S and Delete are letters and editing, not Split and Delete part.
            var box = window.FindControl<TextBox>("CaptionTextBox")!;
            Assert.True(box.IsEffectivelyVisible);
            box.Focus();
            HeadlessShell.Press(window, PhysicalKey.S, RawInputModifiers.None);
            HeadlessShell.Press(window, PhysicalKey.Delete, RawInputModifiers.None);
            Assert.Single(editor.Segments);
            Assert.Single(editor.Captions);

            // Done puts the words' card away; a click on them in Changes opens the Text page on their card again.
            Click(window, window.FindControl<Button>("SelectedLookDoneButton")!);
            await HeadlessShell.PumpAsync(50);
            Assert.False(window.FindControl<Border>("CaptionCard")!.IsEffectivelyVisible);
            Assert.True(window.FindControl<Button>("AddCaptionButton")!.IsEffectivelyVisible);
            Click(window, window.FindControl<Button>("ChangesButton")!);
            await HeadlessShell.PumpAsync(50);
            var row = window.FindControl<ItemsControl>("ChangesList")!.ContainerFromIndex(0)!.GetVisualDescendants().OfType<Button>()
                .First(button => button.Classes.Contains("changeRow"));
            Click(window, row);
            await HeadlessShell.PumpAsync(50);
            Assert.Equal("Text", (window.FindControl<ListBox>("ToolTabStrip")!.SelectedItem as EditorChoice)?.Label);
            Assert.True(window.FindControl<Border>("CaptionCard")!.IsEffectivelyVisible);
            Assert.False(window.FindControl<Button>("AddCaptionButton")!.IsEffectivelyVisible);
            editor.DeselectLookCommand.Execute(null);

            editor.FadeIn = true;
            editor.FadeOut = true;
            Assert.Equal([EditorChangeKind.Text, EditorChangeKind.FadeIn, EditorChangeKind.FadeOut],
                editor.Changes.Select(change => change.Kind).Order());

            editor.SaveCommand.Execute(null);
            await HeadlessShell.SettleUntilAsync(() => !window.IsVisible && viewModel.Attachments.Items.Count == 2);
            var saved = Assert.Single(await services.Attachments.ListAsync(noteId), attachment => attachment.Id != original.Id);
            Assert.InRange(saved.DurationMs ?? 0, (MP4_SECONDS * 1_000) - 200, (MP4_SECONDS * 1_000) + 200);
            Assert.True(services.FileStore.Exists(saved.FileName));
        });

    /// <summary>A key that may close the window: no release is sent to a window that has gone.</summary>
    private static void PressClosingKey(Window window, PhysicalKey key, RawInputModifiers modifiers)
    {
        window.KeyPressQwerty(key, modifiers);
        Dispatcher.UIThread.RunJobs();
    }

    /// <summary>Opens the Tools panel (if it is folded away) on the page named <paramref name="label"/>, with clicks.</summary>
    private static async Task OpenToolPageAsync(Window window, string label)
    {
        if (!window.FindControl<Border>("ChangesPanel")!.IsEffectivelyVisible)
        {
            Click(window, window.FindControl<Button>("ToolsButton")!);
            await HeadlessShell.PumpAsync(50);
        }

        var tab = window.FindControl<ListBox>("ToolTabStrip")!.GetVisualDescendants().OfType<ListBoxItem>()
            .Single(item => (item.DataContext as EditorChoice)?.Label == label);
        Click(window, tab);
        await HeadlessShell.PumpAsync(50);
        Assert.Equal(label, (window.FindControl<ListBox>("ToolTabStrip")!.SelectedItem as EditorChoice)?.Label);
    }

    /// <summary>A left click in the middle of <paramref name="control"/>.</summary>
    private static void Click(Window window, Control control)
    {
        // A tool low on a Tools page is scrolled to first, as anyone would.
        control.BringIntoView();
        Dispatcher.UIThread.RunJobs();
        var middle = control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), window)!.Value;
        window.MouseDown(middle, MouseButton.Left, RawInputModifiers.None);
        window.MouseUp(middle, MouseButton.Left, RawInputModifiers.None);
    }

    /// <summary>Puts the marks at <paramref name="inMs"/> and <paramref name="outMs"/> with the I and O keys.</summary>
    private static void Mark(Window window, VideoEditorViewModel editor, long inMs, long outMs)
    {
        editor.SeekTo(inMs);
        HeadlessShell.Press(window, PhysicalKey.I, RawInputModifiers.None);
        editor.SeekTo(outMs);
        HeadlessShell.Press(window, PhysicalKey.O, RawInputModifiers.None);
        Assert.Equal((inMs, outMs), (editor.InMs, editor.OutMs));
    }

    private static Color Solid(IBrush? brush) =>
        brush is ISolidColorBrush solid ? solid.Color : throw new InvalidOperationException($"Not a plain colour: {brush}");

    /// <summary>The WCAG contrast ratio of <paramref name="text"/> on <paramref name="fill"/>, from 1 to 21.</summary>
    private static double Contrast(Color text, Color fill)
    {
        static double Channel(byte value)
        {
            var share = value / 255.0;
            return share <= 0.03928 ? share / 12.92 : Math.Pow((share + 0.055) / 1.055, 2.4);
        }

        static double Luminance(Color color) => (0.2126 * Channel(color.R)) + (0.7152 * Channel(color.G)) + (0.0722 * Channel(color.B));
        var (lighter, darker) = (Math.Max(Luminance(text), Luminance(fill)), Math.Min(Luminance(text), Luminance(fill)));
        return (lighter + 0.05) / (darker + 0.05);
    }

    private static async Task<(VideoEditorWindow Window, VideoEditorViewModel Editor)> OpenFromTileAsync(MainWindowViewModel viewModel, Guid attachmentId)
    {
        VideoEditorWindow? opened = null;
        void Capture(VideoEditorWindow window, RoutedEventArgs _) => opened = window;
        using var subscription = Window.WindowOpenedEvent.AddClassHandler<VideoEditorWindow>(Capture);

        var tile = Assert.Single(viewModel.Attachments.Items, item => item.Id == attachmentId);
        Assert.True(tile.CanEditVideo);
        tile.EditVideoCommand.Execute(null);
        await HeadlessShell.SettleUntilAsync(() => opened?.DataContext is VideoEditorViewModel { DurationMs: > 0, IsLoading: false });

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

                writer.Complete(DURATION_MS);
            }

            size = await staging.CommitAsync();
        }

        return await services.Attachments.AddRecordingAsync(
            noteId,
            "clip",
            new RecordingResult(storedName, size, WIDTH, HEIGHT, FRAME_COUNT, DURATION_MS, false, RecordingOutcome.Committed));
    }

    private static async Task<Attachment> AddMp4Async(AppServices services, Guid noteId)
    {
        var storedName = FileNameSanitizer.CreateStoredName(Guid.NewGuid(), AppConstants.MP4_EXTENSION);
        await TestFfmpeg.MakeClipAsync(
            services.FileStore.GetFullPath(storedName), MP4_SECONDS, 320, 240, 30, withAudio: true, fragmented: false, CancellationToken.None);
        return await services.Attachments.AddRecordingAsync(
            noteId,
            "demo.mp4",
            new RecordingResult(storedName, services.FileStore.GetSize(storedName), 320, 240, 0, MP4_SECONDS * 1_000, false, RecordingOutcome.Committed));
    }

    private static byte[] Hash(AppServices services, Attachment attachment) =>
        SHA256.HashData(File.ReadAllBytes(services.FileStore.GetFullPath(attachment.FileName)));
}
