using NotPad.Core;
using NotPad.Core.Recording;
using NotPad.Core.Recording.Editing;
using NotPad.ViewModels;
using Xunit;

namespace NotPad.Tests;

/// <summary>A recording whose edit was kept says so on its tile, "Continue editing", and the words go when the edit does.</summary>
public sealed class KeptEditTileTests
{
    [Fact]
    public Task Tile_WithAKeptEdit_OffersToContinueEditingAsync() =>
        HeadlessShell.RunAsync(
            async (_, viewModel, services) =>
            {
                IShellHost host = viewModel;
                await host.OpenNoteForCaptureAsync(CancellationToken.None);
                var noteId = viewModel.Attachments.NoteId!.Value;
                var storedName = FileNameSanitizer.CreateStoredName(Guid.NewGuid(), AppConstants.MP4_EXTENSION);
                await File.WriteAllBytesAsync(services.FileStore.GetFullPath(storedName), [0, 0, 0, 0]);
                var recording = await services.Attachments.AddRecordingAsync(
                    noteId, "demo.mp4", new RecordingResult(storedName, 4, 320, 240, 0, 3_000, false, RecordingOutcome.Committed));
                await viewModel.Attachments.LoadAsync(noteId, CancellationToken.None);

                var tile = Assert.Single(viewModel.Attachments.Items, item => item.Id == recording.Id);
                Assert.False(tile.HasKeptEdit);
                Assert.Equal("Edit video...", tile.EditVideoHeader);

                EditProjectStore store = new(services.Paths.RootDirectory, NullLogSink.Instance);
                await store.SaveAsync(recording.Id, EditDecisionList.Whole(3_000).Cut(0, 1_000), CancellationToken.None);
                viewModel.Attachments.RefreshKeptEdits();
                Assert.True(tile.HasKeptEdit);
                Assert.Equal("Continue editing...", tile.EditVideoHeader);

                store.Forget(recording.Id);
                viewModel.Attachments.RefreshKeptEdits();
                Assert.False(tile.HasKeptEdit);
            });
}
