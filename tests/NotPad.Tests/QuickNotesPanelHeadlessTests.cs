using System.Globalization;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using NotPad.Core;
using NotPad.Core.Data;
using NotPad.Core.Data.Ef;
using NotPad.Core.Models;
using NotPad.ViewModels;
using NotPad.Views;
using Xunit;

namespace NotPad.Tests;

/// <summary>The quick notes panel on screen: virtualization, keyboard operation, inline edit, drag reorder, and the editor's refusal.</summary>
public sealed class QuickNotesPanelHeadlessTests : IAsyncLifetime
{
    private const int REALIZED_LIMIT = 100;

    private readonly TestEnvironment _environment = new();
    private readonly NoteRepository _notes;
    private readonly QuickNoteRepository _rows;

    public QuickNotesPanelHeadlessTests()
    {
        _notes = new NoteRepository(_environment.ConnectionFactory);
        _rows = new QuickNoteRepository(_environment.ConnectionFactory);
    }

    public Task InitializeAsync() => _environment.MigrateAsync(CancellationToken.None);

    public Task DisposeAsync()
    {
        _environment.Dispose();
        return Task.CompletedTask;
    }

    [Fact]
    public Task FiveThousandCards_RealiseOnlyAScreenfulAsync() => RunPanelAsync(
        async noteId => await InsertManyAsync(noteId, AppConstants.MAX_QUICK_NOTES_PER_NOTE),
        (_, view, panel) =>
        {
            Assert.Equal(AppConstants.MAX_QUICK_NOTES_PER_NOTE, panel.ShownItems.Count);
            var realized = view.Cards.GetRealizedContainers().Count();
            Assert.InRange(realized, 1, REALIZED_LIMIT - 1);
            return Task.CompletedTask;
        });

    [Fact]
    public Task ArrowKeys_MoveFocusBetweenCardsAsync() => RunPanelAsync(
        noteId => InsertTextsAsync(noteId, "a", "b", "c"),
        (window, view, panel) =>
        {
            Assert.True(view.FocusCard(0));

            HeadlessShell.Press(window, PhysicalKey.ArrowDown, RawInputModifiers.None);
            Assert.Same(panel.ShownItems[1], FocusedItem(window));
            Assert.True(panel.ShownItems[1].IsSelected);

            HeadlessShell.Press(window, PhysicalKey.End, RawInputModifiers.None);
            Assert.Same(panel.ShownItems[2], FocusedItem(window));

            HeadlessShell.Press(window, PhysicalKey.ArrowUp, RawInputModifiers.None);
            Assert.Same(panel.ShownItems[1], FocusedItem(window));

            HeadlessShell.Press(window, PhysicalKey.Home, RawInputModifiers.None);
            Assert.Same(panel.ShownItems[0], FocusedItem(window));
            return Task.CompletedTask;
        });

    [Fact]
    public Task RequestFocus_PutsTheKeyboardOnTheCards_EscGivesItBackAsync() => RunPanelAsync(
        noteId => InsertTextsAsync(noteId, "a", "b"),
        async (window, _, panel) =>
        {
            var returned = 0;
            panel.ReturnFocusRequested += (_, _) => returned++;

            panel.RequestFocus();
            await HeadlessShell.SettleUntilAsync(() => FocusedItem(window) != null);
            Assert.Same(panel.ShownItems[0], FocusedItem(window));

            // Down selects; the first Esc clears the selection, the second hands the keyboard back.
            HeadlessShell.Press(window, PhysicalKey.ArrowDown, RawInputModifiers.None);
            HeadlessShell.Press(window, PhysicalKey.Escape, RawInputModifiers.None);
            Assert.False(panel.HasSelection);
            Assert.Equal(0, returned);
            HeadlessShell.Press(window, PhysicalKey.Escape, RawInputModifiers.None);
            Assert.Equal(1, returned);
        });

    [Fact]
    public Task EditFromTheContextMenu_PutsTheCaretInTheBoxAsync() => RunPanelAsync(
        noteId => InsertTextsAsync(noteId, "a"),
        async (window, view, _) =>
        {
            Assert.True(view.FocusCard(0));
            var card = (Control)window.FocusManager!.GetFocusedElement()!;
            var menu = card.ContextMenu!;
            menu.Open(card);
            Dispatcher.UIThread.RunJobs();
            var edit = menu.Items.OfType<MenuItem>().Single(item => (string?)item.Header == "Edit");

            edit.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            menu.Close();
            await HeadlessShell.SettleUntilAsync(() => window.FocusManager.GetFocusedElement() is TextBox);

            Assert.True(((TextBox)window.FocusManager.GetFocusedElement()!).IsVisible);
        });

    [Fact]
    public Task DeleteTheLastCard_CtrlZStillBringsItBackAsync() => RunPanelAsync(
        noteId => InsertTextsAsync(noteId, "only"),
        async (window, view, panel) =>
        {
            Assert.True(view.FocusCard(0));

            HeadlessShell.Press(window, PhysicalKey.Delete, RawInputModifiers.None);
            await HeadlessShell.SettleUntilAsync(() => panel.HasPendingUndo && view.UndoButton.IsFocused);

            HeadlessShell.Press(window, PhysicalKey.Z, RawInputModifiers.Control);
            await HeadlessShell.SettleUntilAsync(() => panel.ShownItems.Count == 1);
            Assert.Equal("only", panel.ShownItems[0].Text);
        });

    [Fact]
    public Task AltDown_MovesTheFocusedCardAsync() => RunPanelAsync(
        noteId => InsertTextsAsync(noteId, "a", "b", "c"),
        async (window, view, panel) =>
        {
            var moved = panel.ShownItems[0];
            Assert.True(view.FocusCard(0));

            HeadlessShell.Press(window, PhysicalKey.ArrowDown, RawInputModifiers.Alt);
            await HeadlessShell.SettleUntilAsync(() => panel.ShownItems.IndexOf(moved) == 1);

            Assert.Equal(["b", "a", "c"], panel.ShownItems.Select(item => item.Text));
            Assert.Same(moved, FocusedItem(window));
            await panel.PendingWrites;
            var stored = await _rows.ListForNoteAsync(panel.NoteId!.Value, CancellationToken.None);
            Assert.Equal(["b", "a", "c"], stored.Select(quickNote => quickNote.Text));
        });

    [Fact]
    public Task F2_EditsInline_EnterSaves_EscCancelsAsync() => RunPanelAsync(
        noteId => InsertTextsAsync(noteId, "first"),
        async (window, view, panel) =>
        {
            var item = panel.ShownItems[0];
            Assert.True(view.FocusCard(0));

            HeadlessShell.Press(window, PhysicalKey.F2, RawInputModifiers.None);
            await HeadlessShell.SettleUntilAsync(() => window.FocusManager?.GetFocusedElement() is TextBox);
            Assert.True(item.IsEditing);
            window.KeyTextInput("!");
            HeadlessShell.Press(window, PhysicalKey.Enter, RawInputModifiers.None);
            await HeadlessShell.SettleUntilAsync(() => !item.IsEditing);

            Assert.Equal("first!", item.Text);
            Assert.Same(item, FocusedItem(window));

            HeadlessShell.Press(window, PhysicalKey.F2, RawInputModifiers.None);
            await HeadlessShell.SettleUntilAsync(() => window.FocusManager?.GetFocusedElement() is TextBox);
            window.KeyTextInput("lost");
            HeadlessShell.Press(window, PhysicalKey.Escape, RawInputModifiers.None);

            Assert.False(item.IsEditing);
            Assert.Equal("first!", item.Text);
            Assert.Equal("first!", Assert.Single(await _rows.ListForNoteAsync(panel.NoteId!.Value, CancellationToken.None)).Text);
        });

    [Fact]
    public Task DropCardOnCard_ReordersAsync() => RunPanelAsync(
        noteId => InsertTextsAsync(noteId, "a", "b", "c"),
        async (window, view, panel) =>
        {
            var dragged = panel.ShownItems[0];
            view.Cards.ScrollIntoView(2);
            var target = view.Cards.ContainerFromIndex(2)!
                .GetSelfAndVisualDescendants()
                .OfType<Border>()
                .First(border => border.Classes.Contains(QuickNotesPanelView.CARD_CLASS));
            var point = target.TranslatePoint(new Point(target.Bounds.Width / 3, target.Bounds.Height / 2), window)!.Value;
            var data = QuickNotesPanelView.CreateDragData([dragged.Id]);

            window.DragDrop(point, RawDragEventType.DragEnter, data, DragDropEffects.Move, RawInputModifiers.None);
            window.DragDrop(point, RawDragEventType.DragOver, data, DragDropEffects.Move, RawInputModifiers.None);
            window.DragDrop(point, RawDragEventType.Drop, data, DragDropEffects.Move, RawInputModifiers.None);
            await HeadlessShell.SettleUntilAsync(() => panel.ShownItems.IndexOf(dragged) == 2);

            Assert.Equal(["b", "c", "a"], panel.ShownItems.Select(item => item.Text));
            await panel.PendingWrites;
            var stored = await _rows.ListForNoteAsync(panel.NoteId!.Value, CancellationToken.None);
            Assert.Equal(["b", "c", "a"], stored.Select(quickNote => quickNote.Text));
        });

    [Fact]
    public Task FocusedCard_CtrlPStillOpensTheSwitcher_CtrlShiftPPins_EditorCtrlFStillFindsAsync() =>
        HeadlessShell.RunAsync(async (window, viewModel, _) =>
        {
            var tab = viewModel.SelectedTab!;
            viewModel.IsQuickNotesVisible = true;
            await HeadlessShell.SettleUntilAsync(() => viewModel.QuickNotes.NoteId == tab.Id);
            await viewModel.QuickNotes.AddAsync(tab.Id, "jot", CancellationToken.None);
            var item = Assert.Single(viewModel.QuickNotes.ShownItems);
            QuickNotesPanelView? view = null;
            await HeadlessShell.SettleUntilAsync(() =>
                (view = window.GetVisualDescendants().OfType<QuickNotesPanelView>().FirstOrDefault(candidate => candidate.IsEffectivelyVisible)) != null
                && view.FocusCard(0));

            HeadlessShell.Press(window, PhysicalKey.P, RawInputModifiers.Control);
            await HeadlessShell.SettleUntilAsync(() => viewModel.Switcher.IsOpen);
            Assert.False(item.IsPinned);
            HeadlessShell.Press(window, PhysicalKey.Escape, RawInputModifiers.None);
            await HeadlessShell.SettleUntilAsync(() => !viewModel.Switcher.IsOpen);

            Assert.True(view!.FocusCard(0));
            HeadlessShell.Press(window, PhysicalKey.P, RawInputModifiers.Control | RawInputModifiers.Shift);
            await HeadlessShell.SettleUntilAsync(() => item.IsPinned);

            var editor = window.EditorHost;
            editor.Invoke(EditorAction.Focus);
            Dispatcher.UIThread.RunJobs();
            HeadlessShell.Press(window, PhysicalKey.F, RawInputModifiers.Control);
            Assert.True(editor.FindBar.IsVisible);
            Assert.False(viewModel.QuickNotes.IsFiltered);
        });

    [Fact]
    public async Task InsertIntoAHugeFileTab_SaysWhyAsync()
    {
        var path = Path.Combine(Path.GetTempPath(), "notpad-quicknotes-huge-" + Guid.NewGuid().ToString("N") + ".log");
        await WriteLargeTextFileAsync(path);
        try
        {
            await HeadlessShell.RunAsync(async (_, viewModel, _) =>
            {
                await viewModel.OpenFileIntoSelectedTabAsync(path);
                await HeadlessShell.SettleUntilAsync(() => viewModel.SelectedTab is { IsHugeFile: true });
                var tab = viewModel.SelectedTab!;
                await HeadlessShell.SettleUntilAsync(() => viewModel.QuickNotes.NoteId == tab.Id);
                var card = await viewModel.QuickNotes.AddAsync(tab.Id, "jot", CancellationToken.None);
                Assert.NotNull(card);

                await viewModel.QuickNotes.InsertQuickNoteAsync(card.Id);

                Assert.Equal(NoteEditorView.QUICK_NOTE_HUGE_FILE_MESSAGE, viewModel.StatusBar.WarningText);
                Assert.Equal(card.Id, Assert.Single(viewModel.QuickNotes.Items).Id);
            });
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static QuickNoteItemViewModel? FocusedItem(Window window) =>
        (window.FocusManager?.GetFocusedElement() as Control)?.DataContext as QuickNoteItemViewModel;

    /// <summary>Just past the size where a file opens in the huge-file editor; short lines so indexing is quick.</summary>
    private static async Task WriteLargeTextFileAsync(string path)
    {
        var line = new UTF8Encoding(false).GetBytes("a fairly ordinary log line for the huge-file editor\n");
        await using var stream = File.Create(path);
        long written = 0;
        while (written <= AppConstants.LARGE_TEXT_FILE_BYTES)
        {
            await stream.WriteAsync(line);
            written += line.Length;
        }
    }

    /// <summary>A note with quick notes from <paramref name="seed"/>, its panel loaded and shown in a window on the UI thread.</summary>
    private Task RunPanelAsync(Func<Guid, Task> seed, Func<Window, QuickNotesPanelView, QuickNotesPanelViewModel, Task> body) =>
        TestHeadless.Session.Value.Dispatch(
            async () =>
            {
                Note note = new() { Title = "n", Content = string.Empty, CreatedUtc = DateTime.UtcNow, UpdatedUtc = DateTime.UtcNow };
                await _notes.InsertAsync(note, CancellationToken.None);
                await seed(note.Id);

                QuickNotesPanelViewModel panel = new(_rows, new ScriptedDialogs(), _environment.Log);
                await panel.LoadAsync(note.Id, CancellationToken.None);
                QuickNotesPanelView view = new() { DataContext = panel };
                Window window = new() { Width = 320, Height = 600, Content = view };
                window.Show();
                Dispatcher.UIThread.RunJobs();
                try
                {
                    await body(window, view, panel);
                }
                finally
                {
                    window.Close();
                }

                return true;
            },
            CancellationToken.None);

    private async Task InsertTextsAsync(Guid noteId, params string[] texts)
    {
        for (var i = 0; i < texts.Length; i++)
        {
            await _rows.InsertAsync(
                new QuickNote { NoteId = noteId, Text = texts[i], CreatedUtc = DateTime.UtcNow.AddMinutes(i - texts.Length) },
                CancellationToken.None);
        }
    }

    /// <summary>Inserts <paramref name="count"/> quick notes a second apart, in one transaction for speed.</summary>
    private Task InsertManyAsync(Guid noteId, int count)
    {
        var start = DateTime.UtcNow.AddDays(-1);
        return _environment.InsertRowsAsync(
            Enumerable.Range(0, count).Select(i => new QuickNoteEntity
            {
                Id = Guid.NewGuid(),
                NoteId = noteId,
                Text = i.ToString(CultureInfo.InvariantCulture),
                CreatedUtc = start.AddSeconds(i)
            }),
            CancellationToken.None);
    }
}
