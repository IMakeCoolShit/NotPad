using System.Text;
using NotPad.Core.Models;

namespace NotPad.Core.Services;

/// <summary>The note use cases, sitting above the repository.</summary>
/// <remarks>
/// <para>
/// <b>Closing a tab is not deleting.</b> <see cref="CloseTabAsync"/> sets <c>is_open = 0</c> and
/// nothing else; the note stays in the side panel forever.
/// <see cref="DeleteAsync"/> is the only method in the entire application that removes a note,
/// and it is reachable only from an explicit context-menu action behind a confirmation. That
/// separation is what makes "data is persisted unless deleted from the UI" a property of the
/// code rather than a promise.
/// </para>
/// <para>
/// Because a note is written to the database the instant it is created, there is no
/// "unsaved changes" state for a note. The classic prompt applies only to a note bound to a
/// disk file whose buffer has diverged from what is on that disk.
/// </para>
/// </remarks>
internal interface INoteService
{
    /// <summary>Creates and persists an empty note. It exists in the database before this returns.</summary>
    public Task<Note> CreateAsync(
        string? title = null,
        string languageId = AppConstants.DEFAULT_LANGUAGE_ID,
        CancellationToken cancellationToken = default);

    /// <summary>Opens a disk file as a new note, detecting its encoding and its language.</summary>
    /// <exception cref="IOException">The file could not be read.</exception>
    /// <exception cref="InvalidOperationException">The file is larger than the editor will open.</exception>
    public Task<Note> CreateFromFileAsync(string path, CancellationToken cancellationToken = default);

    /// <summary>
    /// The note already bound to <paramref name="path"/>, or null when there is none.
    /// </summary>
    /// <remarks>
    /// Call this before <see cref="CreateFromFileAsync"/>. Reopening a file used to create a
    /// second note every time, so the screenshots attached to it last week stayed on a row the
    /// user was no longer looking at, and two rows shared one <c>linked_file_path</c> — after
    /// which saving from either tab silently overwrote the other's work in the user's own file.
    /// The path is resolved with <c>Path.GetFullPath</c> here, so a relative argument from a file
    /// association matches the absolute one a restored tab holds.
    /// </remarks>
    public Task<Note?> FindByLinkedPathAsync(string path, CancellationToken cancellationToken = default);

    /// <summary>Refreshes an existing note from its file on disk and rebinds it to that path.</summary>
    /// <remarks>
    /// The other half of <see cref="FindByLinkedPathAsync"/>: reopening a file should show what
    /// the file says now, not what it said when the note was created, while keeping the note's id
    /// and therefore its attachments. The file holds no line functions, so the stored ones are carried over to the disk
    /// text by line text (see <c>LineFunctionRemap</c>); the returned note carries the result.
    /// </remarks>
    public Task<Note> ReloadFromFileAsync(Guid id, string path, CancellationToken cancellationToken = default);

    /// <summary>The notes whose tabs were open when the app last closed, in tab order.</summary>
    public Task<IReadOnlyList<Note>> RestoreOpenTabsAsync(CancellationToken cancellationToken = default);

    /// <summary>Summaries for the side panel; a term matches titles and bodies. A null or blank term returns everything, bounded.</summary>
    public Task<IReadOnlyList<NoteSummary>> SearchAsync(string? term, CancellationToken cancellationToken = default);

    /// <summary>One page of summaries, starting at <paramref name="offset"/>.</summary>
    /// <remarks>
    /// The side panel is capped at <see cref="AppConstants.NOTE_LIST_PAGE_SIZE"/> rows and had no
    /// second page, so the 201st note was unreachable from the UI — including unreachable to
    /// delete, because the delete command only exists on a row the panel never created. Paired
    /// with <see cref="CountNotesAsync(string?, CancellationToken)"/> this is what a "load more" affordance needs.
    /// </remarks>
    public Task<IReadOnlyList<NoteSummary>> SearchPageAsync(string? term, int offset, CancellationToken cancellationToken = default);

    /// <summary>How many notes match, ignoring the page size. For "showing 200 of N".</summary>
    public Task<int> CountNotesAsync(string? term, CancellationToken cancellationToken = default);

    /// <summary>As <see cref="SearchPageAsync(string?, int, CancellationToken)"/>, limited to one scope.</summary>
    /// <exception cref="ArgumentException">A folder scope without a folder id.</exception>
    public Task<IReadOnlyList<NoteSummary>> SearchPageAsync(
        string? term, NoteListScope scope, int offset, CancellationToken cancellationToken = default);

    /// <summary>As <see cref="CountNotesAsync(string?, CancellationToken)"/>, limited to one scope.</summary>
    /// <exception cref="ArgumentException">A folder scope without a folder id.</exception>
    public Task<int> CountNotesAsync(string? term, NoteListScope scope, CancellationToken cancellationToken = default);

    /// <summary>
    /// Creates an empty note, filed in <paramref name="folderId"/> when given. A folder deleted meanwhile leaves the
    /// note unfiled rather than failing; the returned note's <see cref="Note.FolderId"/> says where it landed.
    /// </summary>
    public Task<Note> CreateInFolderAsync(Guid? folderId, CancellationToken cancellationToken = default);

    /// <summary>
    /// The autosave path, writing unconditionally. Prefer the overload that states an expectation.
    /// Also maintains an automatic title; the result's <see cref="SaveContentResult.Title"/> is the stored one.
    /// </summary>
    /// <remarks>
    /// <para>
    /// This overload exists for the caller that genuinely has no prior timestamp to state — the
    /// first flush of a note this process just created. Using it anywhere else reintroduces the
    /// lost update: two copies of the application can hold a live autosave timer over one row,
    /// and an unconditional write means the second one silently replaces the first one's text.
    /// </para>
    /// <para>
    /// Leaves the stored line functions as they are: a writer that knows nothing about them must not erase them, and
    /// a reader puts them back on their lines by their per-line hash.
    /// </para>
    /// </remarks>
    public Task<SaveContentResult> SaveContentAsync(
        Guid id, string content, int caretOffset, CancellationToken cancellationToken = default);

    /// <summary>
    /// The autosave path. Writes the body, the caret and, while the note follows its first line, the
    /// title derived from it, and only if the row still carries <paramref name="expectedUpdatedUtc"/>.
    /// The result's <see cref="SaveContentResult.Title"/> is the stored title.
    /// </summary>
    /// <remarks>
    /// Check <see cref="SaveContentResult.Applied"/>. False is not an error: the buffer has been
    /// written to <see cref="SaveContentResult.ConflictFilePath"/> and the result carries the
    /// winner's timestamp, which the caller should adopt so its next save succeeds. Leaves the stored line
    /// functions as they are.
    /// </remarks>
    public Task<SaveContentResult> SaveContentAsync(
        Guid id, string content, int caretOffset, DateTime expectedUpdatedUtc, CancellationToken cancellationToken = default);

    /// <summary>The tab's autosave: text and line functions in one conditional write.</summary>
    /// <remarks>
    /// As the overload without <paramref name="lineFunctions"/>, and replaces the stored functions in the same statement,
    /// so a lost race writes neither. A change to functions alone still bumps <c>updated_utc</c> but keeps no version.
    /// Conflict files hold the text only: functions are not text.
    /// </remarks>
    /// <param name="lineFunctions">The functions encoded for <paramref name="content"/> (see <c>LineFunctionCodec</c>), or null for none.</param>
    public Task<SaveContentResult> SaveContentAsync(
        Guid id,
        string content,
        int caretOffset,
        DateTime expectedUpdatedUtc,
        string? lineFunctions,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Fixes the title: the note stops following its first line. A blank title restores the automatic title.
    /// </summary>
    /// <exception cref="InvalidOperationException">There is no note with that id.</exception>
    public Task RenameAsync(Guid id, string title, CancellationToken cancellationToken = default);

    /// <summary>Renames, stating the timestamp the caller last saw. See <see cref="RenameResult.ExpectationHeld"/>.</summary>
    /// <exception cref="InvalidOperationException">There is no note with that id.</exception>
    public Task<RenameResult> RenameAsync(
        Guid id, string title, DateTime expectedUpdatedUtc, CancellationToken cancellationToken = default);

    /// <exception cref="InvalidOperationException">There is no note with that id.</exception>
    public Task SetLanguageAsync(Guid id, string languageId, CancellationToken cancellationToken = default);

    /// <exception cref="InvalidOperationException">There is no note with that id.</exception>
    public Task SetWordWrapAsync(Guid id, bool wordWrap, CancellationToken cancellationToken = default);

    /// <summary>Writes the per-note spell-check switch and bumps <c>updated_utc</c>, like word wrap.</summary>
    /// <exception cref="InvalidOperationException">There is no note with that id.</exception>
    public Task SetSpellCheckAsync(Guid id, bool enabled, CancellationToken cancellationToken = default);

    /// <summary>Stores the collapsed regions of a note, so they come back after a restart.</summary>
    /// <exception cref="InvalidOperationException">There is no note with that id.</exception>
    public Task SetFoldsAsync(Guid id, string? folds, CancellationToken cancellationToken = default);

    /// <summary>Stores the styles of a note: which ranges are bold, italic, headings and so on.</summary>
    /// <exception cref="InvalidOperationException">There is no note with that id.</exception>
    public Task SetFormattingAsync(Guid id, string? formatting, CancellationToken cancellationToken = default);

    /// <summary>Sets <c>is_open = 0</c>. Deletes nothing.</summary>
    public Task CloseTabAsync(Guid id, CancellationToken cancellationToken = default);

    /// <summary>Reopens a closed note as the last tab.</summary>
    public Task ReopenTabAsync(Guid id, CancellationToken cancellationToken = default);

    public Task PersistTabOrderAsync(IReadOnlyList<Guid> orderedIds, CancellationToken cancellationToken = default);

    /// <summary>
    /// Writes the buffer to a disk file and binds the note to it. Used by both Save and Save-As.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The database copy is untouched if the write fails, so a read-only or vanished target
    /// costs the user an error dialog rather than their text.
    /// </para>
    /// <para>
    /// <b>This also renames the note to the file's name</b>, because a note bound to
    /// <c>bug-123.txt</c> and titled "Untitled" is a note the user cannot find again. The caller
    /// must refresh the tab header and the side panel afterwards, or the two disagree until the
    /// next restart. The stored caret offset is deliberately left alone: the last autosave already
    /// recorded the live one, and saving to a file does not move it.
    /// </para>
    /// </remarks>
    /// <exception cref="InvalidOperationException">There is no note with that id.</exception>
    /// <summary>
    /// Writes a file-backed note straight from its document into the file and records the save,
    /// keeping no copy of the text in the database.
    /// </summary>
    public Task SaveStreamedToFileAsync(
        Guid id, string path, Action<TextWriter> write, Encoding encoding, CancellationToken cancellationToken = default);

    public Task SaveToFileAsync(
        Guid id, string path, string content, Encoding encoding, CancellationToken cancellationToken = default);

    /// <summary>
    /// As the overload without <paramref name="lineFunctions"/>, and stores those functions (encoded for
    /// <paramref name="content"/>, null for none) with the text in the same write, so the row never holds the new text
    /// with functions encoded for the old one. The file gets the text only.
    /// </summary>
    public Task SaveToFileAsync(
        Guid id, string path, string content, string? lineFunctions, Encoding encoding, CancellationToken cancellationToken = default);

    /// <summary>
    /// The destructive operation: removes the note, its attachment rows and its attachment files.
    /// </summary>
    public Task DeleteAsync(Guid id, CancellationToken cancellationToken = default);

    /// <summary>
    /// Writes a buffer the database could not take, when there will be no later retry (shutdown), to
    /// <c>conflicts/</c>. Returns the path, or null when even that failed.
    /// </summary>
    public Task<string?> SaveUnsavedCopyAsync(Guid id, string content, CancellationToken cancellationToken = default);

    /// <summary>
    /// Appends <paramref name="text"/> as typed, in one SQL statement: after a line break when the note does not end
    /// with one, and always ending with one so the next jot starts on its own line.
    /// </summary>
    /// <remarks>
    /// For a note that is <b>not</b> open in a tab; an open tab appends through its own buffer instead, or its next
    /// autosave would conflict with this write. A missing note is reported, not thrown.
    /// </remarks>
    /// <exception cref="ArgumentException"><paramref name="text"/> is blank.</exception>
    /// <exception cref="InvalidOperationException">The note is bound to a file.</exception>
    public Task<AppendResult> AppendAsync(Guid id, string text, CancellationToken cancellationToken = default);

    /// <summary>
    /// Removes <paramref name="trailing"/> from the end of the note only when the body still ends with exactly that text,
    /// keeping the previous body as a version. For a note not open in a tab.
    /// </summary>
    /// <remarks>
    /// A body that no longer ends with it is <see cref="RewriteOutcome.Stale"/> and nothing is written. So is a note written
    /// since <paramref name="expectedUpdatedUtc"/>, when given (the time the append itself produced): "ends with" alone would
    /// accept a last line the user edited back into the same text, or take an identical later jot instead. Refusals are
    /// those of <see cref="TryRewriteAsync(Guid, string, DateTime, NoteVersionReason, CancellationToken)"/>
    /// (<see cref="RewriteOutcome.LinkedFile"/>, <see cref="RewriteOutcome.TooLargeToKeep"/>). Line functions on the lines
    /// that stay are kept; those of the removed lines go.
    /// </remarks>
    /// <exception cref="ArgumentException"><paramref name="trailing"/> is empty.</exception>
    public Task<RewriteResult> RemoveTrailingTextAsync(
        Guid id,
        string trailing,
        DateTime? expectedUpdatedUtc,
        CancellationToken cancellationToken = default);

    /// <summary>The most recently updated note titled exactly <paramref name="title"/> (ignoring case), or null.</summary>
    public Task<Note?> FindByTitleAsync(string title, CancellationToken cancellationToken = default);

    /// <summary>Notes whose title starts with <see cref="AppConstants.TEMPLATE_TITLE_PREFIX"/>, in title order, capped.</summary>
    public Task<IReadOnlyList<NoteSummary>> ListTemplatesAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Creates a note holding <paramref name="content"/>. A non-blank <paramref name="title"/> is pinned; otherwise the
    /// title follows the first line. Indexed before it returns.
    /// </summary>
    public Task<Note> CreateWithContentAsync(string? title, string content, bool openTab, CancellationToken cancellationToken = default);

    /// <summary>As the overload without <paramref name="lineFunctions"/>, with those functions stored for <paramref name="content"/> (null for none).</summary>
    public Task<Note> CreateWithContentAsync(
        string? title, string content, string? lineFunctions, bool openTab, CancellationToken cancellationToken = default);

    /// <summary>The note's kept versions, newest first, without their text.</summary>
    public Task<IReadOnlyList<NoteVersionSummary>> ListVersionsAsync(Guid id, CancellationToken cancellationToken = default);

    public Task<NoteVersion?> GetVersionAsync(Guid versionId, CancellationToken cancellationToken = default);

    /// <summary>
    /// The primitive for every whole-body overwrite the user did not type: writes <paramref name="content"/> only if the
    /// row still carries <paramref name="expectedUpdatedUtc"/>, keeping the previous body as a version first.
    /// </summary>
    /// <remarks>
    /// Keeps the stored caret (clamped), re-indexes, and <b>never writes a conflict file</b>: a
    /// <see cref="RewriteOutcome.Stale"/> result means the caller should re-read and decide.
    /// <para>
    /// Refuses, writing nothing, a note bound to a file (<see cref="RewriteOutcome.LinkedFile"/>: the file would
    /// silently diverge) and a body too large to keep as a version (<see cref="RewriteOutcome.TooLargeToKeep"/>: it
    /// could not be recovered). Every caller below goes through here, so each can return either.
    /// </para>
    /// <para>
    /// This overload leaves the stored line functions as they are (a reader re-checks them by line hash); callers in this
    /// app that know the new functions use the overload that takes them.
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentException"><paramref name="expectedUpdatedUtc"/> is default.</exception>
    public Task<RewriteResult> TryRewriteAsync(
        Guid id, string content, DateTime expectedUpdatedUtc, NoteVersionReason reason, CancellationToken cancellationToken = default);

    /// <summary>
    /// As the other overload, and replaces the stored line functions with <paramref name="lineFunctions"/> (encoded for
    /// <paramref name="content"/>, null for none) in the same conditional write.
    /// </summary>
    /// <exception cref="ArgumentException"><paramref name="expectedUpdatedUtc"/> is default.</exception>
    public Task<RewriteResult> TryRewriteAsync(
        Guid id,
        string content,
        string? lineFunctions,
        DateTime expectedUpdatedUtc,
        NoteVersionReason reason,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Stores <paramref name="lineFunctions"/> (encoded for <paramref name="content"/>, null for none) without touching the
    /// text, only while the row still holds <paramref name="content"/> at <paramref name="expectedUpdatedUtc"/>.
    /// </summary>
    /// <remarks>
    /// For a tab whose only pending change is to functions, and for the rebuilt value after an outside write. Losing the
    /// race is not a conflict: no conflict file is written and no version kept; the caller reloads the row and merges.
    /// </remarks>
    /// <returns>The new <c>updated_utc</c>, or null when another writer changed the row first.</returns>
    public Task<DateTime?> TrySaveLineFunctionsAsync(
        Guid id, string content, string? lineFunctions, DateTime expectedUpdatedUtc, CancellationToken cancellationToken = default);

    /// <summary>Replaces the note's text and line functions with a kept version, keeping the current text as a version first.</summary>
    /// <remarks>
    /// When the note already holds exactly that text and equivalent functions, returns
    /// <see cref="RewriteOutcome.NothingToChange"/> and writes nothing. A version kept before functions existed restores
    /// with none. Restoring functions alone still keeps the current text and functions as a version first.
    /// </remarks>
    /// <exception cref="InvalidOperationException">The version does not exist or belongs to another note.</exception>
    public Task<RewriteResult> RestoreVersionAsync(
        Guid id, Guid versionId, DateTime expectedUpdatedUtc, CancellationToken cancellationToken = default);
}
