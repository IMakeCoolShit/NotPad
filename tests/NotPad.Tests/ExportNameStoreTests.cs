using NotPad.Core;
using NotPad.Core.Recording.Editing;
using NotPad.Core.Recording.Editing.Sequence;
using Xunit;

namespace NotPad.Tests;

/// <summary>The name typed in Export, kept beside the edit: back when reopened, absent from a project without one.</summary>
public sealed class ExportNameStoreTests : IDisposable
{
    private const long RECORDING_MS = 10_000;

    private readonly TestEnvironment _environment = new();

    public void Dispose() => _environment.Dispose();

    [Fact]
    public async Task ExportName_IsKeptBesideTheEdit_AndAProjectWithoutOneHasNoneAsync()
    {
        EditProjectStore store = new(_environment.Paths.RootDirectory, NullLogSink.Instance);
        var source = Guid.NewGuid();
        var edits = EditDecisionList.Whole(RECORDING_MS).Cut(500, 900);

        await store.SaveAsync(source, edits, CancellationToken.None, " Launch ad ");
        Assert.Equal("Launch ad", await store.LoadExportNameAsync(source, CancellationToken.None));
        Assert.True((await store.LoadAsync(source, RECORDING_MS, CancellationToken.None))!.IsSameEdit(edits));

        await store.SaveAsync(source, edits, CancellationToken.None);
        Assert.Null(await store.LoadExportNameAsync(source, CancellationToken.None));
        Assert.DoesNotContain("ExportName", await File.ReadAllTextAsync(Path.Combine(store.FolderFor(source), "project.json")), StringComparison.Ordinal);
        Assert.Null(await store.LoadExportNameAsync(Guid.NewGuid(), CancellationToken.None));
    }

    [Fact]
    public async Task ExportName_InAnUnreadableProject_IsNoneAsync()
    {
        EditProjectStore store = new(_environment.Paths.RootDirectory, NullLogSink.Instance);
        var source = Guid.NewGuid();
        Directory.CreateDirectory(store.FolderFor(source));
        await File.WriteAllTextAsync(Path.Combine(store.FolderFor(source), "project.json"), "{ not json");

        Assert.Null(await store.LoadExportNameAsync(source, CancellationToken.None));
    }

    [Fact]
    public async Task LockedTracks_AreKeptBesideTheEdit_AsAFieldAnOlderNotPadSkipsAsync()
    {
        EditProjectStore store = new(_environment.Paths.RootDirectory, NullLogSink.Instance);
        var source = Guid.NewGuid();
        var edits = EditDecisionList.Whole(RECORDING_MS).Cut(500, 900);

        await store.SaveAsync(source, edits, CancellationToken.None, lockedTracks: [SequenceTrackKind.Voice, SequenceTrackKind.Video]);
        Assert.Equal([SequenceTrackKind.Video, SequenceTrackKind.Voice], await store.LoadLockedTracksAsync(source, CancellationToken.None));
        Assert.True((await store.LoadAsync(source, RECORDING_MS, CancellationToken.None))!.IsSameEdit(edits));

        await store.SaveAsync(source, edits, CancellationToken.None);
        Assert.Empty(await store.LoadLockedTracksAsync(source, CancellationToken.None));
        Assert.DoesNotContain("Locked", await File.ReadAllTextAsync(Path.Combine(store.FolderFor(source), "project.json")), StringComparison.Ordinal);
    }
}
