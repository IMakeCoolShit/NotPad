using NotPad.Core.Models;

namespace NotPad.Core.Data;

/// <summary>Every statement the application runs against the <c>notes</c> table.</summary>
/// <remarks>
/// Autosave writes only the body, caret and (while <c>title_is_auto</c> and unlinked) the derived title; each metadata
/// setter writes one column. Rewriting the whole row would let a rename or setting change racing a keystroke silently
/// revert. <c>is_open</c> and <c>tab_order</c> have exactly two writers, <see cref="SetOpenStateAsync"/> and
/// <see cref="ReorderTabsAsync"/>. Every list query is bounded.
/// </remarks>
internal interface INoteRepository
{
    public Task<Note?> GetAsync(Guid id, CancellationToken cancellationToken = default);

    /// <summary>True when the row is still there. Cheaper than <see cref="GetAsync"/> and says so.</summary>
    /// <remarks>
    /// Used before writing an attachment row for a note whose id was captured minutes earlier —
    /// at the start of a recording, for instance. With <c>foreign_keys = ON</c> a deleted parent
    /// turns that insert into a constraint violation, and the caller would rather say where the
    /// recording is than hand the user a generic failure.
    /// </remarks>
    public Task<bool> ExistsAsync(Guid id, CancellationToken cancellationToken = default);

    /// <summary>
    /// The most recently updated note bound to <paramref name="linkedFilePath"/>, or null.
    /// </summary>
    /// <remarks>
    /// Lets reopening a file reuse its note (and its attachments) instead of creating another. The
    /// path is compared exactly, except that case is ignored on Windows (ASCII only, as SQLite's
    /// NOCASE folds); every caller passes <c>Path.GetFullPath</c>.
    /// </remarks>
    public Task<Note?> FindByLinkedPathAsync(string linkedFilePath, CancellationToken cancellationToken = default);

    /// <summary>Body-free projections for the side panel, newest first; under a term, title matches first, then body matches with a snippet.</summary>
    public Task<IReadOnlyList<NoteSummary>> ListSummariesAsync(string? searchTerm, int limit, int offset, CancellationToken cancellationToken = default);

    /// <summary>As <see cref="ListSummariesAsync(string?, int, int, CancellationToken)"/>, limited to one scope.</summary>
    /// <exception cref="ArgumentException">A folder scope without a folder id.</exception>
    public Task<IReadOnlyList<NoteSummary>> ListSummariesAsync(
        string? searchTerm, NoteListScope scope, int limit, int offset, CancellationToken cancellationToken = default);

    public Task<int> CountAsync(string? searchTerm, CancellationToken cancellationToken = default);

    /// <summary>Notes in the scope matching the term, or all notes in the scope with no term.</summary>
    /// <exception cref="ArgumentException">A folder scope without a folder id.</exception>
    public Task<int> CountAsync(string? searchTerm, NoteListScope scope, CancellationToken cancellationToken = default);

    /// <summary>
    /// Files the note in a folder, or unfiles it with null. Leaves <c>updated_utc</c> and the body alone. False when
    /// the note or the folder does not exist.
    /// </summary>
    public Task<bool> SetFolderAsync(Guid id, Guid? folderId, CancellationToken cancellationToken = default);

    /// <summary>Notes titled exactly <paramref name="title"/>, ignoring case, newest first.</summary>
    public Task<IReadOnlyList<NoteSummary>> FindByTitleAsync(string title, int limit, CancellationToken cancellationToken = default);

    /// <summary>Notes whose title starts with <paramref name="prefix"/>, ignoring case, in title order. Used for templates.</summary>
    public Task<IReadOnlyList<NoteSummary>> ListByTitlePrefixAsync(string prefix, int limit, CancellationToken cancellationToken = default);

    /// <summary>The stored title alone, or null when the row is gone.</summary>
    public Task<string?> GetTitleAsync(Guid id, CancellationToken cancellationToken = default);

    /// <summary>Full notes for the tabs that were open when the app last closed, in tab order.</summary>
    public Task<IReadOnlyList<Note>> ListOpenTabsAsync(CancellationToken cancellationToken = default);

    /// <summary>The folder of each of <paramref name="noteIds"/> that still exists, keyed by note id; null for an unfiled note.</summary>
    /// <remarks>Read from a covering index, never the bodies, so the shell can re-read its tabs' folders on every external change.</remarks>
    public Task<IReadOnlyDictionary<Guid, Guid?>> ListFoldersAsync(IReadOnlyCollection<Guid> noteIds, CancellationToken cancellationToken = default);

    /// <summary>One past the highest <c>tab_order</c> among open notes.</summary>
    /// <remarks>
    /// A single indexed aggregate, because the alternative — reading every open note and taking
    /// the maximum — loaded every open note's entire body to compute one integer, on every new
    /// note, every file open and every reopened tab. It was measured at 129 ms against 0.46 ms,
    /// and it was also wrong: a truncated list gave a maximum that collided with tabs past the cap.
    /// </remarks>
    public Task<int> GetNextTabOrderAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// The row's <c>updated_utc</c>, or null when the row is gone.
    /// </summary>
    /// <remarks>
    /// Read after a failed optimistic update, so the caller can adopt the winner's timestamp and
    /// have its next save succeed. Without it a losing writer would conflict on every subsequent
    /// tick and write a conflict file each time.
    /// </remarks>
    public Task<DateTime?> GetUpdatedUtcAsync(Guid id, CancellationToken cancellationToken = default);

    /// <summary>The note's tab state without its body, or null when the row is gone.</summary>
    /// <remarks>
    /// Closing and reopening a tab both need only these two columns. Reading the whole note to
    /// get them meant a 64 MB body was pulled out of SQLite and turned into a 128 MB string to
    /// learn one integer and one boolean.
    /// </remarks>
    public Task<NoteTabState?> GetTabStateAsync(Guid id, CancellationToken cancellationToken = default);

    /// <summary>The first <paramref name="maxChars"/> characters of the body and the bound file, or null when the row is gone.</summary>
    /// <remarks>Enough to choose a title without pulling a large body out of SQLite.</remarks>
    public Task<NoteTitleSource?> GetTitleSourceAsync(Guid id, int maxChars, CancellationToken cancellationToken = default);

    /// <summary>The body's length and whether the note is bound to a file, or null when the row is gone.</summary>
    /// <remarks>Lets a store-side rewrite refuse before it writes, without pulling a large body out of SQLite.</remarks>
    public Task<NoteRewriteGuard?> GetRewriteGuardAsync(Guid id, CancellationToken cancellationToken = default);

    public Task InsertAsync(Note note, CancellationToken cancellationToken = default);

    /// <summary>Writes the title, <c>title_is_auto</c> and <c>updated_utc</c> whenever the row exists.</summary>
    /// <remarks>
    /// The outcome says whether the row still carried <paramref name="expectedUpdatedUtc"/> when it was written.
    /// Pass <c>default</c> to write unconditionally; the outcome is then <see cref="TitleWriteOutcome.Written"/>
    /// or <see cref="TitleWriteOutcome.NoteMissing"/>.
    /// </remarks>
    public Task<TitleWriteOutcome> SetTitleAsync(
        Guid id,
        string title,
        bool isAutomatic,
        DateTime expectedUpdatedUtc,
        DateTime updatedUtc,
        CancellationToken cancellationToken = default);

    /// <summary>Writes the language and <c>updated_utc</c>. Returns the rows affected.</summary>
    public Task<int> SetLanguageAsync(Guid id, string languageId, DateTime updatedUtc, CancellationToken cancellationToken = default);

    /// <summary>Writes the word-wrap flag and <c>updated_utc</c>. Returns the rows affected.</summary>
    public Task<int> SetWordWrapAsync(Guid id, bool wordWrap, DateTime updatedUtc, CancellationToken cancellationToken = default);

    /// <summary>Writes the per-note spell-check flag and <c>updated_utc</c>. Returns the rows affected.</summary>
    public Task<int> SetSpellCheckAsync(Guid id, bool spellCheck, DateTime updatedUtc, CancellationToken cancellationToken = default);

    /// <summary>Writes the collapsed-region state and <c>updated_utc</c>. Returns the rows affected.</summary>
    public Task<int> SetFoldsAsync(Guid id, string? folds, DateTime updatedUtc, CancellationToken cancellationToken = default);

    /// <summary>Writes the styles and <c>updated_utc</c>. Returns the rows affected.</summary>
    public Task<int> SetFormattingAsync(Guid id, string? formatting, DateTime updatedUtc, CancellationToken cancellationToken = default);

    /// <summary>
    /// The autosave path. Writes the body, the caret, <c>updated_utc</c> and, while the row is
    /// automatic and unlinked, <paramref name="derivedTitle"/>, all in one statement, and only when
    /// the row still carries <paramref name="expectedUpdatedUtc"/>. Returns the title the row now
    /// holds, or <b>null when nothing was written</b> (stale expectation or missing row).
    /// </summary>
    /// <remarks>
    /// Pass <c>default</c> for <paramref name="expectedUpdatedUtc"/> only when there is genuinely no expectation; an
    /// unconditional write is the lost update this parameter exists to stop. A null <paramref name="caretOffset"/> keeps the
    /// stored caret, clamped. <paramref name="snapshot"/> keeps the previous body as a version in the same transaction.
    /// </remarks>
    /// <param name="lineFunctions">Keep the stored line functions, or replace them in the same statement.</param>
    public Task<string?> UpdateContentAsync(
        Guid id,
        string content,
        LineFunctionsWrite lineFunctions,
        int? caretOffset,
        string derivedTitle,
        DateTime expectedUpdatedUtc,
        DateTime updatedUtc,
        NoteSnapshotRequest snapshot,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Appends <paramref name="text"/> in one transaction, after a line break when the body does not already end
    /// with one, and reports whether that line break was added. An empty automatic note takes
    /// <paramref name="derivedTitleIfEmpty"/> as its title. Null when no row was written: the note is missing or
    /// bound to a file.
    /// </summary>
    public Task<AppendOutcome?> AppendContentAsync(
        Guid id, string text, string derivedTitleIfEmpty, DateTime updatedUtc, CancellationToken cancellationToken = default);

    /// <summary>
    /// Binds the note to a file and writes the buffer, in one transaction. Returns the rows the
    /// metadata half affected.
    /// </summary>
    /// <remarks>
    /// One transaction, so <c>updated_utc</c> can never claim a file save whose content write failed. <c>caret_offset</c>
    /// is not written: the last autosave already recorded the live caret. <paramref name="snapshot"/> keeps the previous
    /// body as a version in the same transaction.
    /// </remarks>
    /// <param name="lineFunctions">Keep the stored line functions (Save to File), or replace them (a reload from disk).</param>
    public Task<int> UpdateAfterFileSaveAsync(
        Guid id,
        string title,
        string linkedFilePath,
        string encodingName,
        string content,
        LineFunctionsWrite lineFunctions,
        DateTime updatedUtc,
        NoteSnapshotRequest snapshot,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Writes only the line functions and <c>updated_utc</c>, and only while the row still holds
    /// <paramref name="expectedContent"/> at <paramref name="expectedUpdatedUtc"/>. Keeps no version.
    /// </summary>
    /// <returns>False when another writer changed the row first; nothing was written then.</returns>
    public Task<bool> UpdateLineFunctionsAsync(
        Guid id,
        string expectedContent,
        string? lineFunctions,
        DateTime expectedUpdatedUtc,
        DateTime updatedUtc,
        CancellationToken cancellationToken = default);

    /// <summary>Opens or closes a tab. Closing never deletes anything.</summary>
    public Task SetOpenStateAsync(Guid id, bool isOpen, int tabOrder, CancellationToken cancellationToken = default);

    public Task ReorderTabsAsync(IReadOnlyList<Guid> orderedIds, CancellationToken cancellationToken = default);

    /// <summary>Removes the note. Attachment rows go with it through <c>ON DELETE CASCADE</c>.</summary>
    public Task DeleteAsync(Guid id, CancellationToken cancellationToken = default);
}
