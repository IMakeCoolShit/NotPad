using NotPad.Core;
using NotPad.Core.Storage;
using NotPad.Models;
using NotPad.ViewModels;
using Xunit;

namespace NotPad.Tests;

/// <summary>The quick-note box's sending rules: no lost keystrokes, a durable draft, any note as a target, and undo.</summary>
/// <remarks>Each test runs against the real shell off-screen, so the Inbox, the panels and the writer are the real ones.</remarks>
public sealed class QuickCaptureViewModelTests
{
    private const int DRAFT_POLL_ATTEMPTS = 100;
    private const int DRAFT_POLL_MS = 20;

    [Fact]
    public Task TypingDuringASlowCommit_KeepsTheNewTextAsync() =>
        HeadlessShell.RunAsync(async (_, viewModel, services) =>
        {
            GatedWriter writer = new(viewModel);
            using var drafts = NewDrafts(services);
            var capture = Build(viewModel, services, drafts, writer);
            await capture.LoadAsync(CancellationToken.None);

            capture.Text = "first";
            var commit = capture.CommitCommand.ExecuteAsync(null);
            Assert.Equal(string.Empty, capture.Text);
            capture.Text = "second";
            writer.Release();
            await commit;

            Assert.Equal("second", capture.Text);
            Assert.Equal("first\n", await InboxContentAsync(viewModel, services));
        });

    [Fact]
    public Task FailedCommit_PutsTheTextBackBeforeNewTypingAsync() =>
        HeadlessShell.RunAsync(async (_, viewModel, services) =>
        {
            GatedWriter writer = new(viewModel) { Failure = new IOException("disk gone") };
            using var drafts = NewDrafts(services);
            var capture = Build(viewModel, services, drafts, writer);
            await capture.LoadAsync(CancellationToken.None);

            capture.Text = "sent";
            var commit = capture.CommitCommand.ExecuteAsync(null);
            capture.Text = "typed meanwhile";
            writer.Release();
            await commit;

            Assert.Equal("sent\ntyped meanwhile", capture.Text);
            Assert.False(capture.CanUndoLastJot);
            Assert.False(string.IsNullOrEmpty(capture.StatusText));
        });

    [Fact]
    public Task BothTargets_TrimTrailingWhitespaceOnlyAsync() =>
        HeadlessShell.RunAsync(async (_, viewModel, services) =>
        {
            var capture = await viewModel.EnsureQuickCaptureAsync();

            capture.Text = "  indented  \n\n";
            await capture.CommitCommand.ExecuteAsync(null);
            Assert.Equal("  indented\n", await InboxContentAsync(viewModel, services));

            capture.Target = QuickCaptureTarget.CurrentNote;
            capture.Refresh();
            capture.Text = "card text \t\n";
            await capture.CommitCommand.ExecuteAsync(null);

            var tab = viewModel.SelectedTab;
            Assert.NotNull(tab);
            var cards = await services.QuickNoteRows.ListForNoteAsync(tab.Id, CancellationToken.None);
            Assert.Equal("card text", Assert.Single(cards).Text);
        });

    [Fact]
    public Task SavedInboxThatWasNeverPicked_SendsToTheOpenNoteAsync() =>
        HeadlessShell.RunAsync(async (_, viewModel, services) =>
        {
            await viewModel.NotesPreferences.UpdateAsync(preferences =>
            {
                preferences.CaptureTarget = QuickCaptureTarget.Inbox;
                preferences.TargetPicked = false;
            });
            using var drafts = NewDrafts(services);
            var capture = Build(viewModel, services, drafts, viewModel);
            await capture.LoadAsync(CancellationToken.None);

            Assert.Equal(QuickCaptureTarget.CurrentNote, capture.Target);
        });

    [Fact]
    public Task AttachmentAddedWhileShown_AppearsAsATileAsync() =>
        HeadlessShell.RunAsync(async (_, viewModel, services) =>
        {
            var capture = await viewModel.EnsureQuickCaptureAsync();
            capture.Target = QuickCaptureTarget.CurrentNote;
            capture.OnShown();
            Assert.Empty(capture.RecentAttachments);

            var file = Path.Combine(services.Paths.RootDirectory, "linked.txt");
            await File.WriteAllTextAsync(file, "linked", CancellationToken.None);
            var names = await viewModel.Attachments.LinkDroppedPathsAsync([file]);
            Assert.Single(names);

            await HeadlessShell.SettleUntilAsync(() => capture.RecentAttachments.Count == 1);
            Assert.True(capture.ShowRecentAttachments);
            capture.OnHidden();
        });

    [Fact]
    public Task Draft_SavedWhileTypingAndRestoredByANewBoxAsync() =>
        HeadlessShell.RunAsync(async (_, viewModel, services) =>
        {
            using var drafts = NewDrafts(services);
            var capture = Build(viewModel, services, drafts, viewModel);
            await capture.LoadAsync(CancellationToken.None);

            capture.Text = "half a thought";
            await WaitForDraftAsync(services, "half a thought");

            using var laterDrafts = NewDrafts(services);
            var later = Build(viewModel, services, laterDrafts, viewModel);
            await later.LoadAsync(CancellationToken.None);
            Assert.Equal("half a thought", later.Text);
        });

    [Fact]
    public Task Draft_ClearedAfterSendAsync() =>
        HeadlessShell.RunAsync(async (_, viewModel, services) =>
        {
            using var drafts = NewDrafts(services);
            var capture = Build(viewModel, services, drafts, viewModel);
            await capture.LoadAsync(CancellationToken.None);
            capture.Text = "to send";
            await capture.FlushDraftAsync();
            Assert.True(File.Exists(DraftPath(services)));

            await capture.CommitCommand.ExecuteAsync(null);

            Assert.False(File.Exists(DraftPath(services)));
            Assert.Equal(string.Empty, await drafts.LoadAsync(CancellationToken.None));
        });

    [Fact]
    public Task PickedNote_ReceivesTheJotAndBecomesRecentAsync() =>
        HeadlessShell.RunAsync(async (_, viewModel, services) =>
        {
            var target = await services.Notes.CreateWithContentAsync("Groceries", "eggs", openTab: false, CancellationToken.None);
            var capture = await viewModel.EnsureQuickCaptureAsync();

            await PickAsync(capture, "Groceries");
            Assert.Equal(QuickCaptureTarget.Note, capture.Target);
            Assert.Equal("Groceries", capture.TargetTitle);

            capture.Text = "milk";
            await capture.CommitCommand.ExecuteAsync(null);

            var stored = await services.NoteRows.GetAsync(target.Id, CancellationToken.None);
            Assert.NotNull(stored);
            Assert.Equal("eggs\nmilk\n", stored.Content);
            Assert.Equal(target.Id, viewModel.NotesPreferences.Current.RecentTargets[0].NoteId);
            Assert.Equal(target.Id, viewModel.NotesPreferences.Current.TargetNoteId);
            Assert.Equal(QuickCaptureTarget.Note, viewModel.NotesPreferences.Current.CaptureTarget);
        });

    [Fact]
    public Task PickedNoteDeleted_KeepsTheTextAndSaysSoAsync() =>
        HeadlessShell.RunAsync(async (_, viewModel, services) =>
        {
            var target = await services.Notes.CreateWithContentAsync("Doomed", "body", openTab: false, CancellationToken.None);
            var capture = await viewModel.EnsureQuickCaptureAsync();
            await PickAsync(capture, "Doomed");
            await services.Notes.DeleteAsync(target.Id, CancellationToken.None);

            capture.Text = "still here";
            await capture.CommitCommand.ExecuteAsync(null);

            Assert.Equal("still here", capture.Text);
            Assert.False(capture.HasTarget);
            Assert.Contains("gone", capture.StatusText, StringComparison.Ordinal);
            Assert.DoesNotContain(viewModel.NotesPreferences.Current.RecentTargets, recent => recent.NoteId == target.Id);
        });

    [Fact]
    public Task StampSetting_PrefixesAppendedLinesOnlyAsync() =>
        HeadlessShell.RunAsync(async (_, viewModel, services) =>
        {
            var capture = await viewModel.EnsureQuickCaptureAsync();
            await viewModel.NotesPreferences.UpdateAsync(preferences => preferences.StampJots = true, CancellationToken.None);

            capture.Text = "first\n\nsecond";
            await capture.CommitCommand.ExecuteAsync(null);

            var lines = (await InboxContentAsync(viewModel, services)).Split('\n');
            Assert.EndsWith(" first", lines[0], StringComparison.Ordinal);
            Assert.NotEqual("first", lines[0]);
            Assert.Equal(string.Empty, lines[1]);
            Assert.EndsWith(" second", lines[2], StringComparison.Ordinal);

            capture.Target = QuickCaptureTarget.CurrentNote;
            capture.Refresh();
            capture.Text = "card";
            await capture.CommitCommand.ExecuteAsync(null);
            var tab = viewModel.SelectedTab;
            Assert.NotNull(tab);
            var cards = await services.QuickNoteRows.ListForNoteAsync(tab.Id, CancellationToken.None);
            Assert.Equal("card", Assert.Single(cards).Text);
        });

    [Fact]
    public Task UndoLastJot_InboxClosed_RemovesExactlyTheJotAsync() =>
        HeadlessShell.RunAsync(async (_, viewModel, services) =>
        {
            var inboxId = await viewModel.Inbox.GetOrCreateAsync(CancellationToken.None);
            await services.Notes.SaveContentAsync(inboxId, "existing", 0, CancellationToken.None);
            var capture = await viewModel.EnsureQuickCaptureAsync();

            capture.Text = "jot";
            await capture.CommitCommand.ExecuteAsync(null);
            Assert.Equal("existing\njot\n", await InboxContentAsync(viewModel, services));
            Assert.True(capture.CanUndoLastJot);

            await capture.UndoLastJotCommand.ExecuteAsync(null);

            Assert.Equal("existing", await InboxContentAsync(viewModel, services));
            Assert.False(capture.CanUndoLastJot);
            Assert.Equal("jot", capture.Text);
        });

    [Fact]
    public Task UndoLastJot_InboxOpen_RemovesThroughTheBufferAsync() =>
        HeadlessShell.RunAsync(async (_, viewModel, services) =>
        {
            var inboxId = await viewModel.Inbox.GetOrCreateAsync(CancellationToken.None);
            await viewModel.OpenNoteAsync(inboxId);
            var tab = viewModel.OpenTabs.Single(open => open.Id == inboxId);
            var before = tab.GetContentForSave();
            var capture = await viewModel.EnsureQuickCaptureAsync();

            capture.Text = "jot";
            await capture.CommitCommand.ExecuteAsync(null);
            Assert.NotEqual(before, tab.GetContentForSave());

            await capture.UndoLastJotCommand.ExecuteAsync(null);

            Assert.Equal(before, tab.GetContentForSave());
            Assert.Equal("jot", capture.Text);
        });

    [Fact]
    public Task UndoLastJot_AfterAnEdit_RemovesNothingAsync() =>
        HeadlessShell.RunAsync(async (_, viewModel, services) =>
        {
            var capture = await viewModel.EnsureQuickCaptureAsync();
            capture.Text = "jot";
            await capture.CommitCommand.ExecuteAsync(null);
            var inboxId = await viewModel.Inbox.GetOrCreateAsync(CancellationToken.None);
            await viewModel.AppendToNoteAsync(inboxId, "written after", CancellationToken.None);
            var edited = await InboxContentAsync(viewModel, services);

            await capture.UndoLastJotCommand.ExecuteAsync(null);

            Assert.Equal(edited, await InboxContentAsync(viewModel, services));
            Assert.Contains("nothing was removed", capture.StatusText, StringComparison.Ordinal);
            Assert.Equal(string.Empty, capture.Text);
        });

    [Fact]
    public Task UndoLastJot_Card_DeletesOnlyThatCardAsync() =>
        HeadlessShell.RunAsync(async (_, viewModel, services) =>
        {
            var tab = viewModel.SelectedTab;
            Assert.NotNull(tab);
            var earlier = await viewModel.QuickNotes.AddAsync(tab.Id, "earlier", CancellationToken.None);
            Assert.NotNull(earlier);
            var capture = await viewModel.EnsureQuickCaptureAsync();
            capture.Target = QuickCaptureTarget.CurrentNote;
            capture.Refresh();

            capture.Text = "latest";
            await capture.CommitCommand.ExecuteAsync(null);
            await capture.UndoLastJotCommand.ExecuteAsync(null);

            var cards = await services.QuickNoteRows.ListForNoteAsync(tab.Id, CancellationToken.None);
            Assert.Equal(earlier.Id, Assert.Single(cards).Id);
            Assert.Equal("latest", capture.Text);
        });

    [Fact]
    public Task RememberPlacement_PerScreen_KeepsAtMostEightAsync() =>
        HeadlessShell.RunAsync(async (_, viewModel, _) =>
        {
            var capture = await viewModel.EnsureQuickCaptureAsync();

            for (var i = 0; i < 12; i++)
            {
                capture.RememberPlacement(new BoxPlacement { ScreenKey = $"0,0,{i}x1", X = i, Y = i, Width = 500 });
            }

            capture.RememberPlacement(new BoxPlacement { ScreenKey = "0,0,11x1", X = 99, Y = 99, Width = 600 });

            // Each save is a database write behind the store's gate, which takes them in call order, so the last one
            // finishing means all have. A fixed pump raced them under load.
            await capture.LastPlacementSave;

            var placements = viewModel.NotesPreferences.Current.BoxPlacements;
            Assert.Equal(AppConstants.MAX_QUICK_CAPTURE_PLACEMENTS, placements.Count);
            Assert.Equal(99, capture.FindPlacement("0,0,11x1")?.X);
            Assert.Single(placements, placement => placement.ScreenKey == "0,0,11x1");
            Assert.Null(capture.FindPlacement("0,0,0x1"));
        });

    private static QuickNoteDraftStore NewDrafts(AppServices services) => new(services.Paths, services.Log);

    private static string DraftPath(AppServices services) =>
        Path.Combine(services.Paths.RootDirectory, AppConstants.QUICK_NOTE_DRAFT_FILE_NAME);

    [Fact]
    public Task UndoLastJot_ExpiresOnTypingAndOnHideAsync() =>
        HeadlessShell.RunAsync(async (_, viewModel, services) =>
        {
            using var drafts = NewDrafts(services);
            var capture = Build(viewModel, services, drafts, viewModel);
            await capture.LoadAsync(CancellationToken.None);

            capture.Text = "first";
            await capture.CommitCommand.ExecuteAsync(null);
            Assert.True(capture.CanUndoLastJot);
            capture.Text = "moved on";
            Assert.False(capture.CanUndoLastJot);

            capture.Text = "second";
            await capture.CommitCommand.ExecuteAsync(null);
            Assert.True(capture.CanUndoLastJot);
            capture.OnHidden();
            Assert.False(capture.CanUndoLastJot);

            // Nothing was taken back: both jots are still in the Inbox.
            Assert.Equal("first\nsecond\n", await InboxContentAsync(viewModel, services));
        });

    [Fact]
    public Task UndoLastJot_BoxHiddenWhileSending_IsNotArmedAsync() =>
        HeadlessShell.RunAsync(async (_, viewModel, services) =>
        {
            GatedWriter writer = new(viewModel);
            using var drafts = NewDrafts(services);
            var capture = Build(viewModel, services, drafts, writer);
            await capture.LoadAsync(CancellationToken.None);
            capture.OnShown();

            capture.Text = "sent then clicked away";
            var commit = capture.CommitCommand.ExecuteAsync(null);
            capture.OnHidden();
            writer.Release();
            await commit;

            Assert.False(capture.CanUndoLastJot);
            Assert.Equal("sent then clicked away\n", await InboxContentAsync(viewModel, services));
        });

    [Fact]
    public Task UndoLastJot_NoteBusy_KeepsTheUndoForAnotherTryAsync() =>
        HeadlessShell.RunAsync(async (_, viewModel, services) =>
        {
            RefusingUndoWriter writer = new(viewModel);
            using var drafts = NewDrafts(services);
            var capture = Build(viewModel, services, drafts, writer);
            await capture.LoadAsync(CancellationToken.None);

            capture.Text = "jot";
            await capture.CommitCommand.ExecuteAsync(null);
            await capture.UndoLastJotCommand.ExecuteAsync(null);

            Assert.True(capture.CanUndoLastJot);
            await capture.UndoLastJotCommand.ExecuteAsync(null);
            Assert.False(capture.CanUndoLastJot);
            Assert.Equal("jot", capture.Text);
        });

    [Fact]
    public Task UndoLastJot_WithNewTyping_GivesTheJotBackInFrontAsync() =>
        HeadlessShell.RunAsync(async (_, viewModel, services) =>
        {
            GatedWriter writer = new(viewModel);
            using var drafts = NewDrafts(services);
            var capture = Build(viewModel, services, drafts, writer);
            await capture.LoadAsync(CancellationToken.None);

            // Typed while the send was in flight, so the undo is still offered with text in the box.
            capture.Text = "sent";
            var commit = capture.CommitCommand.ExecuteAsync(null);
            capture.Text = "typing";
            writer.Release();
            await commit;
            Assert.True(capture.CanUndoLastJot);

            await capture.UndoLastJotCommand.ExecuteAsync(null);

            Assert.Equal("sent\ntyping", capture.Text);
        });

    [Fact]
    public Task Draft_KeepsTheJotWhileItIsInFlightAsync() =>
        HeadlessShell.RunAsync(async (_, viewModel, services) =>
        {
            GatedWriter writer = new(viewModel);
            using var drafts = NewDrafts(services);
            var capture = Build(viewModel, services, drafts, writer);
            await capture.LoadAsync(CancellationToken.None);

            capture.Text = "in flight";
            var commit = capture.CommitCommand.ExecuteAsync(null);
            capture.Text = "next";
            await capture.FlushDraftAsync();
            Assert.Equal("in flight\nnext", await File.ReadAllTextAsync(DraftPath(services), CancellationToken.None));

            writer.Release();
            await commit;
            await capture.FlushDraftAsync();
            Assert.Equal("next", await File.ReadAllTextAsync(DraftPath(services), CancellationToken.None));
        });

    [Fact]
    public Task Draft_UnreadableDraft_IsNeverReplacedByAnEmptyBoxAsync() =>
        HeadlessShell.RunAsync(async (_, viewModel, services) =>
        {
            // Over the cap, so the load ignores it: the box starts empty but must not delete the only copy.
            var oversized = new string('x', QuickNoteDraftStore.MAX_DRAFT_CHARS + 1);
            await File.WriteAllTextAsync(DraftPath(services), oversized, CancellationToken.None);
            using var drafts = NewDrafts(services);
            var capture = Build(viewModel, services, drafts, viewModel);
            await capture.LoadAsync(CancellationToken.None);
            Assert.Equal(string.Empty, capture.Text);

            capture.OnHidden();
            await capture.FlushDraftAsync();

            Assert.Equal(oversized.Length, (await File.ReadAllTextAsync(DraftPath(services), CancellationToken.None)).Length);
        });

    [Fact]
    public Task Load_DraftGoesInFrontOfTextAlreadyTypedAsync() =>
        HeadlessShell.RunAsync(async (_, viewModel, services) =>
        {
            using var drafts = NewDrafts(services);
            await drafts.SaveAsync("saved", CancellationToken.None);
            var capture = Build(viewModel, services, drafts, viewModel);

            capture.Text = "typed";
            await capture.LoadAsync(CancellationToken.None);

            Assert.Equal("saved\ntyped", capture.Text);
        });

    [Fact]
    public Task DroppedTile_SentToInboxWithTheSameName_LinksItsOwnRenamedCopyAsync() =>
        HeadlessShell.RunAsync(async (_, viewModel, services) =>
        {
            var capture = await viewModel.EnsureQuickCaptureAsync();
            capture.Target = QuickCaptureTarget.Inbox;
            capture.Refresh();
            var tile = await AddTileAsync(viewModel, services, "mine");
            var inboxId = await viewModel.Inbox.GetOrCreateAsync(CancellationToken.None);
            var older = await services.Attachments.LinkFileAsync(inboxId, WriteFile(services, "theirs"), CancellationToken.None);
            Assert.Equal(tile.DisplayName, older.DisplayName);

            var names = capture.LinkDroppedAttachments([tile.Id]);
            capture.Text = "see [" + Assert.Single(names) + "]";
            await capture.CommitCommand.ExecuteAsync(null);

            var copy = Assert.Single(await services.AttachmentRows.ListForNoteAsync(inboxId, CancellationToken.None), row => row.Id != older.Id);
            Assert.Equal("shot (2).txt", copy.DisplayName);
            Assert.Equal(Path.Combine(services.Paths.RootDirectory, "mine", "shot.txt"), copy.LinkedPath);
            Assert.Equal("see [shot (2).txt]\n", await InboxContentAsync(viewModel, services));
        });

    [Fact]
    public Task TargetChangedAfterTheDrop_CopiesToWhereTheJotLandsAsync() =>
        HeadlessShell.RunAsync(async (_, viewModel, services) =>
        {
            var capture = await viewModel.EnsureQuickCaptureAsync();
            capture.Target = QuickCaptureTarget.CurrentNote;
            capture.Refresh();
            var tile = await AddTileAsync(viewModel, services, "mine");

            capture.Text = "[" + Assert.Single(capture.LinkDroppedAttachments([tile.Id])) + "]";
            capture.Target = QuickCaptureTarget.Inbox;
            capture.Refresh();
            await capture.CommitCommand.ExecuteAsync(null);

            var inboxId = await viewModel.Inbox.GetOrCreateAsync(CancellationToken.None);
            var copy = Assert.Single(await services.AttachmentRows.ListForNoteAsync(inboxId, CancellationToken.None));
            Assert.Equal(tile.DisplayName, copy.DisplayName);
            Assert.Equal("[" + tile.DisplayName + "]\n", await InboxContentAsync(viewModel, services));
            Assert.Single(viewModel.Attachments.Items);
        });

    [Fact]
    public Task SameTileDroppedTwice_SendsOneCopyAsync() =>
        HeadlessShell.RunAsync(async (_, viewModel, services) =>
        {
            var capture = await viewModel.EnsureQuickCaptureAsync();
            capture.Target = QuickCaptureTarget.Inbox;
            capture.Refresh();
            var tile = await AddTileAsync(viewModel, services, "mine");

            var first = Assert.Single(capture.LinkDroppedAttachments([tile.Id]));
            var second = Assert.Single(capture.LinkDroppedAttachments([tile.Id]));
            capture.Text = "[" + first + "] and [" + second + "]";
            await capture.CommitCommand.ExecuteAsync(null);

            var inboxId = await viewModel.Inbox.GetOrCreateAsync(CancellationToken.None);
            Assert.Single(await services.AttachmentRows.ListForNoteAsync(inboxId, CancellationToken.None));
        });

    [Fact]
    public Task DroppedTileSentToInbox_UpdatesTheInboxBadgeAsync() =>
        HeadlessShell.RunAsync(async (_, viewModel, services) =>
        {
            var capture = await viewModel.EnsureQuickCaptureAsync();
            capture.Target = QuickCaptureTarget.Inbox;
            capture.Refresh();
            capture.Text = "first";
            await capture.CommitCommand.ExecuteAsync(null);
            var inboxId = await viewModel.Inbox.GetOrCreateAsync(CancellationToken.None);
            await HeadlessShell.SettleUntilAsync(() => viewModel.Notes.Any(row => row.Id == inboxId));
            var row = viewModel.Notes.Single(note => note.Id == inboxId);
            Assert.Equal(0, row.AttachmentCount);

            var tile = await AddTileAsync(viewModel, services, "mine");
            capture.Text = "[" + Assert.Single(capture.LinkDroppedAttachments([tile.Id])) + "]";
            await capture.CommitCommand.ExecuteAsync(null);

            Assert.Equal(1, row.AttachmentCount);
        });

    /// <summary>Links <c>shot.txt</c> from <paramref name="folder"/> to the open note, as a tile in the panel.</summary>
    private static async Task<AttachmentItemViewModel> AddTileAsync(MainWindowViewModel viewModel, AppServices services, string folder)
    {
        var names = await viewModel.Attachments.LinkDroppedPathsAsync([WriteFile(services, folder)]);
        var name = Assert.Single(names);
        return viewModel.Attachments.Items.Single(item => item.DisplayName == name);
    }

    private static string WriteFile(AppServices services, string folder)
    {
        var directory = Path.Combine(services.Paths.RootDirectory, folder);
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "shot.txt");
        File.WriteAllText(path, folder);
        return path;
    }

    private static QuickCaptureViewModel Build(MainWindowViewModel viewModel, AppServices services, QuickNoteDraftStore drafts, INoteWriter writer) =>
        new(
            viewModel.QuickNotes,
            viewModel.Attachments,
            () => viewModel.SelectedTab,
            writer,
            viewModel.Inbox,
            viewModel.NotesPreferences,
            drafts,
            viewModel.CreateNotePicker(),
            _ => { },
            services.Dialogs,
            services.Log);

    private static async Task<string> InboxContentAsync(MainWindowViewModel viewModel, AppServices services)
    {
        var inboxId = await viewModel.Inbox.GetOrCreateAsync(CancellationToken.None);
        if (viewModel.FindOpenTab(inboxId) is { } tab)
        {
            return tab.GetContentForSave();
        }

        var note = await services.NoteRows.GetAsync(inboxId, CancellationToken.None);
        Assert.NotNull(note);
        return note.Content;
    }

    private static async Task PickAsync(QuickCaptureViewModel capture, string title)
    {
        await capture.OpenPickerCommand.ExecuteAsync(null);
        capture.Picker.Query = title;
        await capture.Picker.PickSelectedCommand.ExecuteAsync(null);
        await HeadlessShell.SettleUntilAsync(() => capture.Target == QuickCaptureTarget.Note);
    }

    private static async Task WaitForDraftAsync(AppServices services, string expected)
    {
        for (var attempt = 0; attempt < DRAFT_POLL_ATTEMPTS; attempt++)
        {
            await HeadlessShell.PumpAsync(DRAFT_POLL_MS);
            var path = DraftPath(services);
            if (File.Exists(path) && await File.ReadAllTextAsync(path, CancellationToken.None) == expected)
            {
                return;
            }
        }

        Assert.Fail("The draft was not written.");
    }

    /// <summary>The real writer, except that the first undo finds the note busy, as a tab still loading does.</summary>
    private sealed class RefusingUndoWriter(INoteWriter inner) : INoteWriter
    {
        private bool _refused;

        public Task<NoteAppendReceipt> AppendToNoteAsync(Guid noteId, string text, CancellationToken cancellationToken = default) =>
            inner.AppendToNoteAsync(noteId, text, cancellationToken);

        public Task<JotUndoOutcome> RemoveAppendedAsync(Guid noteId, string appended, CancellationToken cancellationToken = default)
        {
            if (!_refused)
            {
                _refused = true;
                return Task.FromResult(JotUndoOutcome.NotWritable);
            }

            return inner.RemoveAppendedAsync(noteId, appended, cancellationToken);
        }

        public NoteTabViewModel? FindOpenTab(Guid noteId) => inner.FindOpenTab(noteId);
    }

    /// <summary>The real writer, held at the gate until the test releases it, and optionally failing then.</summary>
    private sealed class GatedWriter(INoteWriter inner) : INoteWriter
    {
        private readonly TaskCompletionSource _gate = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Exception? Failure { get; init; }

        public void Release() => _gate.TrySetResult();

        public async Task<NoteAppendReceipt> AppendToNoteAsync(Guid noteId, string text, CancellationToken cancellationToken = default)
        {
            await _gate.Task;
            if (Failure != null)
            {
                throw Failure;
            }

            return await inner.AppendToNoteAsync(noteId, text, cancellationToken);
        }

        public Task<JotUndoOutcome> RemoveAppendedAsync(Guid noteId, string appended, CancellationToken cancellationToken = default) =>
            inner.RemoveAppendedAsync(noteId, appended, cancellationToken);

        public NoteTabViewModel? FindOpenTab(Guid noteId) => inner.FindOpenTab(noteId);
    }
}
