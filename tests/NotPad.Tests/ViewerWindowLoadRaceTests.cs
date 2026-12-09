using Avalonia.Headless;
using Avalonia.Threading;
using NotPad.Core;
using NotPad.Core.Models;
using NotPad.Core.Recording;
using NotPad.ViewModels;
using Xunit;

namespace NotPad.Tests;

/// <summary>Two loads in flight in the viewer: the later one wins and the earlier one's file is let go.</summary>
/// <remarks>
/// The bug: arrowing quickly through recordings let a slow earlier decode land after the later
/// one, so the viewer showed the wrong recording and leaked a reader that kept its file locked.
/// </remarks>
public sealed class ViewerWindowLoadRaceTests
{
    private static readonly Lazy<HeadlessUnitTestSession> _session = TestHeadless.Session;

    [Fact]
    public Task OverlappingLoads_LastOneWins_AndTheFirstFileIsReleasedAsync() =>
        _session.Value.Dispatch(
            async () =>
            {
                using TestEnvironment environment = new();
                using AppServices services = new();
                await services.InitializeAsync(CancellationToken.None);

                var first = WriteRecording(services, 64, 48);
                var second = WriteRecording(services, 128, 96);
                using ViewerWindowViewModel viewer = new(
                    services.FileStore, services.Codec, services.Attachments, services.Thumbnails, _ => Task.CompletedTask, null, (_, _) => Task.CompletedTask, services.Dialogs, services.Log);

                var firstLoad = viewer.ShowAsync([first], first.Id);
                var secondLoad = viewer.ShowAsync([second], second.Id);
                await Task.WhenAll(firstLoad, secondLoad);
                Dispatcher.UIThread.RunJobs();

                Assert.NotNull(viewer.Player);
                Assert.Equal(128, viewer.Player.PixelWidth);
                Assert.Null(viewer.FailureText);

                File.Delete(services.FileStore.GetFullPath(first.FileName));
                Assert.False(File.Exists(services.FileStore.GetFullPath(first.FileName)));
                return true;
            },
            CancellationToken.None);

    [Fact]
    public Task GenericFiles_AreLeftOutOfNextAndPreviousAsync() =>
        _session.Value.Dispatch(
            async () =>
            {
                using TestEnvironment environment = new();
                using AppServices services = new();
                await services.InitializeAsync(CancellationToken.None);

                var recording = WriteRecording(services, 64, 48);
                Attachment video = new()
                {
                    Kind = AttachmentKind.File,
                    DisplayName = "clip.mp4",
                    FileName = FileNameSanitizer.CreateStoredName(Guid.NewGuid(), AppConstants.MP4_EXTENSION),
                    ContentType = AppConstants.MP4_CONTENT_TYPE,
                    CreatedUtc = DateTime.UtcNow
                };
                using ViewerWindowViewModel viewer = new(
                    services.FileStore, services.Codec, services.Attachments, services.Thumbnails, _ => Task.CompletedTask, null, (_, _) => Task.CompletedTask, services.Dialogs, services.Log);

                await viewer.ShowAsync([recording, video], recording.Id);
                Dispatcher.UIThread.RunJobs();

                Assert.Equal("1 of 1", viewer.PositionText);
                Assert.Null(viewer.FailureText);
                return true;
            },
            CancellationToken.None);

    private static Attachment WriteRecording(AppServices services, int width, int height)
    {
        Attachment attachment = new()
        {
            Kind = AttachmentKind.Recording,
            DisplayName = "rec",
            FileName = FileNameSanitizer.CreateStoredName(Guid.NewGuid(), AppConstants.RECORDING_EXTENSION),
            ContentType = AppConstants.RECORDING_CONTENT_TYPE,
            Width = width,
            Height = height,
            CreatedUtc = DateTime.UtcNow
        };

        var path = services.FileStore.GetFullPath(attachment.FileName);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var frame = services.Codec.EncodeJpeg(new byte[width * height * 4], width, height, width * 4, 80, 0);
        using (var stream = File.Create(path))
        using (var writer = RecordingWriter.Create(stream, width, height, RecordingCodec.Jpeg, DateTime.UtcNow, leaveOpen: true))
        {
            writer.WriteFrame(0, frame);
            writer.Complete(100);
        }

        attachment.ByteSize = new FileInfo(path).Length;
        return attachment;
    }
}
