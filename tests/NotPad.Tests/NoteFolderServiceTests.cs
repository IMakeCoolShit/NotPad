using NotPad.Core;
using NotPad.Core.Data;
using NotPad.Core.Models;
using NotPad.Core.Services;
using Xunit;

namespace NotPad.Tests;

/// <summary>Folder name validation, the change event and what the folder service logs.</summary>
/// <remarks>Folder names are the user's own words: the log must carry ids and counts, never a name.</remarks>
public sealed class NoteFolderServiceTests : IAsyncLifetime
{
    private const string SECRET_NAME = "Medical letters";

    private readonly TestEnvironment _environment = new();
    private readonly RecordingLog _log = new();
    private readonly NoteRepository _notes;
    private readonly NoteFolderService _service;

    public NoteFolderServiceTests()
    {
        _notes = new NoteRepository(_environment.ConnectionFactory);
        _service = new NoteFolderService(new NoteFolderRepository(_environment.ConnectionFactory), _notes, TimeProvider.System, _log);
    }

    public Task InitializeAsync() => _environment.MigrateAsync(CancellationToken.None);

    public Task DisposeAsync()
    {
        _environment.Dispose();
        return Task.CompletedTask;
    }

    public static TheoryData<string, string> InvalidNames => new()
    {
        { "", "Enter a folder name." },
        { "  ", "Enter a folder name." },
        { new string('a', AppConstants.MAX_FOLDER_NAME_LENGTH + 1), "Folder names can be at most 100 characters." },
        { "a\u0001b", "Folder names cannot contain control characters." },
        { ".", "That name is reserved." },
        { "..", "That name is reserved." }
    };

    [Theory]
    [MemberData(nameof(InvalidNames))]
    public async Task CreateAsync_TrimsAndValidatesNameAsync(string name, string problem)
    {
        var result = await _service.CreateAsync(name, CancellationToken.None);

        Assert.Equal(FolderWriteOutcome.Invalid, result.Outcome);
        Assert.Equal(problem, result.Problem);
        Assert.Empty(await _service.ListAsync(CancellationToken.None));
    }

    [Fact]
    public async Task CreateAsync_TrimsTheNameAndReportsATakenOneAsync()
    {
        var created = await _service.CreateAsync("  Work  ", CancellationToken.None);
        var taken = await _service.CreateAsync("work", CancellationToken.None);

        Assert.Equal(FolderWriteOutcome.Applied, created.Outcome);
        Assert.Equal("Work", created.Folder?.Name);
        Assert.Equal(FolderWriteOutcome.NameTaken, taken.Outcome);
        Assert.Equal("A folder with that name already exists.", taken.Problem);
    }

    [Fact]
    public async Task MoveNoteAsync_ToMissingFolder_ReturnsFalseAsync()
    {
        var note = await InsertNoteAsync();

        Assert.False(await _service.MoveNoteAsync(note.Id, Guid.NewGuid(), CancellationToken.None));
        Assert.Null((await _notes.GetAsync(note.Id, CancellationToken.None))?.FolderId);
    }

    [Fact]
    public async Task FoldersChanged_RaisedAfterCreateRenameDeleteMoveAsync()
    {
        var raised = 0;
        _service.FoldersChanged += (_, _) => Interlocked.Increment(ref raised);
        var note = await InsertNoteAsync();

        var folder = (await _service.CreateAsync("Work", CancellationToken.None)).Folder!;
        Assert.Equal(1, raised);
        await _service.RenameAsync(folder.Id, "Projects", CancellationToken.None);
        Assert.Equal(2, raised);
        Assert.True(await _service.MoveNoteAsync(note.Id, folder.Id, CancellationToken.None));
        Assert.Equal(3, raised);
        await _service.DeleteAsync(folder.Id, CancellationToken.None);
        Assert.Equal(4, raised);

        await _service.CreateAsync("", CancellationToken.None);
        await _service.MoveNoteAsync(note.Id, Guid.NewGuid(), CancellationToken.None);
        Assert.Equal(4, raised);
    }

    [Fact]
    public async Task DeleteAsync_LogsCountNotNameAsync()
    {
        var folder = (await _service.CreateAsync(SECRET_NAME, CancellationToken.None)).Folder!;
        var note = await InsertNoteAsync();
        await _service.MoveNoteAsync(note.Id, folder.Id, CancellationToken.None);
        await _service.RenameAsync(folder.Id, SECRET_NAME + " 2", CancellationToken.None);

        Assert.Equal(1, await _service.DeleteAsync(folder.Id, CancellationToken.None));

        Assert.Contains(_log.Lines, line => line.Contains($"FolderId={folder.Id} NotesUnfiled=1", StringComparison.Ordinal));
        Assert.DoesNotContain(_log.Lines, line => line.Contains(SECRET_NAME, StringComparison.OrdinalIgnoreCase));
    }

    private async Task<Note> InsertNoteAsync()
    {
        Note note = new() { Title = "n", Content = string.Empty, CreatedUtc = DateTime.UtcNow, UpdatedUtc = DateTime.UtcNow };
        await _notes.InsertAsync(note, CancellationToken.None);
        return note;
    }

    private sealed class RecordingLog : ILogSink
    {
        private readonly Lock _gate = new();
        private readonly List<string> _lines = [];

        public IReadOnlyList<string> Lines
        {
            get
            {
                lock (_gate)
                {
                    return [.. _lines];
                }
            }
        }

        public void Info(string message) => Add(message);

        public void Warn(string message) => Add(message);

        public void Error(string message, Exception? exception = null) => Add(message);

        private void Add(string message)
        {
            lock (_gate)
            {
                _lines.Add(message);
            }
        }
    }
}