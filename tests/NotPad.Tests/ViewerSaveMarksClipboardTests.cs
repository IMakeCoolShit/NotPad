using Avalonia.Headless;
using Avalonia.Threading;
using NotPad.Core.Models;
using NotPad.ViewModels;
using Xunit;

namespace NotPad.Tests;

/// <summary>Saving marks in the viewer hands the marked-up picture on, so it can replace the capture on the clipboard.</summary>
public sealed class ViewerSaveMarksClipboardTests
{
    private static readonly Lazy<HeadlessUnitTestSession> _session = TestHeadless.Session;

    [Fact]
    public Task SaveMarks_PassesTheSavedPictureOnAsync() =>
        _session.Value.Dispatch(
            async () =>
            {
                using TestEnvironment environment = new();
                using AppServices services = new();
                await services.InitializeAsync(CancellationToken.None);
                var note = await services.Notes.CreateAsync("shots", cancellationToken: CancellationToken.None);
                const int edge = 8;
                var png = services.Codec.EncodePng(new byte[edge * edge * 4], edge, edge, edge * 4, 0);
                var image = await services.Attachments.AddImageAsync(note.Id, "Screenshot 1", png, CancellationToken.None);

                List<(Attachment Image, byte[] Png)> saved = [];
                using ViewerWindowViewModel viewer = new(
                    services.FileStore,
                    services.Codec,
                    services.Attachments,
                    services.Thumbnails,
                    _ => Task.CompletedTask,
                    null,
                    (attachment, png) =>
                    {
                        saved.Add((attachment, png.ToArray()));
                        return Task.CompletedTask;
                    },
                    services.Dialogs,
                    services.Log);

                await viewer.ShowAsync([image], image.Id);
                Dispatcher.UIThread.RunJobs();
                var save = Assert.IsType<Func<Task>>(viewer.ImageViewer?.SaveHandler);

                await save();

                var (copiedImage, marked) = Assert.Single(saved);
                Assert.Equal(image.Id, copiedImage.Id);
                Assert.NotEmpty(marked);
                return true;
            },
            CancellationToken.None);
}
