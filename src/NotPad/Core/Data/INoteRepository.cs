using NotPad.Core.Models;

namespace NotPad.Core.Data;

/// <summary>Every statement the application runs against the <c>notes</c> table.</summary>
/// <remarks>
/// <para>
/// The split between the metadata setters and <see cref="UpdateContentAsync"/> is not incidental.
/// Autosave fires every 500 ms of idle typing and writes only the body, the caret and, while the
/// row is automatic (<c>title_is_auto</c>) and unlinked, the title derived from that body. A rename
/// clears <c>title_is_auto</c> in the same statement that writes the title, so autosave never writes
/// a manual title back. Rewriting the whole row instead would make a rename or a language change
/// racing with a keystroke silently revert.
/// </para>
/// <para>
/// <b>Each metadata setter writes one column and returns the rows it affected.</b> They replaced
/// a read-modify-write that loaded the note's whole body to change a boolean and then wrote back
/// <c>is_open</c> and <c>tab_order</c> as they stood at the read — reverting a tab another writer
/// had closed in between, and costing a measured 120 ms freeze to toggle word wrap on a large
/// note. <c>is_open</c> and <c>tab_order</c> now have exactly two writers,
/// <see cref="SetOpenStateAsync"/> and <see cref="ReorderTabsAsync"/>, and nothing else touches
/// them.
/// </para>
/// <para>
/// <b>There is no unbounded list query here.</b> <see cref="ListSummariesAsync(string?, int, int, CancellationToken)"/> takes a
/// mandatory limit and <see cref="ListOpenTabsAsync"/> is bounded internally, because the note
/// list is the one table that grows without any user action that feels like "adding data".
/// </para>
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
    /// Reopening a file used to create a second note every time, so the screenshots attached to
    /// it last week stayed on a row the user was no longer looking at. The path is compared
    /// exactly, and every caller passes <c>Path.GetFullPath</c>, so the two spellings of one file
    /// resolve to one row.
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
    /// <para>
    /// Pass <c>default</c> for <paramref name="expectedUpdatedUtc"/> to write unconditionally.
    /// That is for the caller that genuinely has no expectation to state — never for one that has
    /// simply not kept track, because an unconditional write is the lost update this parameter
    /// exists to stop.
    /// </para>
    /// <para>
    /// A null <paramref name="caretOffset"/> keeps the stored caret, clamped to the new length.
    /// <paramref name="snapshot"/> keeps the previous body as a version in the same transaction; a write that
    /// does not happen keeps no version.
    /// </para>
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
    /// One transaction because the two statements together are one fact. Run separately, a second
    /// statement that failed left the row claiming to be freshly saved to a file while its content
    /// was stale — the one place in the schema where <c>updated_utc</c> could outrun what it
    /// describes. <c>caret_offset</c> is deliberately not written: the last autosave already
    /// recorded the live caret, and saving to a file does not move it. <paramref name="snapshot"/> keeps the
    /// previous body as a version inside the same transaction.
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
