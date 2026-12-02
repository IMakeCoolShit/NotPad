using System.Text;
using NotPad.Core;
using NotPad.Core.Storage;
using Xunit;

namespace NotPad.Tests;

/// <summary>Covers atomicity, the abort path, the sweeps and the path-traversal guard.</summary>
/// <remarks>
/// <para>
/// Three classes of bug. <b>Atomicity</b>: a write that leaves a partial file in
/// <c>attachments/</c> produces an attachment row pointing at a truncated image, which looks
/// like a decoder bug for as long as it takes someone to check the byte count.
/// <b>Leakage</b>: an aborted write that leaves its staging file behind fills the data folder
/// with invisible garbage, and after a mid-recording crash that garbage can be hundreds of
/// megabytes. <b>Traversal</b>: <c>GetFullPath</c> is the only thing standing between a tampered
/// database row and an arbitrary file write.
/// </para>
/// </remarks>
public sealed class AttachmentFileStoreTests : IDisposable
{
    private readonly TestEnvironment _environment = new();
    private readonly AttachmentFileStore _store;

    public AttachmentFileStoreTests()
    {
        _store = new AttachmentFileStore(_environment.Paths, _environment.Log);
    }

    public void Dispose() => _environment.Dispose();

    [Theory]
    [InlineData("../evil.png")]
    [InlineData("..\\evil.png")]
    [InlineData("sub/dir/file.png")]
    [InlineData("/etc/passwd")]
    [InlineData("C:\\Windows\\System32\\config\\SAM")]
    [InlineData("not-a-guid.png")]
    [InlineData("0123456789abcdef0123456789abcdef.exe")]
    [InlineData("")]
    public void GetFullPath_AnythingOtherThanAGeneratedName_Throws(string fileName)
    {
        Assert.Throws<ArgumentException>(() => _store.GetFullPath(fileName));
    }

    [Fact]
    public void GetFullPath_GeneratedName_ResolvesInsideTheAttachmentsFolder()
    {
        var fileName = NewFileName();

        var resolved = _store.GetFullPath(fileName);

        Assert.Equal(Path.Combine(_environment.Paths.AttachmentsDirectory, fileName), resolved);
    }

    [Fact]
    public async Task WriteAsync_LeavesTheFileInPlaceAndNothingInTempAsync()
    {
        var fileName = NewFileName();
        var content = Encoding.ASCII.GetBytes("some png bytes");

        var byteSize = await _store.WriteAsync(fileName, content, CancellationToken.None);

        Assert.Equal(content.Length, byteSize);
        Assert.True(_store.Exists(fileName));
        Assert.Equal(content, await File.ReadAllBytesAsync(_store.GetFullPath(fileName), CancellationToken.None));
        Assert.Empty(Directory.GetFiles(_environment.Paths.TempDirectory));
    }

    [Fact]
    public async Task WriteAsync_SameNameTwice_OverwritesRatherThanFailingAsync()
    {
        var fileName = NewFileName();

        await _store.WriteAsync(fileName, Encoding.ASCII.GetBytes("first"), CancellationToken.None);
        await _store.WriteAsync(fileName, Encoding.ASCII.GetBytes("second"), CancellationToken.None);

        Assert.Equal("second", await File.ReadAllTextAsync(_store.GetFullPath(fileName), CancellationToken.None));
        Assert.Empty(Directory.GetFiles(_environment.Paths.TempDirectory));
    }

    [Fact]
    public async Task BeginWrite_DisposedWithoutCommitting_LeavesNothingAnywhereAsync()
    {
        var fileName = NewFileName();
        string stagingPath;

        await using (var staging = _store.BeginWrite(fileName))
        {
            stagingPath = staging.StagingPath;
            await staging.Stream.WriteAsync(Encoding.ASCII.GetBytes("half a recording"), CancellationToken.None);
        }

        Assert.False(_store.Exists(fileName), "an uncommitted write must never appear in attachments/");
        Assert.False(File.Exists(stagingPath), "and it must not be left behind in tmp/ either");
    }

    [Fact]
    public async Task BeginWrite_ExplicitAbort_DeletesTheStagingFileAsync()
    {
        var fileName = NewFileName();

        await using var staging = _store.BeginWrite(fileName);
        await staging.Stream.WriteAsync(Encoding.ASCII.GetBytes("abandoned"), CancellationToken.None);
        staging.Abort();

        Assert.False(File.Exists(staging.StagingPath));
        Assert.False(_store.Exists(fileName));
    }

    [Fact]
    public async Task BeginWrite_CommitTwice_IsRejectedAsync()
    {
        var fileName = NewFileName();

        await using var staging = _store.BeginWrite(fileName);
        await staging.Stream.WriteAsync(Encoding.ASCII.GetBytes("once"), CancellationToken.None);
        await staging.CommitAsync(CancellationToken.None);

        await Assert.ThrowsAsync<InvalidOperationException>(() => staging.CommitAsync(CancellationToken.None));
    }

    [Fact]
    public async Task BeginWrite_StagingFileLivesInTempUntilCommitAsync()
    {
        var fileName = NewFileName();

        await using var staging = _store.BeginWrite(fileName);
        await staging.Stream.WriteAsync(Encoding.ASCII.GetBytes("in flight"), CancellationToken.None);

        Assert.StartsWith(_environment.Paths.TempDirectory, staging.StagingPath, StringComparison.Ordinal);
        Assert.False(_store.Exists(fileName), "a file in flight must not be visible in attachments/");

        await staging.CommitAsync(CancellationToken.None);

        Assert.True(_store.Exists(fileName));
        Assert.Equal(fileName, staging.FinalFileName);
    }

    [Fact]
    public async Task ImportAsync_CopiesAnExternalFileInAsync()
    {
        var sourcePath = _environment.CreateScratchFile("source.png", Encoding.ASCII.GetBytes("imported bytes"));
        var fileName = NewFileName();

        var byteSize = await _store.ImportAsync(sourcePath, fileName, CancellationToken.None);

        Assert.Equal(14, byteSize);
        Assert.True(_store.Exists(fileName));
        Assert.True(File.Exists(sourcePath), "importing copies, it does not move the user's file");
    }

    [Fact]
    public async Task ImportAsync_MissingSource_ThrowsAndWritesNothingAsync()
    {
        var fileName = NewFileName();
        var missingPath = Path.Combine(_environment.RootDirectory, "does-not-exist.png");

        await Assert.ThrowsAsync<FileNotFoundException>(() => _store.ImportAsync(missingPath, fileName, CancellationToken.None));

        Assert.False(_store.Exists(fileName));
        Assert.Empty(Directory.GetFiles(_environment.Paths.TempDirectory));
    }

    [Fact]
    public async Task OpenRead_ReturnsWhatWasWrittenAsync()
    {
        var fileName = NewFileName();
        await _store.WriteAsync(fileName, Encoding.ASCII.GetBytes("round trip"), CancellationToken.None);

        await using var stream = _store.OpenRead(fileName);
        using StreamReader reader = new(stream, Encoding.ASCII);

        Assert.Equal("round trip", await reader.ReadToEndAsync(CancellationToken.None));
    }

    [Fact]
    public async Task GetSize_MatchesWhatWasWritten_AndIsZeroWhenAbsentAsync()
    {
        var fileName = NewFileName();

        Assert.Equal(0L, _store.GetSize(fileName));

        await _store.WriteAsync(fileName, Encoding.ASCII.GetBytes("12345"), CancellationToken.None);

        Assert.Equal(5L, _store.GetSize(fileName));
    }

    [Fact]
    public void Delete_FileThatIsAlreadyGone_IsNotAnError()
    {
        _store.Delete(NewFileName());
    }

    [Fact]
    public async Task Delete_RemovesTheFileFromDiskAsync()
    {
        var fileName = NewFileName();
        await _store.WriteAsync(fileName, Encoding.ASCII.GetBytes("doomed"), CancellationToken.None);

        _store.Delete(fileName);

        Assert.False(_store.Exists(fileName));
    }

    [Fact]
    public async Task SweepOrphans_QuarantinesTheUnknownFilesAndLeavesForeignOnesAloneAsync()
    {
        var kept = NewFileName();
        var orphan = NewFileName();
        var strayExecutable = "dropped-in.exe";

        await _store.WriteAsync(kept, Encoding.ASCII.GetBytes("keep"), CancellationToken.None);
        await _store.WriteAsync(orphan, Encoding.ASCII.GetBytes("sweep"), CancellationToken.None);
        await File.WriteAllTextAsync(
            Path.Combine(_environment.Paths.AttachmentsDirectory, strayExecutable), "MZ", CancellationToken.None);

        Age(_store.GetFullPath(orphan));
        Age(Path.Combine(_environment.Paths.AttachmentsDirectory, strayExecutable));

        var removed = _store.SweepOrphans(new HashSet<string>(StringComparer.Ordinal) { kept });

        Assert.Equal(1, removed);
        Assert.True(_store.Exists(kept));
        Assert.False(_store.Exists(orphan));
        Assert.True(
            File.Exists(Path.Combine(_environment.Paths.OrphansDirectory, orphan)),
            "an orphan is quarantined, not deleted: the database that made it look orphaned may be the thing that is wrong");
        Assert.True(
            File.Exists(Path.Combine(_environment.Paths.AttachmentsDirectory, strayExecutable)),
            "the data root can be pointed at a folder full of the user's own files, so only machine-generated names are candidates");
    }

    [Fact]
    public async Task SweepOrphans_NothingToRemove_ReturnsZeroAsync()
    {
        var kept = NewFileName();
        await _store.WriteAsync(kept, Encoding.ASCII.GetBytes("keep"), CancellationToken.None);

        Assert.Equal(0, _store.SweepOrphans(new HashSet<string>(StringComparer.Ordinal) { kept }));
    }

    [Fact]
    public async Task SweepStaging_RemovesStaleStagingFilesAndLeavesAttachmentsAloneAsync()
    {
        var kept = NewFileName();
        await _store.WriteAsync(kept, Encoding.ASCII.GetBytes("keep"), CancellationToken.None);

        var first = Path.Combine(_environment.Paths.TempDirectory, "abandoned.part");
        var second = Path.Combine(_environment.Paths.TempDirectory, "another.part");

        await File.WriteAllTextAsync(first, "partial recording", CancellationToken.None);
        await File.WriteAllTextAsync(second, "partial recording", CancellationToken.None);

        Age(first);
        Age(second);

        var removed = _store.SweepStaging();

        Assert.Equal(2, removed);
        Assert.Empty(Directory.GetFiles(_environment.Paths.TempDirectory));
        Assert.True(_store.Exists(kept));
    }

    [Fact]
    public async Task SweepStaging_LiveStagingFile_IsLeftAloneAsync()
    {
        // A second instance starting while the first is recording. On Linux unlink on an open file
        // succeeds, so the recorder would keep writing into an unlinked inode and lose the whole
        // recording when the commit tried to move a path that no longer existed.
        var live = Path.Combine(_environment.Paths.TempDirectory, "in-progress.part");
        await File.WriteAllTextAsync(live, "a recording that is still being made", CancellationToken.None);

        Assert.Equal(0, _store.SweepStaging());
        Assert.True(File.Exists(live));
    }

    [Fact]
    public async Task SweepStaging_FileThatIsNotStaging_IsLeftAloneAsync()
    {
        var stranger = Path.Combine(_environment.Paths.TempDirectory, "someones-notes.txt");
        await File.WriteAllTextAsync(stranger, "not ours", CancellationToken.None);
        Age(stranger);

        Assert.Equal(0, _store.SweepStaging());
        Assert.True(File.Exists(stranger));
    }

    /// <summary>Backdates a file past the sweep's grace period, without waiting an hour.</summary>
    private static void Age(string path) => File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddHours(-2));

    [Fact]
    public async Task ListFileNames_ReturnsEveryFileInTheFolderAsync()
    {
        var first = NewFileName();
        var second = NewFileName();

        await _store.WriteAsync(first, Encoding.ASCII.GetBytes("a"), CancellationToken.None);
        await _store.WriteAsync(second, Encoding.ASCII.GetBytes("b"), CancellationToken.None);

        var listed = _store.ListFileNames();

        Assert.Equal(2, listed.Count);
        Assert.Contains(first, listed);
        Assert.Contains(second, listed);
    }

    [Fact]
    public void CreateStagingPath_IsAPartFileInTemp()
    {
        var staging = _store.CreateStagingPath();

        Assert.EndsWith(".part", staging, StringComparison.Ordinal);
        Assert.Equal(_environment.Paths.TempDirectory, Path.GetDirectoryName(staging));
        Assert.True(Directory.Exists(_environment.Paths.TempDirectory));
    }

    [Fact]
    public async Task CommitStagedFileAsync_MovesTheFileIntoPlaceAsync()
    {
        var staging = _store.CreateStagingPath();
        var content = Encoding.ASCII.GetBytes("a finished recording");
        await File.WriteAllBytesAsync(staging, content, CancellationToken.None);
        var fileName = FileNameSanitizer.CreateStoredName(Guid.NewGuid(), AppConstants.MP4_EXTENSION);

        var length = await _store.CommitStagedFileAsync(staging, fileName, CancellationToken.None);

        Assert.Equal(content.Length, length);
        Assert.False(File.Exists(staging));
        Assert.Equal(content, await File.ReadAllBytesAsync(_store.GetFullPath(fileName), CancellationToken.None));
    }

    [Fact]
    public async Task CommitStagedFileAsync_InvalidName_ThrowsAsync()
    {
        var staging = _store.CreateStagingPath();
        await File.WriteAllBytesAsync(staging, [1], CancellationToken.None);

        await Assert.ThrowsAsync<ArgumentException>(() => _store.CommitStagedFileAsync(staging, "../evil.mp4", CancellationToken.None));
        Assert.True(File.Exists(staging));
    }

    private static string NewFileName() =>
        FileNameSanitizer.CreateStoredName(Guid.NewGuid(), AppConstants.PNG_EXTENSION);
}
