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
using NotPad.Core.Recording.Editing.Sequence;
using NotPad.ViewModels;
using NotPad.ViewModels.Inspector;
using NotPad.Views;
using NotPad.Views.Controls;
using NotPad.Views.Dialogs;
using Xunit;

namespace NotPad.Tests;

/// <summary>
/// The recording editor through the real shell: opened from a tile or the viewer, edited with its keys, saved as a
/// new attachment beside an untouched original, and asking before unsaved cuts are dropped.
/// </summary>
public sealed partial class VideoEditorShellTests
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
            await HeadlessShell.SettleUntilAsync(() => editor.HasExported && viewModel.Attachments.Items.Count == 2);

            var attachments = await services.Attachments.ListAsync(noteId);
            var saved = Assert.Single(attachments, attachment => attachment.Id != original.Id);
            Assert.Equal(AttachmentKind.Recording, saved.Kind);
            Assert.Equal(1_200, saved.DurationMs);

            // The editor stays open and says what it wrote; the shell says so too, as a new file.
            Assert.True(window.IsVisible);
            await HeadlessShell.PumpAsync(50);
            Assert.True(window.FindControl<Border>("ExportedBanner")!.IsEffectivelyVisible);
            Assert.Equal("Exported: " + saved.DisplayName, editor.ExportedText);
            Assert.True(window.FindControl<Button>("OpenExportedButton")!.IsEffectivelyEnabled);
            Assert.Equal(
                string.Format(CultureInfo.CurrentCulture, AttachmentsPanelViewModel.EDIT_SAVED_FORMAT, saved.DisplayName),
                viewModel.StatusBar.WarningText);
            using (var reader = RecordingReader.OpenFile(services.FileStore.GetFullPath(saved.FileName)))
            {
                Assert.Equal(1_200, reader.DurationMs);
            }

            Assert.Equal(hashBefore, Hash(services, original));

            // Close on the confirmation closes the editor without asking: nothing is unsaved.
            Click(window, window.FindControl<Button>("CloseAfterExportButton")!);
            await HeadlessShell.SettleUntilAsync(() => !window.IsVisible);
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

            var timeline = window.FindControl<TrackTimeline>("Timeline")!;
            var middle = timeline.TranslatePoint(timeline.PointAt(SequenceTrackKind.Video, 800), window)!.Value;
            window.MouseDown(middle, MouseButton.Left, RawInputModifiers.None);
            window.MouseUp(middle, MouseButton.Left, RawInputModifiers.None);
            Assert.Equal(new TimeRange(600, 1_000), editor.SelectedPart);
            Assert.Null(editor.InMs);

            HeadlessShell.Press(window, PhysicalKey.Delete, RawInputModifiers.None);
            Assert.Equal(2, editor.KeptRanges.Count);
            Assert.Single(editor.Cuts);

            PressClosingKey(window, PhysicalKey.S, RawInputModifiers.Control);
            await HeadlessShell.SettleUntilAsync(() => editor.HasExported && viewModel.Attachments.Items.Count == 2);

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
            await HeadlessShell.SettleUntilAsync(() => editor.HasExported && viewModel.Attachments.Items.Count == 2);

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
            await HeadlessShell.SettleUntilAsync(() => editor.HasExported);

            var saved = Assert.Single(await services.Attachments.ListAsync(noteId), attachment => attachment.Id != original.Id);
            Assert.Equal(1_000, saved.DurationMs);
            Assert.DoesNotContain(viewModel.Attachments.Items, tile => tile.Id == saved.Id);
            opened.Close();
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

            Assert.Equal("Timeline", AutomationProperties.GetName(window.FindControl<TrackTimeline>("Timeline")!));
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

            // A .nxrec has no sound: Shift+M does nothing, and the greyed button says why.
            HeadlessShell.Press(window, PhysicalKey.M, RawInputModifiers.Shift);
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
    public void TimelineHeight_ShowsVideoAndSoundOnTheSmallestWindow_AndGrowsOnABigOne()
    {
        var shortest = VideoEditorWindow.TimelineHeight(540);
        var big = VideoEditorWindow.TimelineHeight(1_080);

        var videoAndSound = TimelineMetrics.RULER_HEIGHT
            + TimelineMetrics.TrackHeight(SequenceTrackKind.Text, 1, empty: true)
            + TimelineMetrics.TrackHeight(SequenceTrackKind.Effects, 1, empty: true)
            + TimelineMetrics.TrackHeight(SequenceTrackKind.Video, 1)
            + TimelineMetrics.TrackHeight(SequenceTrackKind.RecordingSound, 1);
        Assert.True(shortest >= videoAndSound, $"{shortest}");
        Assert.True(big > shortest);
        Assert.True(VideoEditorWindow.TimelineHeight(420) <= shortest);
        Assert.True(VideoEditorWindow.TimelineHeight(4_000) <= 0.36 * 4_000);
    }

    [Fact]
    public void PanelWidths_LeaveThePlayerMostOfTheWidth_AndANarrowWindowTheRailOnly()
    {
        Assert.Equal((VideoEditorWindow.RAIL_WIDTH, 0.0), VideoEditorWindow.PanelWidths(760));
        foreach (var width in new[] { 1_000, 1_920, 2_560 })
        {
            var (media, inspector) = VideoEditorWindow.PanelWidths(width);
            Assert.True(width - media - inspector >= 0.4 * width, $"The player has {width - media - inspector} of {width}.");
        }

        Assert.True(VideoEditorWindow.PanelWidths(2_560).Inspector > VideoEditorWindow.PanelWidths(1_000).Inspector);
    }

    [Fact]
    public Task WindowSize_NarrowFoldsThePanelsToARailAndADrawer_TallGrowsTheTimelineAsync() =>
        HeadlessShell.RunAsync(async (_, viewModel, services) =>
        {
            var noteId = await ActiveNoteAsync(viewModel);
            var original = await AddNxrecAsync(services, noteId);
            await viewModel.Attachments.LoadAsync(noteId, CancellationToken.None);

            var (window, editor) = await OpenFromTileAsync(viewModel, original.Id);
            var root = window.FindControl<Panel>("Root")!;
            var timeline = window.FindControl<ScrollViewer>("TracksScroller")!;
            var media = window.FindControl<Border>("MediaPanel")!;
            var page = window.FindControl<Grid>("MediaPage")!;
            var inspector = window.FindControl<Border>("InspectorPanel")!;
            var properties = window.FindControl<Button>("PropertiesButton")!;

            window.Width = window.MinWidth;
            window.Height = window.MinHeight;
            await HeadlessShell.PumpAsync(50);
            Assert.Contains("narrow", root.Classes);
            Assert.Equal(VideoEditorWindow.RAIL_WIDTH, media.Bounds.Width, 1);
            Assert.False(page.IsEffectivelyVisible);
            Assert.False(inspector.IsEffectivelyVisible);
            Assert.True(properties.IsEffectivelyVisible);
            var shortTimeline = timeline.Bounds.Height;

            // A page picked on the rail opens as a flyout; Esc folds it away again.
            await OpenMediaTabAsync(window, "Text");
            Assert.True(page.IsEffectivelyVisible);
            Assert.True(window.FindControl<ItemsControl>("MediaTiles")!.ItemCount > 0);
            HeadlessShell.Press(window, PhysicalKey.Escape, RawInputModifiers.None);
            await HeadlessShell.PumpAsync(50);
            Assert.False(page.IsEffectivelyVisible);

            // Properties opens the Inspector as a drawer; its cross closes it.
            Click(window, properties);
            await HeadlessShell.PumpAsync(50);
            Assert.True(inspector.IsEffectivelyVisible);
            Assert.Equal(InspectorSubject.Project, editor.Inspector.Subject);
            Click(window, window.FindControl<Button>("InspectorCloseButton")!);
            await HeadlessShell.PumpAsync(50);
            Assert.False(inspector.IsEffectivelyVisible);

            window.Width = 1_600;
            window.Height = 1_000;
            await HeadlessShell.PumpAsync(50);
            Assert.DoesNotContain("narrow", root.Classes);
            Assert.True(page.IsEffectivelyVisible);
            Assert.True(inspector.IsEffectivelyVisible);
            Assert.False(properties.IsEffectivelyVisible);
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
            var timeline = window.FindControl<TrackTimeline>("Timeline")!;
            var menu = window.FindControl<ContextMenu>("LaneMenu")!;

            var header = window.FindControl<Button>("TimelineSplitButton")!;
            var onHeader = header.TranslatePoint(new Point(4, 4), window)!.Value;
            window.MouseDown(onHeader, MouseButton.Right, RawInputModifiers.None);
            window.MouseUp(onHeader, MouseButton.Right, RawInputModifiers.None);
            await HeadlessShell.PumpAsync(50);
            Assert.False(menu.IsOpen);

            var onPart = timeline.TranslatePoint(timeline.PointAt(SequenceTrackKind.Video, 500), window)!.Value;
            window.MouseDown(onPart, MouseButton.Right, RawInputModifiers.None);
            window.MouseUp(onPart, MouseButton.Right, RawInputModifiers.None);
            await HeadlessShell.PumpAsync(50);
            Assert.True(menu.IsOpen);

            var items = menu.Items.OfType<MenuItem>().ToList();
            var delete = Assert.Single(items, item => Equals(item.Header, "Delete"));
            Assert.True(delete.IsEffectivelyEnabled);
            Assert.Equal("S", Assert.Single(items, item => Equals(item.Header, "Split here")).InputGesture?.ToString());
            Assert.True(Assert.Single(items, item => Equals(item.Header, "Keep only this")).IsVisible);
            Assert.False(Assert.Single(items, item => Equals(item.Header, "Bring back what was cut here")).IsVisible);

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

            // A third of the height and more: the rest goes to the six tracks, all in sight without scrolling.
            var picture = window.FindControl<Image>("PreviewImage")!.FindAncestorOfType<Border>()!;
            Assert.True(picture.Bounds.Height >= 0.33 * window.MinHeight, $"The picture's area is {picture.Bounds.Height} tall.");

            // The Inspector's drawer opens over the player's side; the picture keeps its size under it.
            var width = picture.Bounds.Width;
            Click(window, window.FindControl<Button>("PropertiesButton")!);
            await HeadlessShell.PumpAsync(50);
            Assert.True(window.FindControl<Border>("InspectorPanel")!.IsEffectivelyVisible);
            Assert.Equal(width, picture.Bounds.Width, 1);
            Assert.True(picture.Bounds.Width >= 0.6 * window.MinWidth, $"The picture's area is {picture.Bounds.Width} wide.");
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

            Assert.True(editor.CanSave);
            var previous = window.RequestedThemeVariant;
            try
            {
                foreach (var theme in new[] { ThemeVariant.Light, ThemeVariant.Dark })
                {
                    window.RequestedThemeVariant = theme;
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
                window.RequestedThemeVariant = previous;
            }

            window.CloseWithoutAsking();

            static bool IsAccent(TemplatedControl control) => control.IsEffectivelyEnabled && control switch
            {
                Button button => button.Classes.Contains("primary") || button.Classes.Contains("save") || button.Classes.Contains("play")
                    || (button.Classes.Contains("saveMore") && button.Classes.Contains("ready")),
                ListBoxItem { IsSelected: true } item => item.FindAncestorOfType<ListBox>() is { } list
                    && (list.Classes.Contains("segments") || list.Classes.Contains("rail")),
                _ => false,
            };

            static string Describe(Control control) =>
                AutomationProperties.GetName(control) is { Length: > 0 } name ? name : control.Name ?? control.GetType().Name;
        });

    [Theory]
    [InlineData(760, 540)]
    [InlineData(1_000, 640)]
    [InlineData(1_920, 1_080)]
    [InlineData(2_560, 1_440)]
    public Task Layout_MediaPlayerAndInspectorSideBySide_OverAFullWidthTimeline_NothingOverlappingAsync(int width, int height) =>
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
            await HeadlessShell.PumpAsync(50);

            // Corner to corner: on a big screen the editor is drawn larger, so its own sizes are smaller than the window's.
            Rect InWindow(Visual visual) =>
                new(visual.TranslatePoint(default, window)!.Value, visual.TranslatePoint(new Point(visual.Bounds.Width, visual.Bounds.Height), window)!.Value);
            var media = InWindow(window.FindControl<Border>("MediaPanel")!);
            var player = InWindow(window.FindControl<Border>("ViewerPanel")!);
            var inspector = window.FindControl<Border>("InspectorPanel")!;
            var timeline = InWindow(window.FindControl<Border>("TimelinePanel")!);
            var transport = window.FindControl<Border>("TransportBar")!;
            var transportRect = InWindow(transport);

            Assert.True(media.Right <= player.X + 0.5, $"The media panel ({media}) runs under the player ({player}).");
            Assert.Equal(width >= VideoEditorWindow.NARROW_WIDTH, inspector.IsEffectivelyVisible);
            if (inspector.IsEffectivelyVisible)
            {
                Assert.True(player.Right <= InWindow(inspector).X + 0.5, $"The player ({player}) runs under the Inspector ({InWindow(inspector)}).");
                Assert.True(InWindow(inspector).Bottom <= timeline.Y + 0.5);
            }
            else
            {
                Assert.Equal(VideoEditorWindow.RAIL_WIDTH, media.Width, 1);
            }

            Assert.True(media.Bottom <= timeline.Y + 0.5 && player.Bottom <= timeline.Y + 0.5, "A panel runs into the timeline.");
            Assert.True(timeline.Width >= window.Bounds.Width - 16, $"The timeline is {timeline.Width} of {window.Bounds.Width} wide.");
            Assert.True(window.FindControl<Border>("ResultClock")!.IsEffectivelyVisible);
            Assert.Contains(transport, window.FindControl<ComboBox>("SpeedBox")!.GetVisualAncestors());
            foreach (var control in transport.GetVisualDescendants().OfType<Control>().Where(control => control.IsEffectivelyVisible && control is Button or TextBlock))
            {
                var rect = InWindow(control);
                Assert.True(rect.X >= transportRect.X - 0.5 && rect.Right <= transportRect.Right + 0.5, $"{control} ({rect}) spills out of the transport ({transportRect}).");
            }

            var buttons = transport.GetVisualDescendants().OfType<Button>().Where(button => button.IsEffectivelyVisible).Select(InWindow).ToList();
            Assert.All(buttons, a => Assert.DoesNotContain(buttons, b => a != b && a.Intersects(b)));
            var picture = window.FindControl<Image>("PreviewImage")!.FindAncestorOfType<Border>()!;
            Assert.True(picture.Bounds.Height >= 0.3 * height, $"The picture's area is {picture.Bounds.Height} tall.");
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

            // Waited for, not slept on: the picture arrives from another thread, and a busy machine takes its time.
            await HeadlessShell.SettleUntilAsync(() => editor.Preview != null && window.Bounds.Width == window.MinWidth);

            // Phones: the longest list, with Fill the frame under it; Export opens the dialog with every option in it.
            editor.SelectedShape = editor.ShapeChoices.First(choice => choice.Value == SaveShape.Tall);
            Click(window, window.FindControl<Button>("ExportButton")!);
            var card = window.FindControl<Border>("ExportCard")!;
            var scroller = window.FindControl<ScrollViewer>("SaveOptionsScroller")!;
            await HeadlessShell.SettleUntilAsync(() => editor.IsExportOpen && scroller.IsEffectivelyVisible && card.Bounds.Height > 0);
            window.UpdateLayout();
            Assert.True(editor.IsExportOpen);
            Assert.True(scroller.IsEffectivelyVisible);
            var top = card.TranslatePoint(default, window)!.Value;
            Assert.True(top.X >= 0 && top.Y >= 0 && top.X + card.Bounds.Width <= window.Bounds.Width && top.Y + card.Bounds.Height <= window.Bounds.Height,
                $"The dialog ({top}, {card.Bounds.Size}) runs past the window ({window.Bounds.Size}).");
            Assert.True(window.FindControl<CheckBox>("FillFrameBox")!.IsEffectivelyVisible);
            Assert.True(window.FindControl<Button>("SaveButton")!.IsEffectivelyVisible);

            // The Name box opens filled in with the usual name.
            var nameBox = window.FindControl<TextBox>("ExportNameBox")!;
            Assert.True(nameBox.IsEffectivelyVisible);
            Assert.EndsWith(" (edited)", nameBox.Text, StringComparison.Ordinal);
            HeadlessShell.Press(window, PhysicalKey.Escape, RawInputModifiers.None);
            Assert.False(editor.IsExportOpen);
            window.CloseWithoutAsking();
        });

    [Fact]
    public Task ChangesPanel_ListsTheEdit_TheCrossRemovesOne_AndANarrowWindowShowsItAsAFlyoutAsync() =>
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
            await OpenMediaTabAsync(window, "Changes");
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
            await OpenMediaTabAsync(window, "Changes");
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
            var split = window.FindControl<Button>("TimelineSplitButton")!;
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
                ("TimelineSplitButton", "Split"), ("TimelineDeleteButton", "Delete"), ("CropButton", "Crop"), ("HideAreaButton", "Blur"),
                ("ExportButton", "Export"),
            })
            {
                var button = window.FindControl<Button>(name)!;
                var words = button.GetVisualDescendants().OfType<TextBlock>().Where(text => text.IsEffectivelyVisible).Select(text => text.Text).ToList();
                Assert.Equal(label, words[0]);
                Assert.True(ToolTip.GetShowOnDisabled(button) || button.IsEffectivelyEnabled, name);
            }

            // Nothing is selected, so Delete is off, and its tooltip still says what it does.
            var delete = window.FindControl<Button>("TimelineDeleteButton")!;
            Assert.False(delete.IsEffectivelyEnabled);
            Assert.Contains("selected clip", ToolTip.GetTip(delete) as string, StringComparison.Ordinal);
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

            // The box is drawn over the picture, so the picture must be there and laid out first. It arrives from another
            // thread: waited for, not slept on, so a busy machine cannot leave the drag on an empty, zero-sized image.
            var image = window.FindControl<Image>("PreviewImage")!;
            await HeadlessShell.SettleUntilAsync(() => editor.Preview != null && image.Bounds.Width > 0 && window.Bounds.Width == 1_000);

            // Hide over the player, then a drag across the picture draws the box; the guide steps aside for it.
            Click(window, window.FindControl<Button>("HideAreaButton")!);
            await HeadlessShell.SettleUntilAsync(() => editor.PictureMode == PictureEditMode.Hide);
            window.UpdateLayout();
            Assert.Equal(PictureEditMode.Hide, editor.PictureMode);
            Assert.False(window.FindControl<Border>("Guide")!.IsEffectivelyVisible);
            Point At(double x, double y) => image.TranslatePoint(new Point(image.Bounds.Width * x, image.Bounds.Height * y), window)!.Value;
            window.MouseDown(At(0.2, 0.2), MouseButton.Left, RawInputModifiers.None);
            window.MouseMove(At(0.4, 0.4), RawInputModifiers.LeftMouseButton);
            window.MouseMove(At(0.6, 0.7), RawInputModifiers.LeftMouseButton);
            window.MouseUp(At(0.6, 0.7), MouseButton.Left, RawInputModifiers.None);
            await HeadlessShell.SettleUntilAsync(() => editor.HiddenAreas.Count > 0 && window.FindControl<Border>("HiddenAreaCard")!.IsEffectivelyVisible);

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
            await HeadlessShell.SettleUntilAsync(() => editor.PictureMode == PictureEditMode.Crop);
            Assert.True(window.FindControl<ListBox>("CropShapes")!.IsEffectivelyVisible);
            editor.SetCrop(new PictureRect(0, 0, 0.5, 0.5));
            Click(window, window.FindControl<Button>("CropDoneButton")!);
            await HeadlessShell.SettleUntilAsync(() => editor.PictureMode == PictureEditMode.None);
            Assert.Equal(PictureEditMode.None, editor.PictureMode);

            PressClosingKey(window, PhysicalKey.S, RawInputModifiers.Control);
            await HeadlessShell.SettleUntilAsync(() => editor.HasExported && viewModel.Attachments.Items.Count == 2);
            var saved = Assert.Single(await services.Attachments.ListAsync(noteId), attachment => attachment.Id != original.Id);
            using var reader = RecordingReader.OpenFile(services.FileStore.GetFullPath(saved.FileName));
            Assert.Equal((WIDTH / 2, HEIGHT / 2), (reader.Width, reader.Height));
            Assert.Equal(DURATION_MS, reader.DurationMs);
        });

    [Fact]
    public Task Nxrec_SmallWindow_ArrowZoomAndSpeedUp_FromTheButtons_SettingsInTheDrawer_AndSaveAsync() =>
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

            // Arrow over the player; a drag up and to the left points the arrow there, and its strip sits above the picture.
            Click(window, window.FindControl<Button>("DrawArrowButton")!);
            await HeadlessShell.PumpAsync(50);
            Assert.True(window.FindControl<TextBlock>("DrawingModeHint")!.IsEffectivelyVisible);
            Assert.False(OnWindow(window.FindControl<TextBlock>("DrawingModeHint")!).Intersects(OnWindow(image)), "The drawing strip covers the picture");
            Drag(At(0.7, 0.7), At(0.3, 0.3));
            await HeadlessShell.PumpAsync(50);

            var mark = Assert.Single(editor.Marks);
            Assert.Equal((MarkShape.Arrow, ArrowTip.TopLeft), (mark.Shape, mark.Tip));
            var inspector = window.FindControl<Border>("InspectorPanel")!;
            Click(window, window.FindControl<Button>("PropertiesButton")!);
            await HeadlessShell.PumpAsync(50);
            Assert.True(inspector.IsEffectivelyVisible);
            Assert.True(window.FindControl<Border>("MarkCard")!.IsEffectivelyVisible);
            Click(window, window.FindControl<Button>("InspectorRemoveButton")!);
            await HeadlessShell.PumpAsync(50);
            Assert.Empty(editor.Marks);
            HeadlessShell.Press(window, PhysicalKey.Z, RawInputModifiers.Control);
            await HeadlessShell.PumpAsync(50);
            Assert.Single(editor.Marks);
            editor.DeselectLookCommand.Execute(null);

            // A hidden area's settings, too, in the drawer.
            Click(window, window.FindControl<Button>("HideAreaButton")!);
            await HeadlessShell.PumpAsync(50);
            Drag(At(0.1, 0.1), At(0.3, 0.3));
            await HeadlessShell.PumpAsync(50);
            Assert.True(window.FindControl<Border>("HiddenAreaCard")!.IsEffectivelyVisible);
            editor.DeselectLookCommand.Execute(null);

            // Zoom in over the first half: the drawn box is kept to the picture's shape.
            Mark(window, editor, 0, DURATION_MS / 2);
            Click(window, window.FindControl<Button>("ZoomPictureButton")!);
            await HeadlessShell.PumpAsync(50);
            Assert.Equal(PictureEditMode.Zoom, editor.PictureMode);
            Drag(At(0.5, 0.5), At(0.9, 0.7));
            await HeadlessShell.PumpAsync(50);
            var zoom = Assert.Single(editor.Zooms);
            Assert.Equal(new TimeRange(0, DURATION_MS / 2), zoom.Shown);
            Assert.True(window.FindControl<Border>("ZoomCard")!.IsEffectivelyVisible);
            editor.DeselectLookCommand.Execute(null);
            editor.ClearMarksCommand.Execute(null);

            // Split in the middle, select the second clip, then 4x on the Inspector's Speed page: three quarters of that
            // half come off the result.
            editor.SeekTo(DURATION_MS / 2);
            Click(window, window.FindControl<Button>("TimelineSplitButton")!);
            await HeadlessShell.PumpAsync(50);
            editor.Timeline.Select(editor.Timeline.TrackOf(SequenceTrackKind.Video).Clips[1]);
            await HeadlessShell.PumpAsync(50);
            Assert.Equal(InspectorSubject.VideoClip, editor.Inspector.Subject);
            Click(window, window.FindControl<Button>("PropertiesButton")!);
            await HeadlessShell.PumpAsync(50);
            await OpenInspectorTabAsync(window, "Speed");
            var fourTimes = window.FindControl<ItemsControl>("SpeedUpChoices")!.GetVisualDescendants().OfType<Button>()
                .Single(button => AutomationProperties.GetName(button) == "4x");
            Click(window, fourTimes);
            await HeadlessShell.PumpAsync(50);
            Assert.Equal((DURATION_MS / 2) + (DURATION_MS / 8), editor.Edits!.ResultDurationMs);
            Assert.Single(editor.Timeline.TrackOf(SequenceTrackKind.Video).Clips, clip => clip.Part!.IsSpedUp);

            PressClosingKey(window, PhysicalKey.S, RawInputModifiers.Control);
            await HeadlessShell.SettleUntilAsync(() => editor.HasExported && viewModel.Attachments.Items.Count == 2);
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

            // Text on the media panel, then the Caption tile's "+": the words go in at the playhead, their settings showing.
            await OpenMediaTabAsync(window, "Text");
            editor.NewCaptionText = "Hello";
            var tile = window.FindControl<ItemsControl>("MediaTiles")!.ContainerFromIndex(0)!;
            Click(window, tile.GetVisualDescendants().OfType<Button>().Single(button => button.Classes.Contains("tileAdd")));
            await HeadlessShell.SettleUntilAsync(() => editor.Captions.Count == 1);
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

            // Done lets the words go; a click on them in Changes shows their settings again.
            Click(window, window.FindControl<Button>("SelectedLookDoneButton")!);
            await HeadlessShell.PumpAsync(50);
            Assert.False(window.FindControl<Border>("CaptionCard")!.IsEffectivelyVisible);
            await OpenMediaTabAsync(window, "Changes");
            var row = window.FindControl<ItemsControl>("ChangesList")!.ContainerFromIndex(0)!.GetVisualDescendants().OfType<Button>()
                .First(button => button.Classes.Contains("changeRow"));
            Click(window, row);
            await HeadlessShell.PumpAsync(50);
            Assert.Equal(InspectorSubject.Text, editor.Inspector.Subject);
            Assert.True(window.FindControl<Border>("CaptionCard")!.IsEffectivelyVisible);
            editor.DeselectLookCommand.Execute(null);

            editor.FadeIn = true;
            editor.FadeOut = true;
            Assert.Equal([EditorChangeKind.Text, EditorChangeKind.FadeIn, EditorChangeKind.FadeOut],
                editor.Changes.Select(change => change.Kind).Order());

            editor.SaveCommand.Execute(null);
            await HeadlessShell.SettleUntilAsync(() => editor.HasExported && viewModel.Attachments.Items.Count == 2);
            var saved = Assert.Single(await services.Attachments.ListAsync(noteId), attachment => attachment.Id != original.Id);
            Assert.InRange(saved.DurationMs ?? 0, (MP4_SECONDS * 1_000) - 200, (MP4_SECONDS * 1_000) + 200);
            Assert.True(services.FileStore.Exists(saved.FileName));
        });

    /// <summary>A key that may close the window: no release is sent to a window that has gone.</summary>
    private static void PressClosingKey(Window window, PhysicalKey key, RawInputModifiers modifiers)
    {
        HeadlessShell.FocusWithin(window);
        window.KeyPressQwerty(key, modifiers);
        Dispatcher.UIThread.RunJobs();
    }

    /// <summary>Picks the media panel's page named <paramref name="label"/> on its rail, with a click.</summary>
    private static async Task OpenMediaTabAsync(Window window, string label)
    {
        var rail = window.FindControl<ListBox>("MediaRail")!;
        var tab = rail.GetVisualDescendants().OfType<ListBoxItem>().Single(item => (item.DataContext as EditorChoice)?.Label == label);
        Click(window, tab);
        await HeadlessShell.PumpAsync(50);
        Assert.Equal(label, (rail.SelectedItem as EditorChoice)?.Label);
    }

    /// <summary>Picks the Inspector's tab named <paramref name="label"/>, with a click.</summary>
    private static async Task OpenInspectorTabAsync(Window window, string label)
    {
        var tabs = window.FindControl<ListBox>("InspectorTabs")!;
        var tab = tabs.GetVisualDescendants().OfType<ListBoxItem>().Single(item => (item.DataContext as EditorChoice)?.Label == label);
        Click(window, tab);
        await HeadlessShell.PumpAsync(50);
        Assert.Equal(label, (tabs.SelectedItem as EditorChoice)?.Label);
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
