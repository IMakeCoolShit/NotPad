using NotPad.Core.Data;
using NotPad.Core.Models;
using NotPad.Core.Sync;
using Xunit;

namespace NotPad.Tests;

/// <summary>File and directory names for synced notes: sanitised, one level, and never colliding.</summary>
public sealed class SyncFileNamerTests : IAsyncLifetime
{
    private const string FOLDER_KEY = "key";

    private readonly TestEnvironment _environment = new();
    private readonly SyncStateRepository _state;
    private readonly string _root;

    public SyncFileNamerTests()
    {
        _state = new SyncStateRepository(_environment.ConnectionFactory);
        _root = Path.Combine(_environment.RootDirectory, "scratch-sync");
        Directory.CreateDirectory(_root);
    }

    public Task InitializeAsync() => _environment.MigrateAsync(CancellationToken.None);

    public Task DisposeAsync()
    {
        _environment.Dispose();
        return Task.CompletedTask;
    }

    [Theory]
    [InlineData("Shopping", "Shopping.md")]
    [InlineData("CON", "untitled.md")]
    [InlineData("con.txt", "_con.txt.md")]
    [InlineData(".hidden", "_.hidden.md")]
    [InlineData("..", "untitled.md")]
    [InlineData("a/b\\c", "a_b_c.md")]
    [InlineData("", "untitled.md")]
    public void BaseName_IsASafeSingleFileName(string title, string expected) =>
        Assert.Equal(expected, SyncFileNamer.BaseName(title));

    [Theory]
    [InlineData(null, null)]
    [InlineData("", null)]
    [InlineData("Work", "Work")]
    [InlineData("..", "_")]
    [InlineData(".", "_")]
    [InlineData(".notpad-conflicts", "_.notpad-conflicts")]
    [InlineData("CON", "_CON")]
    [InlineData("lpt1.x", "_lpt1.x")]
    [InlineData("a/b", "a_b")]
    [InlineData("trailing. ", "trailing")]
    public void FolderSegment_IsOneOrdinaryEntry(string? folderName, string? expected) =>
        Assert.Equal(expected, SyncFileNamer.FolderSegment(folderName));

    [Fact]
    public async Task ChooseAsync_SkipsNamesTakenOnDiskOrByAnotherNoteAsync()
    {
        var noteId = Guid.NewGuid();
        File.WriteAllText(Path.Combine(_root, "Plan.md"), "stranger");
        await _state.UpsertAsync(new SyncFileState(Guid.NewGuid(), FOLDER_KEY, "Plan (2).md", 1, DateTime.UtcNow, 0, DateTime.UtcNow), CancellationToken.None);

        var onDisk = await SyncFileNamer.ChooseAsync(_root, FOLDER_KEY, null, "Plan", noteId, requireFreeOnDisk: true, _state, CancellationToken.None);
        var dbOnly = await SyncFileNamer.ChooseAsync(_root, FOLDER_KEY, null, "Plan", noteId, requireFreeOnDisk: false, _state, CancellationToken.None);

        Assert.Equal("Plan (3).md", onDisk);
        Assert.Equal("Plan.md", dbOnly);
    }

    [Fact]
    public async Task ChooseAsync_PastNinetyNine_UsesTheNoteIdAsync()
    {
        var noteId = Guid.NewGuid();
        File.WriteAllText(Path.Combine(_root, "Full.md"), string.Empty);
        for (var suffix = 2; suffix <= 99; suffix++)
        {
            File.WriteAllText(Path.Combine(_root, $"Full ({suffix}).md"), string.Empty);
        }

        var chosen = await SyncFileNamer.ChooseAsync(_root, FOLDER_KEY, null, "Full", noteId, requireFreeOnDisk: true, _state, CancellationToken.None);

        Assert.Equal($"Full {noteId:N}.md", chosen);
        Assert.True(SyncFileNamer.IsNameFor(chosen, "Full", noteId));
    }

    [Fact]
    public async Task ChooseAsync_PutsFolderNotesInTheSegmentAsync()
    {
        var chosen = await SyncFileNamer.ChooseAsync(_root, FOLDER_KEY, "Work", "Plan", Guid.NewGuid(), requireFreeOnDisk: true, _state, CancellationToken.None);

        Assert.Equal(Path.Combine("Work", "Plan.md"), chosen);
    }

    [Theory]
    [InlineData("Plan.md", true)]
    [InlineData("plan.MD", true)]
    [InlineData("Plan (2).md", true)]
    [InlineData("Plan (99).md", true)]
    [InlineData("Plan (100).md", false)]
    [InlineData("Plan (1).md", false)]
    [InlineData("Plan (x).md", false)]
    [InlineData("Other.md", false)]
    public void IsNameFor_RecognisesEveryNameChooseCouldGive(string fileName, bool expected) =>
        Assert.Equal(expected, SyncFileNamer.IsNameFor(fileName, "Plan", Guid.NewGuid()));
}