using System.Text;
using Avalonia.Platform.Storage;
using NotPad.Core;
using NotPad.Core.Data;
using NotPad.Core.Models;
using NotPad.Core.Notes;
using NotPad.Core.Services;
using NotPad.Services;
using NotPad.ViewModels;
using Xunit;

namespace NotPad.Tests;

/// <summary>The tab members the history window, the Links tab and the spell checker lean on.</summary>
/// <remarks>Tabs own <c>DispatcherTimer</c>s, so every test runs on the headless UI thread.</remarks>
public sealed class NoteTabViewModelTests : IAsyncLifetime
{
    private readonly TestEnvironment _environment = new();
    private readonly NoteRepository _rows;
    private readonly NoteService _notes;
    private readonly LanguageCatalog _languages = new();
    private readonly ThrowingDialogs _dialogs = new();

    public NoteTabViewModelTests()
    {
        _rows = new NoteRepository(_environment.ConnectionFactory);
        _notes = TestNotes.CreateService(_environment);
    }

    public Task InitializeAsync() => _environment.MigrateAsync(CancellationToken.None);

    public Task DisposeAsync()
    {
        _environment.Dispose();
        return Task.CompletedTask;
    }

    [Fact]
    public Task ApplySpellCheckAsync_PersistsAndAdoptsTimestampAsync() => RunOnUiAsync(async () =>
    {
        using var tab = await OpenTabAsync("Plan", "hello");

        await tab.ApplySpellCheckAsync(false, CancellationToken.None);
        tab.EditorDocument.InsertText(0, "hello".Length, " world");
        await tab.FlushAsync(CancellationToken.None);

        var stored = await _rows.GetAsync(tab.Id, CancellationToken.None);
        Assert.NotNull(stored);
        Assert.False(stored.SpellCheck);
        Assert.False(tab.SpellCheck);
        // Had the tab kept the pre-toggle stamp, this save would be Stale and land in conflicts/ instead.
        Assert.Equal("hello world", stored.Content);
        Assert.False(Directory.Exists(_environment.Paths.ConflictsDirectory) && Directory.EnumerateFiles(_environment.Paths.ConflictsDirectory).Any());
    });

    /// <summary>A setting changed after another copy wrote text this tab never saw shows that text, not adopts past it.</summary>
    [Fact]
    public Task ApplyWordWrapAsync_AfterAnUnseenOutsideWrite_ReloadsItAsync() => RunOnUiAsync(async () =>
    {
        using var tab = await OpenTabAsync("Plan", "hello");
        await SaveFromOutsideAsync(tab.Id, "theirs");

        await tab.ApplyWordWrapAsync(!tab.WordWrap, CancellationToken.None);

        Assert.Equal("theirs", tab.GetContentForSave());
        Assert.Equal((await _rows.GetAsync(tab.Id, CancellationToken.None))?.UpdatedUtc, tab.LastKnownUpdatedUtc);
    });

    /// <summary>With typing pending, the next autosave reports the conflict rather than saving over the unseen text.</summary>
    [Fact]
    public Task ApplyLanguageAsync_AfterAnUnseenOutsideWrite_DoesNotSaveOverItAsync() => RunOnUiAsync(async () =>
    {
        using var tab = await OpenTabAsync("Plan", "hello");
        await SaveFromOutsideAsync(tab.Id, "theirs");
        tab.EditorDocument.InsertText(0, "hello".Length, " mine");

        await tab.ApplyLanguageAsync("python", CancellationToken.None);
        await tab.FlushAsync(CancellationToken.None);

        Assert.Equal("theirs", (await _rows.GetAsync(tab.Id, CancellationToken.None))?.Content);
        Assert.Contains(Directory.EnumerateFiles(_environment.Paths.ConflictsDirectory), path => File.ReadAllText(path) == "hello mine");
    });

    [Fact]
    public Task SpellCheckEffective_FalseForCodeLanguageAndHugeFile() => RunOnUiAsync(async () =>
    {
        using var prose = await OpenTabAsync("Prose", "words");
        Assert.True(prose.SpellCheckEffective);

        var code = await _notes.CreateWithContentAsync("Code", "var x = 1;", openTab: false, CancellationToken.None);
        code.LanguageId = "csharp";
        using var codeTab = CreateTab(code);
        Assert.True(codeTab.SpellCheck);
        Assert.False(codeTab.SpellCheckEffective);

        await WithHugeTabAsync(huge =>
        {
            Assert.False(huge.SpellCheckEffective);
            return Task.CompletedTask;
        });
    });

    [Fact]
    public Task CanShowHistory_FalseForHugeAndFileBacked() => RunOnUiAsync(async () =>
    {
        using var plain = await OpenTabAsync("Plain", "text");
        Assert.True(plain.CanShowHistory);

        await WithHugeTabAsync(huge =>
        {
            Assert.False(huge.CanShowHistory);
            return Task.CompletedTask;
        });

        using var fileBacked = CreateFileBackedTab();
        Assert.False(fileBacked.CanShowHistory);
    });

    [Fact]
    public Task HasPendingEdits_TrueAfterTypingFalseAfterFlushAsync() => RunOnUiAsync(async () =>
    {
        using var tab = await OpenTabAsync("Plan", "hello");
        Assert.False(tab.HasPendingEdits);

        tab.EditorDocument.InsertText(0, 0, "say ");
        Assert.True(tab.HasPendingEdits);

        await tab.FlushAsync(CancellationToken.None);
        Assert.False(tab.HasPendingEdits);
        Assert.Equal("say hello", (await _rows.GetAsync(tab.Id, CancellationToken.None))?.Content);
    });

    [Fact]
    public Task FlushAsync_WhileAnotherSaveIsInFlight_WaitsForItAsync() => RunOnUiAsync(async () =>
    {
        using var tab = await OpenTabAsync("Plan", "hello");
        tab.EditorDocument.InsertText(0, 0, "say ");

        // Not awaited: what a tab switch or a timer tick leaves running when a later flush arrives.
        var first = tab.FlushAsync(CancellationToken.None);
        Assert.False(tab.HasPendingEdits);
        await tab.FlushAsync(CancellationToken.None);

        Assert.True(first.IsCompleted);
        Assert.Equal("say hello", (await _rows.GetAsync(tab.Id, CancellationToken.None))?.Content);
        await first;
    });

    [Fact]
    public Task ContentChanged_Edit_IsRaisedAsync() => RunOnUiAsync(async () =>
    {
        using var tab = await OpenTabAsync("Plan", "hello");
        var raised = 0;
        tab.ContentChanged += (_, _) => raised++;

        tab.EditorDocument.InsertText(0, 5, "!");

        Assert.Equal(1, raised);
    });

    [Fact]
    public Task ContentChanged_UndoAndReplaceContent_AreRaisedAsync() => RunOnUiAsync(async () =>
    {
        using var tab = await OpenTabAsync("Plan", "hello");
        tab.EditorDocument.InsertText(0, 5, "!");
        var raised = 0;
        tab.ContentChanged += (_, _) => raised++;

        tab.EditorDocument.Undo();
        tab.ReplaceContent("replaced");

        Assert.Equal(2, raised);
    });

    [Fact]
    public Task ContentChanged_DuringLoad_IsNotRaisedAsync() => RunOnUiAsync(async () =>
    {
        var path = _environment.CreateScratchFile("linked.txt", new UTF8Encoding(false).GetBytes(new string('a', 300_000) + "\n- [ ] tail"));
        Note note = new() { Title = "linked.txt", Content = string.Empty, LinkedFilePath = path };
        using var tab = CreateTab(note);
        List<bool> streamingWhenRaised = [];
        tab.ContentChanged += (_, _) => streamingWhenRaised.Add(tab.IsStreaming);

        await tab.StreamFromFileAsync(CancellationToken.None);

        Assert.Equal([false], streamingWhenRaised);
        Assert.Equal("- [ ] tail", tab.EditorDocument.GetLine(1));
    });

    [Fact]
    public Task ClosingTab_RefusesTodoEditsAndAppendsAsync() => RunOnUiAsync(async () =>
    {
        using var tab = await OpenTabAsync("Plan", "- [ ] one");
        Assert.True(tab.CanAppend);
        tab.IsClosing = true;

        Assert.False(tab.TrySetLineFunction(0, "- [ ] one", LineFunction.None, LineFunction.ToDo));
        Assert.False(tab.TryAppendLine("next", LineFunction.ToDo));
        Assert.False(tab.CanAppend);
        Assert.Equal(["- [ ] one"], Lines(tab));
        Assert.Equal(LineFunction.None, tab.GetLineFunction(0));
    });

    [Fact]
    public Task Constructor_StoredEntryOffItsLine_SelfHealsByLineTextAsync() => RunOnUiAsync(async () =>
    {
        var note = await _notes.CreateWithContentAsync("Heal", "bread\nmilk", openTab: false, CancellationToken.None);
        note.LineFunctions = $"0:t:{LineFunctionCodec.HashOf("milk")}";

        using var tab = CreateTab(note);

        Assert.Equal(LineFunction.None, tab.GetLineFunction(0));
        Assert.Equal(LineFunction.ToDo, tab.GetLineFunction(1));
    });

    [Fact]
    public Task FlushAsync_FunctionOnlyChange_WritesFunctionsAndNoVersionAsync() => RunOnUiAsync(async () =>
    {
        using var tab = await OpenTabAsync("Tasks", "call bank");

        Assert.True(tab.TrySetLineFunction(0, "call bank", LineFunction.None, LineFunction.ToDo));
        Assert.True(tab.HasPendingEdits);
        await tab.FlushAsync(CancellationToken.None);

        Assert.False(tab.HasPendingEdits);
        var row = await _rows.GetAsync(tab.Id, CancellationToken.None);
        Assert.Equal("call bank", row?.Content);
        Assert.NotNull(row?.LineFunctions);
        Assert.Equal(tab.EncodeLineFunctions(), row?.LineFunctions);
        Assert.Empty(await _notes.ListVersionsAsync(tab.Id, CancellationToken.None));
    });

    [Fact]
    public Task TrySetLineFunction_IsOneUndoStepAsync() => RunOnUiAsync(async () =>
    {
        using var tab = await OpenTabAsync("Tasks", "call bank");

        tab.TrySetLineFunction(0, "call bank", LineFunction.None, LineFunction.Done);
        tab.EditorDocument.Undo();

        Assert.Equal(LineFunction.None, tab.GetLineFunction(0));
        tab.EditorDocument.Redo();
        Assert.Equal(LineFunction.Done, tab.GetLineFunction(0));
        Assert.Equal("call bank", tab.GetContentForSave());
    });

    [Fact]
    public Task TrySetLineFunction_StaleOrOutOfRange_ReturnsFalseAndWritesNothingAsync() => RunOnUiAsync(async () =>
    {
        using var tab = await OpenTabAsync("Tasks", "call bank");

        Assert.False(tab.TrySetLineFunction(0, "call the bank", LineFunction.None, LineFunction.ToDo));
        Assert.False(tab.TrySetLineFunction(0, "call bank", LineFunction.Done, LineFunction.ToDo));
        Assert.False(tab.TrySetLineFunction(1, "call bank", LineFunction.None, LineFunction.ToDo));
        Assert.False(tab.TrySetLineFunction(-1, "call bank", LineFunction.None, LineFunction.ToDo));
        Assert.Equal(LineFunction.None, tab.GetLineFunction(0));
        Assert.False(tab.EditorDocument.CanUndo);
        Assert.False(tab.HasPendingEdits);
    });

    [Fact]
    public Task TrySetLineFunction_AlreadySet_ReturnsTrueWithoutEditAsync() => RunOnUiAsync(async () =>
    {
        var note = await _notes.CreateWithContentAsync("Tasks", "call bank", openTab: false, CancellationToken.None);
        await SaveFromOutsideAsync(note.Id, "call bank", LineFunction.ToDo);
        using var tab = CreateTab((await _rows.GetAsync(note.Id, CancellationToken.None))!);

        Assert.True(tab.TrySetLineFunction(0, "call bank", LineFunction.ToDo, LineFunction.ToDo));
        Assert.False(tab.EditorDocument.CanUndo);
        Assert.False(tab.HasPendingEdits);
    });

    [Fact]
    public Task TrySetLineFunction_ClosingFileBackedOrHuge_ReturnsFalseAsync() => RunOnUiAsync(async () =>
    {
        using var closing = await OpenTabAsync("Tasks", "one");
        closing.IsClosing = true;
        Assert.False(closing.TrySetLineFunction(0, "one", LineFunction.None, LineFunction.ToDo));

        using var fileBacked = CreateFileBackedTab();
        Assert.False(fileBacked.TrySetLineFunction(0, fileBacked.EditorDocument.GetLine(0), LineFunction.None, LineFunction.ToDo));

        await WithHugeTabAsync(huge =>
        {
            Assert.False(huge.TrySetLineFunction(0, "alpha [[Old]]", LineFunction.None, LineFunction.ToDo));
            Assert.Equal(LineFunction.None, huge.GetLineFunction(0));
            Assert.Null(huge.EncodeLineFunctions());
            return Task.CompletedTask;
        });
    });

    [Fact]
    public Task SupportsLineFunctions_FalseForHugeAndFileBackedAsync() => RunOnUiAsync(async () =>
    {
        using var plain = await OpenTabAsync("Plain", "text");
        Assert.True(plain.SupportsLineFunctions);

        using var fileBacked = CreateFileBackedTab();
        Assert.False(fileBacked.SupportsLineFunctions);

        await WithHugeTabAsync(huge =>
        {
            Assert.False(huge.SupportsLineFunctions);
            return Task.CompletedTask;
        });
    });

    [Fact]
    public Task LinkedTab_FunctionOnlyChange_IsPendingButNotFileDirtyAsync() => RunOnUiAsync(async () =>
    {
        var path = _environment.CreateScratchFile("tasks.txt", "call bank"u8);
        var note = await _notes.CreateFromFileAsync(path, CancellationToken.None);
        using var tab = CreateTab((await _rows.GetAsync(note.Id, CancellationToken.None))!);
        Assert.True(tab.SupportsLineFunctions);
        Assert.False(tab.IsFileDirty);

        Assert.True(tab.TrySetLineFunction(0, "call bank", LineFunction.None, LineFunction.ToDo));

        Assert.True(tab.HasPendingEdits);
        Assert.False(tab.IsFileDirty);

        tab.EditorDocument.InsertText(0, 0, "!");
        Assert.True(tab.IsFileDirty);
    });

    [Fact]
    public Task FlushAsync_FunctionChangedDuringASave_StaysPendingAsync() => RunOnUiAsync(async () =>
    {
        using var tab = await OpenTabAsync("Tasks", "call bank");
        tab.TrySetLineFunction(0, "call bank", LineFunction.None, LineFunction.ToDo);

        var first = tab.FlushAsync(CancellationToken.None);
        tab.TrySetLineFunction(0, "call bank", LineFunction.ToDo, LineFunction.Done);
        await first;

        Assert.True(tab.HasPendingEdits);
        await tab.FlushAsync(CancellationToken.None);
        var row = await _rows.GetAsync(tab.Id, CancellationToken.None);
        Assert.Equal([LineFunction.Done], LineFunctionCodec.Decode(row!.LineFunctions, ["call bank"], out _));
    });

    [Fact]
    public Task Reload_FunctionOnlyOutsideChange_ReloadsTheFunctionsAsync() => RunOnUiAsync(async () =>
    {
        using var tab = await OpenTabAsync("Tasks", "call bank");
        await SaveFromOutsideAsync(tab.Id, "call bank", LineFunction.ToDo);

        await tab.ReloadFromDatabaseIfChangedAsync(CancellationToken.None);

        Assert.Equal(LineFunction.ToDo, tab.GetLineFunction(0));
        Assert.Equal("call bank", tab.GetContentForSave());
        Assert.False(tab.HasPendingEdits);
    });

    [Fact]
    public Task Reload_TextAndFunctionsOutsideChange_ReloadsBothAsync() => RunOnUiAsync(async () =>
    {
        using var tab = await OpenTabAsync("Tasks", "call bank");
        await SaveFromOutsideAsync(tab.Id, "bread\ncall bank", LineFunction.Comment, LineFunction.Done);

        await tab.ReloadFromDatabaseIfChangedAsync(CancellationToken.None);

        Assert.Equal("bread\ncall bank", tab.GetContentForSave());
        Assert.Equal(LineFunction.Comment, tab.GetLineFunction(0));
        Assert.Equal(LineFunction.Done, tab.GetLineFunction(1));
        Assert.False(tab.HasPendingEdits);
    });

    [Fact]
    public Task Reload_TextChangedByAWriterThatKeepsFunctions_RebuildsThemFromTheBufferAndSavesAsync() => RunOnUiAsync(async () =>
    {
        // The function sits on the second "x". A writer that knows nothing about functions puts an "x" on top: the stored
        // entry then misses and would self-heal onto the nearer "x", but the buffer's diff knows it moved down by one.
        using var tab = await OpenTabAsync("Tasks", "a\nx\nb\nx");
        tab.TrySetLineFunction(3, "x", LineFunction.None, LineFunction.ToDo);
        await tab.FlushAsync(CancellationToken.None);
        var row = await _rows.GetAsync(tab.Id, CancellationToken.None);
        await _notes.SaveContentAsync(tab.Id, "x\na\nx\nb\nx", 0, row!.UpdatedUtc, CancellationToken.None);

        await tab.ReloadFromDatabaseIfChangedAsync(CancellationToken.None);

        Assert.Equal("x\na\nx\nb\nx", tab.GetContentForSave());
        Assert.Equal(LineFunction.None, tab.GetLineFunction(2));
        Assert.Equal(LineFunction.ToDo, tab.GetLineFunction(4));

        // Written back at once, functions only, with no version and no conflict file.
        Assert.False(tab.HasPendingEdits);
        var repaired = await _rows.GetAsync(tab.Id, CancellationToken.None);
        var decoded = LineFunctionCodec.Decode(repaired!.LineFunctions, LineFunctionCodec.SplitLines(repaired.Content), out var exact);
        Assert.True(exact);
        Assert.Equal([LineFunction.None, LineFunction.None, LineFunction.None, LineFunction.None, LineFunction.ToDo], decoded);
        Assert.Equal(repaired.UpdatedUtc, tab.LastKnownUpdatedUtc);
        Assert.False(Directory.Exists(_environment.Paths.ConflictsDirectory) && Directory.EnumerateFiles(_environment.Paths.ConflictsDirectory).Any());
    });

    [Fact]
    public Task Reload_StoredFunctionOtherThanTheBuffers_KeepsTheStoredOneAsync() => RunOnUiAsync(async () =>
    {
        // Another copy marked "milk" Done; then a writer that knows nothing about functions inserted a line above. The
        // stored entry relocates to "milk" and wins over this buffer's older To do.
        using var tab = await OpenTabAsync("Tasks", "milk\neggs");
        tab.TrySetLineFunction(0, "milk", LineFunction.None, LineFunction.ToDo);
        await tab.FlushAsync(CancellationToken.None);
        var row = await _rows.GetAsync(tab.Id, CancellationToken.None);
        var done = LineFunctionCodec.Encode(["milk", "eggs"], [LineFunction.Done, LineFunction.None]);
        var stamp = await _notes.TrySaveLineFunctionsAsync(tab.Id, "milk\neggs", done, row!.UpdatedUtc, CancellationToken.None);
        await _notes.SaveContentAsync(tab.Id, "bread\nmilk\neggs", 0, stamp!.Value, CancellationToken.None);

        await tab.ReloadFromDatabaseIfChangedAsync(CancellationToken.None);

        Assert.Equal(LineFunction.None, tab.GetLineFunction(0));
        Assert.Equal(LineFunction.Done, tab.GetLineFunction(1));
        Assert.Equal(LineFunction.None, tab.GetLineFunction(2));
    });

    [Fact]
    public Task FunctionOnlySave_LosesToATextWrite_MergesWithNoConflictFileAsync() => RunOnUiAsync(async () =>
    {
        using var tab = await OpenTabAsync("Tasks", "milk\neggs");
        var row = await _rows.GetAsync(tab.Id, CancellationToken.None);
        // Another writer adds a line above while this tab marks "eggs" Done.
        await _notes.SaveContentAsync(tab.Id, "bread\nmilk\neggs", 0, row!.UpdatedUtc, CancellationToken.None);
        tab.TrySetLineFunction(1, "eggs", LineFunction.None, LineFunction.Done);

        await tab.FlushAsync(CancellationToken.None);

        Assert.Equal("bread\nmilk\neggs", tab.GetContentForSave());
        Assert.Equal(LineFunction.Done, tab.GetLineFunction(2));
        Assert.True(tab.HasPendingEdits);
        Assert.False(Directory.Exists(_environment.Paths.ConflictsDirectory) && Directory.EnumerateFiles(_environment.Paths.ConflictsDirectory).Any());

        await tab.FlushAsync(CancellationToken.None);
        var stored = await _rows.GetAsync(tab.Id, CancellationToken.None);
        Assert.Equal("bread\nmilk\neggs", stored?.Content);
        Assert.Equal(
            [LineFunction.None, LineFunction.None, LineFunction.Done],
            LineFunctionCodec.Decode(stored!.LineFunctions, ["bread", "milk", "eggs"], out var exact));
        Assert.True(exact);
    });

    [Fact]
    public Task FunctionOnlySave_LosesToAnotherCopysFunctionChange_KeepsBothAsync() => RunOnUiAsync(async () =>
    {
        using var tab = await OpenTabAsync("Tasks", "milk\neggs");
        var row = await _rows.GetAsync(tab.Id, CancellationToken.None);
        var other = LineFunctionCodec.Encode(["milk", "eggs"], [LineFunction.Comment, LineFunction.None]);
        await _notes.TrySaveLineFunctionsAsync(tab.Id, "milk\neggs", other, row!.UpdatedUtc, CancellationToken.None);
        tab.TrySetLineFunction(1, "eggs", LineFunction.None, LineFunction.ToDo);

        await tab.FlushAsync(CancellationToken.None);
        await tab.FlushAsync(CancellationToken.None);

        var stored = await _rows.GetAsync(tab.Id, CancellationToken.None);
        Assert.Equal(
            [LineFunction.Comment, LineFunction.ToDo],
            LineFunctionCodec.Decode(stored!.LineFunctions, ["milk", "eggs"], out _));
        Assert.Equal(LineFunction.Comment, tab.GetLineFunction(0));
        Assert.False(tab.HasPendingEdits);
    });

    [Fact]
    public Task FunctionOnlySave_KeepsTheCaretAndWritesNoTextAsync() => RunOnUiAsync(async () =>
    {
        using var tab = await OpenTabAsync("Tasks", "milk");
        var before = await _rows.GetAsync(tab.Id, CancellationToken.None);

        tab.TrySetLineFunction(0, "milk", LineFunction.None, LineFunction.ToDo);
        await tab.FlushAsync(CancellationToken.None);

        var after = await _rows.GetAsync(tab.Id, CancellationToken.None);
        Assert.Equal(before?.Content, after?.Content);
        Assert.NotEqual(before?.UpdatedUtc, after?.UpdatedUtc);
        Assert.Equal(after?.UpdatedUtc, tab.LastKnownUpdatedUtc);
    });

    [Fact]
    public Task TextSaveConflict_ThenFunctionChange_SavesTextAgainAsync() => RunOnUiAsync(async () =>
    {
        using var tab = await OpenTabAsync("Tasks", "milk");
        var row = await _rows.GetAsync(tab.Id, CancellationToken.None);
        await _notes.SaveContentAsync(tab.Id, "theirs", 0, row!.UpdatedUtc, CancellationToken.None);
        tab.EditorDocument.InsertText(0, 4, "!");
        await tab.FlushAsync(CancellationToken.None);   // conflict: the row keeps "theirs"

        tab.TrySetLineFunction(0, "milk!", LineFunction.None, LineFunction.ToDo);
        await tab.FlushAsync(CancellationToken.None);

        var stored = await _rows.GetAsync(tab.Id, CancellationToken.None);
        Assert.Equal("milk!", stored?.Content);
        Assert.Equal([LineFunction.ToDo], LineFunctionCodec.Decode(stored!.LineFunctions, ["milk!"], out _));
    });

    [Fact]
    public Task Reload_PendingFunctionChange_KeepsTheBufferAsync() => RunOnUiAsync(async () =>
    {
        using var tab = await OpenTabAsync("Tasks", "call bank");
        tab.TrySetLineFunction(0, "call bank", LineFunction.None, LineFunction.Done);
        await SaveFromOutsideAsync(tab.Id, "call bank", LineFunction.Comment);

        await tab.ReloadFromDatabaseIfChangedAsync(CancellationToken.None);

        Assert.Equal(LineFunction.Done, tab.GetLineFunction(0));
        Assert.True(tab.HasPendingEdits);
    });

    [Fact]
    public Task TryAppendLine_WithFunction_AddsTheLineWithItAsOneUndoStepAsync() => RunOnUiAsync(async () =>
    {
        using var tab = await OpenTabAsync("Plan", "first");

        Assert.True(tab.TryAppendLine("next", LineFunction.ToDo));

        Assert.Equal(["first", "next", string.Empty], Lines(tab));
        Assert.Equal(LineFunction.None, tab.GetLineFunction(0));
        Assert.Equal(LineFunction.ToDo, tab.GetLineFunction(1));
        Assert.Equal(LineFunction.None, tab.GetLineFunction(2));
        tab.EditorDocument.Undo();
        Assert.Equal(["first"], Lines(tab));
        Assert.Equal(LineFunction.None, tab.GetLineFunction(0));
    });

    [Fact]
    public Task TryAppendLine_WithFunction_LastLineEmpty_UsesItAsync() => RunOnUiAsync(async () =>
    {
        using var tab = await OpenTabAsync("Plan", "first\n");

        Assert.True(tab.TryAppendLine("next", LineFunction.Done));

        Assert.Equal(["first", "next", string.Empty], Lines(tab));
        Assert.Equal(LineFunction.Done, tab.GetLineFunction(1));
    });

    [Fact]
    public Task TryAppendLine_WithFunction_LineBreakOrNoFunctions_ReturnsFalseAsync() => RunOnUiAsync(async () =>
    {
        using var tab = await OpenTabAsync("Plan", "first");
        Assert.False(tab.TryAppendLine("two\nlines", LineFunction.ToDo));
        Assert.False(tab.TryAppendLine("two\rlines", LineFunction.ToDo));
        Assert.Equal(["first"], Lines(tab));

        using var fileBacked = CreateFileBackedTab();
        Assert.False(fileBacked.TryAppendLine("next", LineFunction.ToDo));
    });

    [Fact]
    public Task ReplaceAllText_WithFunctions_SetsBothAsOneUndoStepAsync() => RunOnUiAsync(async () =>
    {
        using var tab = await OpenTabAsync("Plan", "old");
        var encoded = LineFunctionCodec.Encode(["milk", "eggs"], [LineFunction.ToDo, LineFunction.Done]);

        tab.ReplaceAllText("milk\neggs", encoded);

        Assert.Equal("milk\neggs", tab.GetContentForSave());
        Assert.Equal(LineFunction.ToDo, tab.GetLineFunction(0));
        Assert.Equal(LineFunction.Done, tab.GetLineFunction(1));
        Assert.True(tab.HasEquivalentLineFunctions(encoded));
        tab.EditorDocument.Undo();
        Assert.Equal("old", tab.GetContentForSave());
        Assert.Equal(LineFunction.None, tab.GetLineFunction(0));
    });

    /// <summary>Another writer (another copy of the app, say) stores <paramref name="content"/> with <paramref name="functions"/>.</summary>
    private async Task SaveFromOutsideAsync(Guid id, string content, params LineFunction[] functions)
    {
        var row = await _rows.GetAsync(id, CancellationToken.None);
        var encoded = LineFunctionCodec.Encode(LineFunctionCodec.SplitLines(content), functions);
        var result = await _notes.SaveContentAsync(id, content, 0, row!.UpdatedUtc, encoded, CancellationToken.None);
        Assert.True(result.Applied);
    }

    private static List<string> Lines(NoteTabViewModel tab)
    {
        List<string> lines = [];
        for (long i = 0; i < tab.EditorDocument.LineCount; i++)
        {
            lines.Add(tab.EditorDocument.GetLine(i));
        }

        return lines;
    }

    private async Task<NoteTabViewModel> OpenTabAsync(string title, string content)
    {
        var note = await _notes.CreateWithContentAsync(title, content, openTab: false, CancellationToken.None);
        var stored = await _rows.GetAsync(note.Id, CancellationToken.None);
        Assert.NotNull(stored);
        return CreateTab(stored);
    }

    private NoteTabViewModel CreateTab(Note note) => new(note, _notes, _rows, _languages, _dialogs, _environment.Log);

    /// <summary>A tab over a linked file past the large-file size, with no text in the database. Never saved.</summary>
    private NoteTabViewModel CreateFileBackedTab()
    {
        var path = _environment.CreateScratchFile("big.log", []);
        using (var stream = File.OpenWrite(path))
        {
            stream.SetLength(AppConstants.LARGE_TEXT_FILE_BYTES + 1);
        }

        Note note = new() { Title = "big.log", Content = string.Empty, LinkedFilePath = path };
        return CreateTab(note);
    }

    private async Task WithHugeTabAsync(Func<NoteTabViewModel, Task> body)
    {
        var path = _environment.CreateScratchFile("huge.txt", new UTF8Encoding(false).GetBytes("alpha [[Old]]\nbeta\n"));
        using LargeFileViewModel huge = new(path, _environment.Log);
        await huge.InitializeAsync();
        Note note = new() { Title = "huge", Content = string.Empty, LinkedFilePath = path };
        using var tab = NoteTabViewModel.CreateHugeFile(note, huge, _notes, _rows, _languages, _dialogs, _environment.Log);
        await body(tab);
    }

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

        // Throws so a guarded failure inside the tab fails the test instead of passing silently.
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
