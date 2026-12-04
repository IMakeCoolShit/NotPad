using NotPad.Core;
using NotPad.Core.Data;
using NotPad.Core.Notes;
using NotPad.Core.Services;
using NotPad.Services;
using NotPad.ViewModels;
using Xunit;

namespace NotPad.Tests;

/// <summary>Today's note from the daily template, and new notes from any template.</summary>
public sealed class DailyNoteCoordinatorTests : IAsyncLifetime
{
    private static readonly DateTimeOffset _today = new(2026, 11, 1, 9, 30, 0, TimeSpan.Zero);

    private readonly TestEnvironment _environment = new();
    private readonly NoteRepository _rows;
    private readonly NoteService _notes;
    private readonly FakeShell _shell = new();
    private readonly FakeClipboard _clipboard = new();
    private readonly List<string> _status = [];
    private readonly DailyNoteCoordinator _daily;

    public DailyNoteCoordinatorTests()
    {
        _rows = new NoteRepository(_environment.ConnectionFactory);
        _notes = TestNotes.CreateService(_environment);
        _daily = new DailyNoteCoordinator(_notes, _rows, _shell, _clipboard, new FixedClock(_today), _status.Add, _environment.Log);
    }

    public Task InitializeAsync() => _environment.MigrateAsync(CancellationToken.None);

    public Task DisposeAsync()
    {
        _daily.Dispose();
        _environment.Dispose();
        return Task.CompletedTask;
    }

    [Fact]
    public async Task OpenToday_FirstCall_CreatesTodayFromTheDefaultTemplateAndOpensItAsync()
    {
        var id = await _daily.OpenTodayAsync(CancellationToken.None);

        var note = await _rows.GetAsync(id, CancellationToken.None);
        Assert.NotNull(note);
        Assert.Equal("2026-11-01", note.Title);
        Assert.StartsWith("# 2026-11-01 (Sunday)", note.Content, StringComparison.Ordinal);
        Assert.Contains("## Todo", note.Content, StringComparison.Ordinal);
        Assert.DoesNotContain("- [ ]", note.Content, StringComparison.Ordinal);
        Assert.Equal([id], _shell.Opened);

        var template = await _notes.FindByTitleAsync(AppConstants.TEMPLATE_TITLE_PREFIX + AppConstants.DAILY_TEMPLATE_NAME, CancellationToken.None);
        Assert.NotNull(template);
        Assert.Contains("{{date}}", template.Content, StringComparison.Ordinal);
        Assert.Equal(0, _clipboard.Reads);
    }

    [Fact]
    public async Task OpenToday_RereadsTheMachinesTimeZoneAsync()
    {
        // .NET hands back the same cached zone until the cache is dropped; a new instance means a time-zone change is seen.
        var cachedZone = TimeZoneInfo.Local;

        await _daily.OpenTodayAsync(CancellationToken.None);

        Assert.NotSame(cachedZone, TimeZoneInfo.Local);
    }

    [Fact]
    public async Task OpenToday_SecondCall_OpensTheSameNoteAsync()
    {
        var first = await _daily.OpenTodayAsync(CancellationToken.None);
        var second = await _daily.OpenTodayAsync(CancellationToken.None);

        Assert.Equal(first, second);
        Assert.Equal([first, first], _shell.Opened);
    }

    [Fact]
    public async Task OpenToday_DoublePress_MakesOneNoteAsync()
    {
        var ids = await Task.WhenAll(_daily.OpenTodayAsync(CancellationToken.None), _daily.OpenTodayAsync(CancellationToken.None));

        Assert.Equal(ids[0], ids[1]);
    }

    [Fact]
    public async Task OpenToday_CustomTemplateWithClipboard_TakesTheClipboardTextAsync()
    {
        await _notes.CreateWithContentAsync(
            AppConstants.TEMPLATE_TITLE_PREFIX + AppConstants.DAILY_TEMPLATE_NAME, "Day {{title}}\nPasted: {{ Clipboard }}\n", openTab: false, CancellationToken.None);
        _clipboard.Text = "from the clipboard";

        var id = await _daily.OpenTodayAsync(CancellationToken.None);

        var note = await _rows.GetAsync(id, CancellationToken.None);
        Assert.NotNull(note);
        Assert.Equal("Day 2026-11-01\nPasted: from the clipboard\n", note.Content);
        Assert.Equal(1, _clipboard.Reads);
    }

    [Fact]
    public async Task CreateFromTemplate_GivesAnAutomaticTitleAndOpensItAsync()
    {
        var template = await _notes.CreateWithContentAsync(
            AppConstants.TEMPLATE_TITLE_PREFIX + "Meeting", "Meeting on {{date}}\n- [ ] agenda\n", openTab: false, CancellationToken.None);

        var id = await _daily.CreateFromTemplateAsync(template.Id, CancellationToken.None);

        Assert.NotNull(id);
        var note = await _rows.GetAsync(id.Value, CancellationToken.None);
        Assert.NotNull(note);
        Assert.Equal("Meeting on 2026-11-01", note.Title);
        Assert.Equal([id.Value], _shell.Opened);
    }

    [Fact]
    public async Task OpenToday_TemplateWithFunctions_CarriesThemExceptOnExpandedLinesAsync()
    {
        const string body = "Day {{date}}\ncall bank\nnotes";
        var template = await _notes.CreateWithContentAsync(
            AppConstants.TEMPLATE_TITLE_PREFIX + AppConstants.DAILY_TEMPLATE_NAME,
            body,
            LineFunctionCodec.Encode(LineFunctionCodec.SplitLines(body), [LineFunction.Comment, LineFunction.ToDo, LineFunction.None]),
            openTab: false,
            CancellationToken.None);

        var id = await _daily.OpenTodayAsync(CancellationToken.None);

        var note = await _rows.GetAsync(id, CancellationToken.None);
        Assert.NotNull(note);
        Assert.Equal("Day 2026-11-01\ncall bank\nnotes", note.Content);
        Assert.Equal(
            [LineFunction.None, LineFunction.ToDo, LineFunction.None],
            LineFunctionCodec.Decode(note.LineFunctions, LineFunctionCodec.SplitLines(note.Content), out var exact));
        Assert.True(exact);
        Assert.NotEqual(template.Id, id);
    }

    [Fact]
    public async Task CreateFromTemplate_CarriesTheTemplatesFunctionsAsync()
    {
        const string body = "Meeting on {{date}}\nagenda\n";
        var template = await _notes.CreateWithContentAsync(
            AppConstants.TEMPLATE_TITLE_PREFIX + "Meeting",
            body,
            LineFunctionCodec.Encode(LineFunctionCodec.SplitLines(body), [LineFunction.None, LineFunction.ToDo, LineFunction.None]),
            openTab: false,
            CancellationToken.None);

        var id = await _daily.CreateFromTemplateAsync(template.Id, CancellationToken.None);

        var note = await _rows.GetAsync(id!.Value, CancellationToken.None);
        Assert.NotNull(note);
        Assert.Equal(
            [LineFunction.None, LineFunction.ToDo, LineFunction.None],
            LineFunctionCodec.Decode(note.LineFunctions, LineFunctionCodec.SplitLines(note.Content), out _));
    }

    [Fact]
    public async Task CreateFromTemplate_TemplateGone_SaysSoAndCreatesNothingAsync()
    {
        var id = await _daily.CreateFromTemplateAsync(Guid.NewGuid(), CancellationToken.None);

        Assert.Null(id);
        Assert.Single(_status);
        Assert.Empty(_shell.Opened);
    }

    [Fact]
    public async Task CreateTemplate_MakesATemplateNoteAndExplainsTheNameAsync()
    {
        var id = await _daily.CreateTemplateAsync(CancellationToken.None);

        var templates = await _notes.ListTemplatesAsync(CancellationToken.None);
        Assert.Contains(templates, template => template.Id == id);
        Assert.Single(_status);
    }

    [Theory]
    [InlineData("Template: Daily", "Daily")]
    [InlineData("template:  Meeting ", "Meeting")]
    [InlineData("Not a template", "Not a template")]
    public void TemplateNameOf_StripsThePrefix(string title, string expected) =>
        Assert.Equal(expected, DailyNoteCoordinator.TemplateNameOf(title));

    /// <summary>A clock fixed at one instant, in UTC, so the local date is the date written above.</summary>
    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;

        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
    }

    private sealed class FakeShell : INoteListCommands
    {
        public List<Guid> Opened { get; } = [];

        public Task OpenNoteAsync(Guid noteId)
        {
            Opened.Add(noteId);
            return Task.CompletedTask;
        }

        public Task RenameNoteAsync(Guid noteId) => Task.CompletedTask;

        public Task DeleteNoteAsync(Guid noteId) => Task.CompletedTask;
    }

    private sealed class FakeClipboard : IClipboardService
    {
        public string? Text { get; set; }

        public int Reads { get; private set; }

        public bool IsAvailable => true;

        public Task<string?> TryGetTextAsync()
        {
            Reads++;
            return Task.FromResult(Text);
        }

        public Task<byte[]?> TryGetImagePngAsync() => Task.FromResult<byte[]?>(null);

        public Task<IReadOnlyList<string>> TryGetFilePathsAsync() => Task.FromResult<IReadOnlyList<string>>([]);

        public Task SetTextAsync(string text) => Task.CompletedTask;

        public Task<bool> SetImageAsync(ReadOnlyMemory<byte> png) => Task.FromResult(false);

        public Task<bool> SetFilesAsync(IReadOnlyList<string> paths) => Task.FromResult(false);
    }
}
