using System.Text;
using Avalonia.Platform.Storage;
using NotPad.Core;
using NotPad.Core.Data;
using NotPad.Core.LargeFiles;
using NotPad.Core.Models;
using NotPad.Core.Notes;
using NotPad.Core.Services;
using NotPad.Services;
using NotPad.ViewModels;
using Xunit;

namespace NotPad.Tests;

/// <summary>The per-note Todos panel over a real tab: groups by line function, live rescans, state changes through the buffer, selecting a line.</summary>
/// <remarks>Tabs own <c>DispatcherTimer</c>s, so every test runs on the headless UI thread.</remarks>
public sealed class TodoPanelViewModelTests : IAsyncLifetime
{
    private readonly TestEnvironment _environment = new();
    private readonly NoteRepository _rows;
    private readonly NoteService _notes;
    private readonly LanguageCatalog _languages = new();
    private readonly ThrowingDialogs _dialogs = new();
    private readonly List<string> _status = [];
    private readonly List<(long Line, int Column, int Length)> _selected = [];
    private readonly TodoPanelViewModel _panel;

    public TodoPanelViewModelTests()
    {
        _rows = new NoteRepository(_environment.ConnectionFactory);
        _notes = TestNotes.CreateService(_environment);
        _panel = new TodoPanelViewModel(
            (line, column, length) => _selected.Add((line, column, length)), _status.Add, _dialogs, _environment.Log);
    }

    public Task InitializeAsync() => _environment.MigrateAsync(CancellationToken.None);

    public Task DisposeAsync()
    {
        _panel.Dispose();
        _environment.Dispose();
        return Task.CompletedTask;
    }

    [Fact]
    public void ShowTab_Null_ShowsOpenANoteText()
    {
        _panel.IsActive = true;

        _panel.ShowTab(null);

        Assert.Empty(_panel.AllItems);
        Assert.Equal(TodoPanelViewModel.NO_NOTE_TEXT, _panel.EmptyText);
        Assert.True(_panel.HasEmptyText);
        Assert.False(_panel.HasOpen);
    }

    [Fact]
    public Task ShowTab_NoteWithFunctions_GroupsByStateInLineOrderAsync() => RunOnUiAsync(async () =>
    {
        using var tab = await OpenTabAsync(
            "Plan\none\ndone\ntext\n  two  \nreview\nworking",
            (1, LineFunction.ToDo), (2, LineFunction.Done), (4, LineFunction.ToDo), (5, LineFunction.InReview), (6, LineFunction.InProgress));
        _panel.IsActive = true;

        _panel.ShowTab(tab);

        Assert.Equal(
            [LineFunction.ToDo, LineFunction.InProgress, LineFunction.InReview, LineFunction.Done],
            _panel.Groups.Select(group => group.State));
        Assert.Equal(["TO DO", "IN PROGRESS", "IN FOR REVIEW", "DONE"], _panel.Groups.Select(group => group.Title));
        Assert.Equal(["one", "two"], _panel.Groups[0].Items.Select(item => item.Text));
        Assert.Equal([1, 4], _panel.Groups[0].Items.Select(item => item.LineIndex));
        Assert.Equal("  two  ", _panel.Groups[0].Items[1].Line);
        Assert.Equal("working", Assert.Single(_panel.Groups[1].Items).Text);
        Assert.Equal("review", Assert.Single(_panel.Groups[2].Items).Text);
        var done = Assert.Single(_panel.Groups[3].Items);
        Assert.True(done.IsDone);
        Assert.Equal("Done", done.StateName);
        Assert.All(_panel.Groups, group => Assert.True(group.HasItems));
        Assert.Equal(4, _panel.OpenCount);
        Assert.False(_panel.HasEmptyText);
    });

    [Fact]
    public Task ShowTab_CommentAndNone_AreNotListedAsync() => RunOnUiAsync(async () =>
    {
        using var tab = await OpenTabAsync("Plan\n- [ ] typed\nremark\ntask", (2, LineFunction.Comment), (3, LineFunction.ToDo));
        _panel.IsActive = true;

        _panel.ShowTab(tab);

        Assert.Equal("task", Assert.Single(_panel.AllItems).Text);
        Assert.False(_panel.Groups[3].HasItems);
    });

    [Fact]
    public Task ShowTab_NoteWithoutTodos_ShowsNoTodosTextAsync() => RunOnUiAsync(async () =>
    {
        using var tab = await OpenTabAsync("Plan\n- [ ] typed text is not a todo");
        _panel.IsActive = true;

        _panel.ShowTab(tab);

        Assert.Empty(_panel.AllItems);
        Assert.Equal(TodoPanelViewModel.NO_TODOS_TEXT, _panel.EmptyText);
    });

    [Fact]
    public Task ShowTab_HugeFile_ShowsHugeFileTextAsync() => RunOnUiAsync(async () =>
    {
        var path = _environment.CreateScratchFile("huge.txt", new UTF8Encoding(false).GetBytes("- [ ] in a huge file\n"));
        using LargeFileViewModel huge = new(path, _environment.Log);
        await huge.InitializeAsync();
        Note note = new() { Title = "huge", Content = string.Empty, LinkedFilePath = path };
        using var tab = NoteTabViewModel.CreateHugeFile(note, huge, _notes, _rows, _languages, _dialogs, _environment.Log);
        _panel.IsActive = true;

        _panel.ShowTab(tab);

        Assert.Empty(_panel.AllItems);
        Assert.Equal(TodoPanelViewModel.HUGE_FILE_TEXT, _panel.EmptyText);
        Assert.False(_panel.CanAddTodo);
    });

    [Fact]
    public Task ShowTab_FileBackedTab_ShowsHugeFileTextAsync() => RunOnUiAsync(() =>
    {
        var path = _environment.CreateScratchFile("big.log", []);
        using (var stream = File.OpenWrite(path))
        {
            stream.SetLength(AppConstants.LARGE_TEXT_FILE_BYTES + 1);
        }

        Note note = new() { Title = "big.log", Content = string.Empty, LinkedFilePath = path };
        using var tab = new NoteTabViewModel(note, _notes, _rows, _languages, _dialogs, _environment.Log);
        Assert.True(tab.IsFileBacked);
        _panel.IsActive = true;

        _panel.ShowTab(tab);

        Assert.Empty(_panel.AllItems);
        Assert.Equal(TodoPanelViewModel.HUGE_FILE_TEXT, _panel.EmptyText);
        Assert.False(_panel.CanAddTodo);
        return Task.CompletedTask;
    });

    [Fact]
    public Task ContentChanged_WhileActive_RescansAfterDebounceAsync() => RunOnUiAsync(async () =>
    {
        using var tab = await OpenTabAsync("Plan\none\ntwo", (1, LineFunction.ToDo));
        _panel.IsActive = true;
        _panel.ShowTab(tab);

        Document(tab).SetFunctions(2, [LineFunction.ToDo]);

        Assert.Single(_panel.AllItems);
        await HeadlessShell.SettleUntilAsync(() => _panel.AllItems.Count == 2);
        Assert.Equal("two", _panel.Groups[0].Items[1].Text);
        Assert.Equal(2, _panel.OpenCount);
    });

    [Fact]
    public Task ContentChanged_WhileInactive_DoesNotRescanAsync() => RunOnUiAsync(async () =>
    {
        using var tab = await OpenTabAsync("Plan\none\ntwo", (1, LineFunction.ToDo));
        _panel.ShowTab(tab);

        Document(tab).SetFunctions(2, [LineFunction.ToDo]);
        await HeadlessShell.PumpAsync(600);

        Assert.Empty(_panel.AllItems);
    });

    [Fact]
    public Task IsActive_True_RescansImmediatelyAsync() => RunOnUiAsync(async () =>
    {
        using var tab = await OpenTabAsync("Plan\none", (1, LineFunction.ToDo));
        _panel.ShowTab(tab);
        Assert.Empty(_panel.AllItems);

        _panel.IsActive = true;

        Assert.Equal("one", Assert.Single(_panel.AllItems).Text);
    });

    [Fact]
    public Task ShowTab_OtherTab_StopsListeningToTheOldTabAsync() => RunOnUiAsync(async () =>
    {
        using var first = await OpenTabAsync("First\na\nmore", (1, LineFunction.ToDo));
        using var second = await OpenTabAsync("Second\nb", (1, LineFunction.ToDo));
        _panel.IsActive = true;
        _panel.ShowTab(first);

        _panel.ShowTab(second);
        Document(first).SetFunctions(2, [LineFunction.ToDo]);
        await HeadlessShell.PumpAsync(600);

        Assert.Equal("b", Assert.Single(_panel.AllItems).Text);
    });

    [Fact]
    public Task SetState_ToDone_MovesTheRowToDoneAsync() => RunOnUiAsync(async () =>
    {
        using var tab = await OpenTabAsync("Plan\nship it", (1, LineFunction.ToDo));
        _panel.IsActive = true;
        _panel.ShowTab(tab);

        _panel.Groups[0].Items[0].SetStateCommand.Execute(LineFunction.Done);

        Assert.Equal("Plan\nship it", tab.GetContentForSave());
        Assert.Equal(LineFunction.Done, tab.GetLineFunction(1));
        Assert.False(_panel.Groups[0].HasItems);
        Assert.True(Assert.Single(_panel.Groups[3].Items).IsDone);
        Assert.Equal(0, _panel.OpenCount);
        Assert.Empty(_status);
    });

    [Fact]
    public Task ToggleDone_TicksThenUnticks_AndShowsTheLineAsync() => RunOnUiAsync(async () =>
    {
        using var tab = await OpenTabAsync("Plan\nintro\nship it", (2, LineFunction.InProgress));
        _panel.IsActive = true;
        _panel.ShowTab(tab);
        Assert.Equal("Line 3", _panel.Groups[1].Items[0].LineLabel);

        _panel.Groups[1].Items[0].ToggleDoneCommand.Execute(null);
        Assert.Equal(LineFunction.Done, tab.GetLineFunction(2));

        var done = Assert.Single(_panel.Groups[3].Items);
        Assert.Equal("Line 3", done.LineLabel);
        done.ToggleDoneCommand.Execute(null);
        Assert.Equal(LineFunction.ToDo, tab.GetLineFunction(2));
        Assert.Equal("Plan\nintro\nship it", tab.GetContentForSave());
    });

    [Fact]
    public Task SetState_None_RemovesTheRowAsync() => RunOnUiAsync(async () =>
    {
        using var tab = await OpenTabAsync("Plan\nship it", (1, LineFunction.InReview));
        _panel.IsActive = true;
        _panel.ShowTab(tab);

        _panel.Groups[2].Items[0].SetStateCommand.Execute(LineFunction.None);

        Assert.Equal(LineFunction.None, tab.GetLineFunction(1));
        Assert.Empty(_panel.AllItems);
        Assert.Equal(TodoPanelViewModel.NO_TODOS_TEXT, _panel.EmptyText);
    });

    [Fact]
    public Task SetState_StaleItem_ShowsStaleMessageAndRescansAsync() => RunOnUiAsync(async () =>
    {
        using var tab = await OpenTabAsync("Plan\nship it", (1, LineFunction.ToDo));
        _panel.IsActive = true;
        _panel.ShowTab(tab);
        var item = _panel.AllItems[0];
        tab.EditorDocument.InsertText(1, "ship it".Length, " today");

        item.SetStateCommand.Execute(LineFunction.Done);

        Assert.Equal("Plan\nship it today", tab.GetContentForSave());
        Assert.Equal(LineFunction.ToDo, tab.GetLineFunction(1));
        Assert.Equal([TodoPanelViewModel.STALE_MESSAGE], _status);
        Assert.Equal("ship it today", Assert.Single(_panel.AllItems).Text);
    });

    [Fact]
    public Task Select_Item_CallsSelectInEditorWithLineRangeAsync() => RunOnUiAsync(async () =>
    {
        using var tab = await OpenTabAsync("Plan\n\nship it", (2, LineFunction.ToDo));
        _panel.IsActive = true;
        _panel.ShowTab(tab);

        _panel.AllItems[0].SelectCommand.Execute(null);

        Assert.Equal([(2L, 0, "ship it".Length)], _selected);
    });

    [Fact]
    public void ScanTodos_StopsAtMaxTodosPerNote()
    {
        var count = AppConstants.MAX_TODOS_PER_NOTE + 5;
        string[] lines = [.. Enumerable.Range(0, count).Select(i => $"item {i}")];
        LineFunction[] functions = [.. Enumerable.Repeat(LineFunction.ToDo, count)];
        InMemoryDocument document = new(string.Join('\n', lines), LineFunctionCodec.Encode(lines, functions));

        var todos = TodoPanelViewModel.ScanTodos(document);

        Assert.Equal(AppConstants.MAX_TODOS_PER_NOTE, todos.Count);
        Assert.Equal(AppConstants.MAX_TODOS_PER_NOTE - 1, todos[^1].LineIndex);
    }

    [Fact]
    public void ScanTodos_NoFunctions_IsEmpty() =>
        Assert.Empty(TodoPanelViewModel.ScanTodos(new InMemoryDocument("- [ ] typed\n- [x] typed")));

    [Fact]
    public Task Rescan_UnchangedLines_KeepsTheSameItemInstancesAsync() => RunOnUiAsync(async () =>
    {
        using var tab = await OpenTabAsync("Plan\none\nnotes", (1, LineFunction.ToDo));
        _panel.IsActive = true;
        _panel.ShowTab(tab);
        var before = _panel.AllItems[0];

        tab.EditorDocument.InsertText(2, "notes".Length, " and more");
        _panel.Rescan();

        Assert.Same(before, Assert.Single(_panel.AllItems));
    });

    [Fact]
    public Task AddTodo_AppendsPlainTextLineWithToDoAsync() => RunOnUiAsync(async () =>
    {
        using var tab = await OpenTabAsync("Plan\none", (1, LineFunction.ToDo));
        _panel.IsActive = true;
        _panel.ShowTab(tab);

        _panel.NewTodoText = "  two  ";
        _panel.AddTodoCommand.Execute(null);

        Assert.Equal("two", tab.EditorDocument.GetLine(2));
        Assert.Equal(LineFunction.ToDo, tab.GetLineFunction(2));
        Assert.Equal(string.Empty, _panel.NewTodoText);
        Assert.Equal(["one", "two"], _panel.Groups[0].Items.Select(item => item.Text));
        Assert.Empty(_status);
    });

    [Fact]
    public Task AddTodo_TypedCheckboxText_IsKeptAsTextAsync() => RunOnUiAsync(async () =>
    {
        using var tab = await OpenTabAsync("Plan");
        _panel.ShowTab(tab);

        _panel.NewTodoText = "- [x] shipped";
        _panel.AddTodoCommand.Execute(null);

        Assert.Equal("- [x] shipped", tab.EditorDocument.GetLine(1));
        Assert.Equal(LineFunction.ToDo, tab.GetLineFunction(1));
    });

    [Fact]
    public Task AddTodo_Blank_DoesNothingAsync() => RunOnUiAsync(async () =>
    {
        using var tab = await OpenTabAsync("Plan");
        _panel.ShowTab(tab);

        _panel.NewTodoText = "   ";
        _panel.AddTodoCommand.Execute(null);

        Assert.Equal(1, tab.EditorDocument.LineCount);
        Assert.False(tab.EditorDocument.CanUndo);
        Assert.Equal("   ", _panel.NewTodoText);
    });

    [Fact]
    public Task AddTodo_IsOneUndoStepAsync() => RunOnUiAsync(async () =>
    {
        using var tab = await OpenTabAsync("Plan");
        _panel.ShowTab(tab);

        _panel.NewTodoText = "first line\nsecond line";
        _panel.AddTodoCommand.Execute(null);
        Assert.Equal("first line", tab.EditorDocument.GetLine(1));
        Assert.Equal(LineFunction.ToDo, tab.GetLineFunction(1));

        tab.EditorDocument.Undo();

        Assert.Equal(1, tab.EditorDocument.LineCount);
        Assert.Equal("Plan", tab.EditorDocument.GetLine(0));
        Assert.Equal(LineFunction.None, tab.GetLineFunction(0));
        Assert.False(tab.EditorDocument.CanUndo);
    });

    [Fact]
    public Task CanAddTodo_FalseForNoTabAndHugeFileAsync() => RunOnUiAsync(async () =>
    {
        _panel.ShowTab(null);
        Assert.False(_panel.CanAddTodo);

        using var tab = await OpenTabAsync("Plan");
        _panel.ShowTab(tab);
        Assert.True(_panel.CanAddTodo);

        var path = _environment.CreateScratchFile("huge-add.txt", new UTF8Encoding(false).GetBytes("text\n"));
        using LargeFileViewModel huge = new(path, _environment.Log);
        await huge.InitializeAsync();
        Note note = new() { Title = "huge", Content = string.Empty, LinkedFilePath = path };
        using var hugeTab = NoteTabViewModel.CreateHugeFile(note, huge, _notes, _rows, _languages, _dialogs, _environment.Log);
        _panel.ShowTab(hugeTab);
        Assert.False(_panel.CanAddTodo);
    });

    [Fact]
    public Task AddTodo_ClosingTab_IsRefusedWithItsOwnMessageAsync() => RunOnUiAsync(async () =>
    {
        using var tab = await OpenTabAsync("Plan");
        _panel.ShowTab(tab);
        tab.IsClosing = true;
        _panel.Rescan();
        Assert.False(_panel.CanAddTodo);

        _panel.NewTodoText = "late";
        _panel.AddTodoCommand.Execute(null);

        Assert.Equal(1, tab.EditorDocument.LineCount);
        Assert.Equal([TodoPanelViewModel.ADD_REFUSED_MESSAGE], _status);
        Assert.Equal("late", _panel.NewTodoText);
    });

    [Fact]
    public Task Rescan_LineAddedAbove_KeepsRowsAndMovesTheirLinesAsync() => RunOnUiAsync(async () =>
    {
        using var tab = await OpenTabAsync("Plan\none\ntwo\nthree", (1, LineFunction.ToDo), (2, LineFunction.ToDo), (3, LineFunction.ToDo));
        _panel.IsActive = true;
        _panel.ShowTab(tab);
        var before = _panel.AllItems.ToList();

        tab.EditorDocument.InsertText(0, 0, "intro\n");
        _panel.Rescan();

        Assert.Equal(before, _panel.AllItems);
        Assert.Equal([2, 3, 4], _panel.AllItems.Select(item => item.LineIndex));
    });

    [Fact]
    public Task OpenCount_CountsOpenStatesOnlyAsync() => RunOnUiAsync(async () =>
    {
        using var tab = await OpenTabAsync(
            "a\nb\nc\nd\ne",
            (0, LineFunction.ToDo), (1, LineFunction.InProgress), (2, LineFunction.InReview), (3, LineFunction.Done), (4, LineFunction.Comment));
        _panel.IsActive = true;

        _panel.ShowTab(tab);

        Assert.Equal(3, _panel.OpenCount);
        Assert.Equal(4, _panel.AllItems.Count);
    });

    [Fact]
    public Task EmptyLine_ShowsPlaceholderTextAsync() => RunOnUiAsync(async () =>
    {
        using var tab = await OpenTabAsync("Plan\n   \nafter", (1, LineFunction.ToDo));
        _panel.IsActive = true;

        _panel.ShowTab(tab);

        var item = Assert.Single(_panel.AllItems);
        Assert.Equal(TodoPanelViewModel.EMPTY_LINE_TEXT, item.Text);
        Assert.Equal("   ", item.Line);
    });

    /// <summary>A tab over a new note whose lines carry <paramref name="functions"/>, loaded as a stored note is (no undo step).</summary>
    private async Task<NoteTabViewModel> OpenTabAsync(string content, params (int Line, LineFunction Function)[] functions)
    {
        var note = await _notes.CreateWithContentAsync("Plan", content, openTab: false, CancellationToken.None);
        var stored = await _rows.GetAsync(note.Id, CancellationToken.None);
        Assert.NotNull(stored);
        if (functions.Length > 0)
        {
            var lines = LineFunctionCodec.SplitLines(content);
            var all = new LineFunction[lines.Length];
            foreach (var (line, function) in functions)
            {
                all[line] = function;
            }

            stored.LineFunctions = LineFunctionCodec.Encode(lines, all);
        }

        return new NoteTabViewModel(stored, _notes, _rows, _languages, _dialogs, _environment.Log);
    }

    private static InMemoryDocument Document(NoteTabViewModel tab) => Assert.IsType<InMemoryDocument>(tab.EditorDocument);

    private static Task RunOnUiAsync(Func<Task> body) =>
        TestHeadless.Session.Value.Dispatch(
            async () =>
            {
                await body();
                return true;
            },
            CancellationToken.None);

    private sealed class ThrowingDialogs : IDialogService
    {
        public IDialogService OwnedBy(object viewModel) => this;

        public Task<bool> ConfirmAsync(string title, string message, string confirmText = DialogButtons.OK, string cancelText = DialogButtons.CANCEL, bool destructive = false) =>
            Task.FromResult(false);

        // Throws so a guarded failure fails the test instead of passing silently.
        public Task ShowErrorAsync(string title, string message, string? details = null) =>
            throw new InvalidOperationException($"{message}\n{details}");

        public Task<string?> PromptTextAsync(string title, string message, string initialValue) => Task.FromResult<string?>(null);

        public Task<SaveChangesResult> AskSaveChangesAsync(string displayName) => Task.FromResult(SaveChangesResult.Cancel);

        public Task<string?> OpenFolderAsync(string title) => Task.FromResult<string?>(null);

        public Task<IReadOnlyList<string>> OpenFilesAsync(string title, bool allowMultiple, IReadOnlyList<FilePickerFileType> filters) =>
            Task.FromResult<IReadOnlyList<string>>([]);

        public Task<string?> SaveFileAsync(string title, string suggestedFileName, string defaultExtension, IReadOnlyList<FilePickerFileType> filters) =>
            Task.FromResult<string?>(null);
    }
}
