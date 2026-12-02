using NotPad.Core.Data;
using NotPad.Core.Models;
using NotPad.Core.Services;
using NotPad.ViewModels;
using Xunit;

namespace NotPad.Tests;

/// <summary>The quick notes panel over the real store: cap, refresh, edit, copy, pin, reorder, filter, delete with undo, send and move.</summary>
public sealed class QuickNotesPanelViewModelTests : IAsyncLifetime
{
    private readonly TestEnvironment _environment = new();
    private readonly NoteRepository _notes;
    private readonly QuickNoteRepository _rows;
    private readonly NoteService _service;
    private readonly ScriptedDialogs _dialogs = new();
    private readonly List<string> _copied = [];
    private readonly List<string> _status = [];
    private readonly List<(Guid NoteId, string Text)> _appended = [];
    private readonly List<Guid> _opened = [];
    private NoteWriteOutcome _appendOutcome = NoteWriteOutcome.AppendedToStore;

    public QuickNotesPanelViewModelTests()
    {
        _notes = new NoteRepository(_environment.ConnectionFactory);
        _rows = new QuickNoteRepository(_environment.ConnectionFactory);
        _service = TestNotes.CreateService(_environment);
    }

    public Task InitializeAsync() => _environment.MigrateAsync(CancellationToken.None);

    public Task DisposeAsync()
    {
        _environment.Dispose();
        return Task.CompletedTask;
    }

    [Fact]
    public async Task Load_OverTheCap_SaysHowManyAreHiddenAsync()
    {
        var noteId = await NewNoteAsync();
        for (var i = 0; i < 5; i++)
        {
            await InsertAsync(noteId, "jot " + i, minutesAgo: 10 - i);
        }

        var panel = CreatePanel();
        panel.MaxShown = 3;
        await panel.LoadAsync(noteId, CancellationToken.None);

        Assert.Equal(["jot 2", "jot 3", "jot 4"], panel.Items.Select(item => item.Text));
        Assert.Equal(5, panel.TotalCount);
        Assert.Equal("Showing the newest 3 of 5.", panel.CountText);
        Assert.True(panel.HasCountText);
    }

    [Fact]
    public async Task RefreshAges_RaisesCreatedTextAsync()
    {
        var panel = await LoadPanelAsync("jot");
        var item = Assert.Single(panel.Items);
        List<string?> raised = [];
        item.PropertyChanged += (_, e) => raised.Add(e.PropertyName);

        panel.RefreshAges();

        Assert.Contains(nameof(QuickNoteItemViewModel.CreatedText), raised);
    }

    [Fact]
    public async Task Edit_SavesAndMarksEditedAsync()
    {
        var panel = await LoadPanelAsync("tpyo");
        var item = Assert.Single(panel.Items);

        item.BeginEditCommand.Execute(null);
        Assert.Equal("tpyo", item.EditText);
        item.EditText = "  typo fixed \n";
        await item.CommitEditCommand.ExecuteAsync(null);

        Assert.False(item.IsEditing);
        Assert.Equal("  typo fixed", item.Text);
        Assert.True(item.IsEdited);
        Assert.EndsWith("edited", item.CreatedText, StringComparison.Ordinal);
        var stored = Assert.Single(await _rows.ListForNoteAsync(panel.NoteId!.Value, CancellationToken.None));
        Assert.Equal("  typo fixed", stored.Text);
        Assert.NotNull(stored.UpdatedUtc);
        Assert.Empty(_dialogs.Errors);
    }

    [Fact]
    public async Task Edit_ToBlank_IsRefusedAsync()
    {
        var panel = await LoadPanelAsync("keep me");
        var item = Assert.Single(panel.Items);

        item.BeginEditCommand.Execute(null);
        item.EditText = "   ";
        await item.CommitEditCommand.ExecuteAsync(null);

        Assert.True(item.IsEditing);
        Assert.Equal(QuickNotesPanelViewModel.EMPTY_EDIT_MESSAGE, panel.StatusText);
        Assert.Equal("keep me", Assert.Single(await _rows.ListForNoteAsync(panel.NoteId!.Value, CancellationToken.None)).Text);
    }

    [Fact]
    public async Task Edit_ChangedElsewhere_KeepsTheEditAsANewCardAsync()
    {
        var panel = await LoadPanelAsync("original");
        var item = Assert.Single(panel.Items);
        await _rows.UpdateTextAsync(item.Id, "original", "from MCP", DateTime.UtcNow, CancellationToken.None);

        item.BeginEditCommand.Execute(null);
        item.EditText = "mine";
        await item.CommitEditCommand.ExecuteAsync(null);

        Assert.Equal(QuickNotesPanelViewModel.EDIT_KEPT_AS_NEW_MESSAGE, panel.StatusText);
        Assert.False(item.IsEditing);
        Assert.Equal("from MCP", item.Text);
        Assert.Equal(["from MCP", "mine"], Texts(panel));
        Assert.Equal(["from MCP", "mine"], Texts(await ReloadAsync(panel)));
    }

    [Fact]
    public async Task Edit_CardDeletedElsewhere_KeepsTheEditAsync()
    {
        var panel = await LoadPanelAsync("original");
        var item = Assert.Single(panel.Items);
        await _rows.DeleteAsync([item.Id], CancellationToken.None);

        item.BeginEditCommand.Execute(null);
        item.EditText = "rewritten";
        await item.CommitEditCommand.ExecuteAsync(null);

        Assert.Equal(["rewritten"], Texts(await ReloadAsync(panel)));
    }

    [Fact]
    public async Task Load_AnotherNote_SavesACardLeftInEditAsync()
    {
        var panel = await LoadPanelAsync("draft");
        var firstNote = panel.NoteId!.Value;
        var item = Assert.Single(panel.Items);
        item.BeginEditCommand.Execute(null);
        item.EditText = "draft, finished";

        await panel.LoadAsync(await NewNoteAsync(), CancellationToken.None);
        await panel.PendingWrites;

        Assert.Equal("draft, finished", Assert.Single(await _rows.ListForNoteAsync(firstNote, CancellationToken.None)).Text);
    }

    [Fact]
    public async Task FlushPendingEdits_SavesACardLeftInEditAsync()
    {
        var panel = await LoadPanelAsync("draft", "untouched");
        var item = panel.Items[0];
        item.BeginEditCommand.Execute(null);
        item.EditText = "draft, finished";

        await panel.FlushPendingEditsAsync(quiet: true);
        await panel.PendingWrites;

        Assert.False(item.IsEditing);
        Assert.Equal("draft, finished", item.Text);
        Assert.Equal(["draft, finished", "untouched"], Texts(await ReloadAsync(panel)));
    }

    [Fact]
    public async Task TogglePin_TwiceQuickly_EndsUnpinnedAsync()
    {
        var panel = await LoadPanelAsync("a", "b");
        var card = panel.Items[1];

        // Two Ctrl+Shift+P presses inside one write's latency: no await in between.
        var first = panel.TogglePinAsync(card.Id);
        var second = panel.TogglePinAsync(card.Id);
        await Task.WhenAll(first, second);
        await panel.PendingWrites;

        Assert.False(card.IsPinned);
        var reloaded = await ReloadAsync(panel);
        Assert.All(reloaded.Items, item => Assert.False(item.IsPinned));
    }

    [Fact]
    public async Task UndoRedoUndo_Rapid_KeepsTheCardsAsync()
    {
        var panel = await LoadPanelAsync("a", "b");
        var ids = panel.Items.Select(item => item.Id).ToList();
        var removed = await panel.RemoveInsertedAsync(ids, CancellationToken.None);

        // Fire-and-forget, as the editor's undo hooks are: no awaits between the presses.
        panel.RestoreForUndo(removed);
        panel.RemoveForRedo(ids);
        panel.RestoreForUndo(removed);
        await panel.PendingWrites;
        await panel.PendingWrites;

        Assert.Equal(["a", "b"], Texts(await ReloadAsync(panel)));
        Assert.Equal(["a", "b"], Texts(panel));
    }

    [Fact]
    public async Task Redo_AfterTheRestoredCardWasEdited_KeepsItAsync()
    {
        var panel = await LoadPanelAsync("buy milk", "other");
        var ids = panel.Items.Select(item => item.Id).ToList();
        var removed = await panel.RemoveInsertedAsync(ids, CancellationToken.None);
        panel.RestoreForUndo(removed);
        await panel.PendingWrites;

        var milk = panel.Items.Single(item => item.Text == "buy milk");
        milk.BeginEditCommand.Execute(null);
        milk.EditText = "buy milk and eggs";
        await milk.CommitEditCommand.ExecuteAsync(null);

        panel.RemoveForRedo(ids);
        await panel.PendingWrites;

        Assert.Equal(["buy milk and eggs"], Texts(await ReloadAsync(panel)));
        Assert.Equal(["buy milk and eggs"], Texts(panel));
        Assert.Equal(QuickNotesPanelViewModel.REDO_KEPT_MESSAGE, panel.StatusText);
    }

    [Fact]
    public async Task Move_HeldKey_StoresTheOrderOnScreenAsync()
    {
        var panel = await LoadPanelAsync("a", "b", "c", "d", "e");
        var walker = panel.Items[0].Id;

        // A held Alt+Down: each press starts before the previous write finished.
        List<Task> moves = [];
        for (var step = 0; step < 4; step++)
        {
            moves.Add(panel.MoveAsync(walker, 1));
        }

        await Task.WhenAll(moves);
        await panel.PendingWrites;

        Assert.Equal(["b", "c", "d", "e", "a"], Texts(panel));
        Assert.Equal(["b", "c", "d", "e", "a"], Texts(await ReloadAsync(panel)));
    }

    [Fact]
    public async Task Copy_PutsSelectedTextsOnTheClipboardInSelectionOrderAsync()
    {
        var panel = await LoadPanelAsync("first", "second", "third");
        panel.ToggleSelection(panel.Items[2]);
        panel.ToggleSelection(panel.Items[0]);

        await panel.Items[0].CopyCommand.ExecuteAsync(null);
        await panel.Items[1].CopyCommand.ExecuteAsync(null);

        Assert.Equal(["third\n\nfirst", "second"], _copied);
        Assert.Equal([QuickNotesPanelViewModel.COPIED_MESSAGE, QuickNotesPanelViewModel.COPIED_MESSAGE], _status);
    }

    [Fact]
    public void Expand_ShowsTheFullText()
    {
        var text = new string('x', QuickNoteItemViewModel.PREVIEW_MAX_CHARS + 60);
        QuickNoteItemViewModel item = new(new QuickNote { NoteId = Guid.NewGuid(), Text = text, CreatedUtc = DateTime.UtcNow }, CreatePanel());

        Assert.True(item.IsTruncated);
        Assert.NotEqual(text, item.DisplayText);
        Assert.Equal("more", item.ExpandText);

        item.ToggleExpandCommand.Execute(null);

        Assert.Equal(text, item.DisplayText);
        Assert.Equal("less", item.ExpandText);
    }

    [Fact]
    public async Task Pin_MovesToTopAndSurvivesReloadAsync()
    {
        var panel = await LoadPanelAsync("a", "b", "c");

        await panel.Items[2].TogglePinCommand.ExecuteAsync(null);
        await panel.Items.Single(item => item.Text == "b").TogglePinCommand.ExecuteAsync(null);

        Assert.Equal(["c", "b", "a"], Texts(panel));
        Assert.True(panel.Items[0].IsPinned);
        Assert.Equal(["c", "b", "a"], Texts(await ReloadAsync(panel)));

        await panel.Items[0].TogglePinCommand.ExecuteAsync(null);

        Assert.Equal(["b", "c", "a"], Texts(panel));
        Assert.Equal(["b", "c", "a"], Texts(await ReloadAsync(panel)));
    }

    [Fact]
    public async Task MoveDown_SurvivesReloadAsync()
    {
        var panel = await LoadPanelAsync("a", "b", "c");

        await panel.Items[0].MoveDownCommand.ExecuteAsync(null);
        await panel.AddAsync(panel.NoteId!.Value, "d", CancellationToken.None);

        Assert.Equal(["b", "a", "c", "d"], Texts(panel));
        Assert.Equal(["b", "a", "c", "d"], Texts(await ReloadAsync(panel)));
    }

    [Fact]
    public async Task Move_AcrossThePinnedGroup_DoesNothingAsync()
    {
        var panel = await LoadPanelAsync("a", "b");
        await panel.Items[0].TogglePinCommand.ExecuteAsync(null);

        await panel.Items[0].MoveDownCommand.ExecuteAsync(null);

        Assert.Equal(["a", "b"], Texts(panel));
    }

    [Fact]
    public async Task Move_WhileFiltered_IsRefusedAsync()
    {
        var panel = await LoadPanelAsync("apple", "avocado", "banana");
        panel.Filter = "a";
        await panel.PendingFilter;

        await panel.Items[0].MoveDownCommand.ExecuteAsync(null);

        Assert.Equal(QuickNotesPanelViewModel.FILTERED_REORDER_MESSAGE, panel.StatusText);
        Assert.Equal(["apple", "avocado", "banana"], Texts(await ReloadAsync(panel)));
    }

    [Fact]
    public async Task Filter_ShowsOnlyMatches_IgnoringCaseAsync()
    {
        var panel = await LoadPanelAsync("Buy MILK", "call Bob", "milk again");
        panel.ToggleSelection(panel.Items[1]);

        panel.Filter = "milk";
        await panel.PendingFilter;

        Assert.Equal(["Buy MILK", "milk again"], panel.ShownItems.Select(item => item.Text));
        Assert.True(panel.IsFiltered);
        Assert.Equal(0, panel.SelectionCount);

        panel.Filter = "zebra";
        await panel.PendingFilter;
        Assert.True(panel.HasNoMatches);

        panel.Filter = string.Empty;

        Assert.Equal(3, panel.ShownItems.Count);
        Assert.False(panel.HasNoMatches);
    }

    [Fact]
    public async Task Delete_ThenUndo_RestoresIdsTextPinAndOrderAsync()
    {
        var panel = await LoadPanelAsync("a", "b", "c");
        await panel.Items.Single(item => item.Text == "b").TogglePinCommand.ExecuteAsync(null);
        await panel.Items.Single(item => item.Text == "c").MoveUpCommand.ExecuteAsync(null);
        Assert.Equal(["b", "c", "a"], Texts(panel));
        var ids = panel.Items.Select(item => item.Id).ToList();
        var pinned = panel.Items[0];

        panel.ToggleSelection(panel.Items[0]);
        panel.ToggleSelection(panel.Items[2]);
        await panel.DeleteSelectedCommand.ExecuteAsync(null);

        Assert.Equal(["c"], Texts(panel));
        Assert.Equal("Deleted 2.", panel.UndoText);

        await panel.UndoDeleteCommand.ExecuteAsync(null);

        Assert.False(panel.HasPendingUndo);
        Assert.Equal(ids, panel.Items.Select(item => item.Id));
        Assert.True(panel.Items[0].IsPinned);
        Assert.Equal(pinned.Id, panel.Items[0].Id);
        Assert.Equal(ids, (await ReloadAsync(panel)).Items.Select(item => item.Id));
    }

    [Fact]
    public async Task UndoDelete_NoteGone_SaysSoAsync()
    {
        var panel = await LoadPanelAsync("a");
        await panel.Items[0].DeleteCommand.ExecuteAsync(null);
        await _notes.DeleteAsync(panel.NoteId!.Value, CancellationToken.None);

        await panel.UndoDeleteCommand.ExecuteAsync(null);

        Assert.Equal(QuickNotesPanelViewModel.UNDO_FAILED_MESSAGE, panel.StatusText);
        Assert.Empty(_dialogs.Errors);
    }

    [Fact]
    public async Task DeleteMany_AsksNothingAsync()
    {
        var panel = await LoadPanelAsync("a", "b", "c");
        panel.SelectAllCommand.Execute(null);

        await panel.Items[0].DeleteCommand.ExecuteAsync(null);

        Assert.Empty(_dialogs.Confirms);
        Assert.Empty(panel.Items);
        Assert.Equal(0, panel.TotalCount);
        Assert.Equal("Deleted 3.", panel.UndoText);
        Assert.Equal(0, await _rows.CountForNoteAsync(panel.NoteId!.Value, CancellationToken.None));
    }

    [Fact]
    public async Task MoveToNewNote_CreatesAndOpensAndRemovesTheCardAsync()
    {
        var panel = await LoadPanelAsync("a new idea", "stays");

        await panel.Items[0].MoveToNewNoteCommand.ExecuteAsync(null);

        var opened = Assert.Single(_opened);
        Assert.Equal("a new idea", (await _notes.GetAsync(opened, CancellationToken.None))?.Content);
        Assert.Equal(["stays"], Texts(panel));
        Assert.Equal(1, await _rows.CountForNoteAsync(panel.NoteId!.Value, CancellationToken.None));
    }

    [Fact]
    public async Task SendToNote_AppendsThenRemovesAsync()
    {
        var target = await _service.CreateWithContentAsync("Target list", "head", openTab: false, CancellationToken.None);
        var panel = await LoadPanelAsync("send me", "stays");

        await panel.Items[0].SendToNoteCommand.ExecuteAsync(null);
        var picker = Assert.IsType<NotePickerViewModel>(panel.ActivePicker);
        picker.Query = "Target";
        await picker.PickSelectedCommand.ExecuteAsync(null);
        await panel.PendingSend;

        Assert.Equal((target.Id, "send me"), Assert.Single(_appended));
        Assert.Null(panel.ActivePicker);
        Assert.Equal(["stays"], Texts(panel));
        Assert.Equal(1, await _rows.CountForNoteAsync(panel.NoteId!.Value, CancellationToken.None));
        Assert.Equal([QuickNotesPanelViewModel.SENT_MESSAGE], _status);
    }

    [Fact]
    public async Task SendToNote_Fails_KeepsTheCardAsync()
    {
        await _service.CreateWithContentAsync("Target list", "head", openTab: false, CancellationToken.None);
        var panel = await LoadPanelAsync("send me");
        _appendOutcome = NoteWriteOutcome.NoteMissing;

        await panel.Items[0].SendToNoteCommand.ExecuteAsync(null);
        var picker = Assert.IsType<NotePickerViewModel>(panel.ActivePicker);
        picker.Query = "Target";
        await picker.PickSelectedCommand.ExecuteAsync(null);
        await panel.PendingSend;

        Assert.Equal(QuickNotesPanelViewModel.SEND_NOTE_MISSING_MESSAGE, panel.StatusText);
        Assert.Equal(["send me"], Texts(panel));
        Assert.Equal(1, await _rows.CountForNoteAsync(panel.NoteId!.Value, CancellationToken.None));
    }

    [Fact]
    public async Task RefreshIfChanged_NoChange_KeepsTheSameItemObjectsAsync()
    {
        var panel = await LoadPanelAsync("a", "b");
        var before = panel.Items.ToList();
        var raised = 0;
        panel.Items.CollectionChanged += (_, _) => raised++;

        await panel.RefreshIfChangedAsync(CancellationToken.None);

        Assert.Equal(before, panel.Items);
        Assert.Equal(0, raised);
    }

    [Fact]
    public async Task RefreshIfChanged_ExternalInsert_AppearsAsync()
    {
        var panel = await LoadPanelAsync("a");
        var first = panel.Items[0];
        panel.SelectOnly(first);
        await InsertAsync(panel.NoteId!.Value, "from MCP", minutesAgo: 0);
        await _rows.UpdateTextAsync(first.Id, "a", "a edited", DateTime.UtcNow, CancellationToken.None);

        await panel.RefreshIfChangedAsync(CancellationToken.None);

        Assert.Equal(["a edited", "from MCP"], Texts(panel));
        Assert.Same(first, panel.Items[0]);
        Assert.True(first.IsSelected);
        Assert.Equal(2, panel.TotalCount);
        Assert.Equal(2, panel.ShownItems.Count);
    }

    [Fact]
    public async Task RefreshIfChanged_CardInEdit_IsNotOverwrittenAsync()
    {
        var panel = await LoadPanelAsync("a");
        var item = panel.Items[0];
        item.BeginEditCommand.Execute(null);
        item.EditText = "typing";
        await _rows.UpdateTextAsync(item.Id, "a", "from MCP", DateTime.UtcNow, CancellationToken.None);

        await panel.RefreshIfChangedAsync(CancellationToken.None);

        Assert.True(item.IsEditing);
        Assert.Equal("typing", item.EditText);
        Assert.Equal("a", item.Text);
    }

    [Fact]
    public async Task Add_TrimsTrailingWhitespaceOnlyAsync()
    {
        var noteId = await NewNoteAsync();
        var panel = CreatePanel();
        await panel.LoadAsync(noteId, CancellationToken.None);

        var added = await panel.AddAsync(noteId, "  indented \r\n", CancellationToken.None);
        var blank = await panel.AddAsync(noteId, " \n ", CancellationToken.None);

        Assert.Equal("  indented", added?.Text);
        Assert.Null(blank);
        Assert.Equal("  indented", Assert.Single(panel.Items).Text);
    }

    [Fact]
    public async Task UndoAdd_RemovesTheCardOnlyWhileUnchangedAsync()
    {
        var noteId = await NewNoteAsync();
        var panel = CreatePanel();
        await panel.LoadAsync(noteId, CancellationToken.None);
        var kept = await panel.AddAsync(noteId, "oops", CancellationToken.None);
        var edited = await panel.AddAsync(noteId, "keep", CancellationToken.None);
        Assert.NotNull(kept);
        Assert.NotNull(edited);
        await _rows.UpdateTextAsync(edited.Id, "keep", "keep, edited", DateTime.UtcNow, CancellationToken.None);

        Assert.True(await panel.UndoAddAsync(kept, CancellationToken.None));
        Assert.False(await panel.UndoAddAsync(edited, CancellationToken.None));

        Assert.Equal([edited.Id], panel.Items.Select(item => item.Id));
        Assert.Equal(1, panel.TotalCount);
    }

    private static List<string> Texts(QuickNotesPanelViewModel panel) => panel.Items.Select(item => item.Text).ToList();

    private QuickNotesPanelViewModel CreatePanel() => new(_rows, _dialogs, _environment.Log)
    {
        Host = new QuickNoteShellHost(
            (noteId, text, _) =>
            {
                _appended.Add((noteId, text));
                return Task.FromResult(new NoteAppendReceipt(_appendOutcome, text));
            },
            async (text, cancellationToken) =>
                (await _service.CreateWithContentAsync(null, text, openTab: false, cancellationToken)).Id,
            noteId =>
            {
                _opened.Add(noteId);
                return Task.CompletedTask;
            },
            text =>
            {
                _copied.Add(text);
                return Task.CompletedTask;
            },
            _status.Add,
            () => new NotePickerViewModel(_service, _dialogs, _environment.Log))
    };

    private async Task<QuickNotesPanelViewModel> LoadPanelAsync(params string[] texts)
    {
        var noteId = await NewNoteAsync();
        for (var i = 0; i < texts.Length; i++)
        {
            await InsertAsync(noteId, texts[i], minutesAgo: texts.Length - i);
        }

        var panel = CreatePanel();
        await panel.LoadAsync(noteId, CancellationToken.None);
        return panel;
    }

    private async Task<QuickNotesPanelViewModel> ReloadAsync(QuickNotesPanelViewModel panel)
    {
        var fresh = CreatePanel();
        await fresh.LoadAsync(panel.NoteId, CancellationToken.None);
        return fresh;
    }

    private async Task<Guid> NewNoteAsync()
    {
        Note note = new() { Title = "n", Content = string.Empty, CreatedUtc = DateTime.UtcNow, UpdatedUtc = DateTime.UtcNow };
        await _notes.InsertAsync(note, CancellationToken.None);
        return note.Id;
    }

    private Task InsertAsync(Guid noteId, string text, int minutesAgo) =>
        _rows.InsertAsync(new QuickNote { NoteId = noteId, Text = text, CreatedUtc = DateTime.UtcNow.AddMinutes(-minutesAgo) }, CancellationToken.None);
}
