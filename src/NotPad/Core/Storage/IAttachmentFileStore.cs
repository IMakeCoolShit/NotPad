namespace NotPad.Core.Storage;

/// <summary>Owns the attachment bytes on disk. The only code that touches <c>attachments/</c>.</summary>
/// <remarks>
/// <para>
/// <b>Every method validates its file name.</b> Names are always machine generated as
/// <c>{guid:N}{ext}</c>, so validating them looks redundant — and it is not. The name arrives
/// back from a SQLite file in the user's own data folder, which anyone can open and edit. A
/// tampered row must not be able to make the app write to, read from, or delete a path outside
/// its own folder, so the check is repeated on every entry point rather than assumed once at the
/// point of creation.
/// </para>
/// <para>
/// Every write goes through <see cref="BeginWrite"/> and lands in <c>tmp/</c> first. There is no
/// method here that writes directly into <c>attachments/</c>.
/// </para>
/// <para>
/// <b>No sweep on this interface deletes a file the user could still want.</b> The orphan sweep
/// moves; the staging sweep only touches files old enough to belong to a dead process; and both
/// refuse a root that does not look like this application's own. Those three properties are what
/// make an automatic startup operation an acceptable thing to run against a folder full of the
/// user's screenshots.
/// </para>
/// </remarks>
internal interface IAttachmentFileStore
{
    /// <summary>Validates the name and the resolved path, then returns the absolute path.</summary>
    /// <exception cref="ArgumentException">The name is not a valid stored name, or resolves outside the folder.</exception>
    public string GetFullPath(string fileName);

    public bool Exists(string fileName);

    /// <summary>Size in bytes, or 0 when the file is not there. Pair with <see cref="Exists"/> to tell them apart.</summary>
    public long GetSize(string fileName);

    /// <summary>Atomically writes <paramref name="content"/> and returns the byte size written.</summary>
    public Task<long> WriteAsync(string fileName, ReadOnlyMemory<byte> content, CancellationToken cancellationToken = default);

    /// <summary>Atomically copies an external file in and returns the byte size written.</summary>
    public Task<long> ImportAsync(string sourcePath, string fileName, CancellationToken cancellationToken = default);

    /// <summary>Opens a staging write for content produced incrementally, such as a recording.</summary>
    public IStagingWrite BeginWrite(string fileName);

    /// <summary>
    /// A fresh path in <c>tmp/</c> for a child process to write into. Named like every staging
    /// file (<c>*.part</c>), so a crash leaves something the age-scoped staging sweep removes.
    /// </summary>
    public string CreateStagingPath();

    /// <summary>
    /// Moves a finished file into <c>attachments/</c> under <paramref name="fileName"/> and returns
    /// its byte size. The source no longer exists afterwards.
    /// </summary>
    /// <remarks>
    /// On the same volume this is a rename: no copy, however large the recording. Across volumes
    /// (a source outside the data folder) it falls back to <see cref="ImportAsync"/> and deletes the source.
    /// </remarks>
    /// <exception cref="ArgumentException">The name is not a valid stored name.</exception>
    public Task<long> CommitStagedFileAsync(string sourcePath, string fileName, CancellationToken cancellationToken = default);

    public Stream OpenRead(string fileName);

    /// <summary>Removes the file. A file that is already absent is not an error.</summary>
    public void Delete(string fileName);

    /// <summary>
    /// Copies the stored file into the originals folder unless a copy is already there. Returns
    /// true when an original exists afterwards. The first edit preserves; later edits leave the
    /// first preserved copy alone, so "revert" always means the picture as it was captured.
    /// </summary>
    public bool PreserveOriginal(string fileName);

    /// <summary>The preserved original's file name for the attachment, or null when there is none.</summary>
    public string? FindOriginalFileName(Guid attachmentId);

    public Stream OpenReadOriginal(string originalFileName);

    /// <summary>Removes every preserved original for the attachment. Missing files are not an error.</summary>
    public void DeleteOriginals(Guid attachmentId);

    public IReadOnlyList<string> ListFileNames();

    /// <summary>
    /// Moves every file in <c>attachments/</c> whose name is not in <paramref name="keep"/> into
    /// the quarantine folder. Returns how many were moved.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>This is the most destructive operation in the application and it runs with no user
    /// action at all</b>, so it is fenced four ways.
    /// </para>
    /// <para>
    /// It <b>moves rather than deletes</b>. The keep-set is every <c>file_name</c> in the
    /// database, so a database that is missing, replaced by an older backup, quarantined by
    /// antivirus or resolved backwards by a sync client makes every screenshot the user has ever
    /// taken look orphaned. Deleting on that reading is unrecoverable; quarantining gives them a
    /// week to notice, and <see cref="PurgeExpiredQuarantine"/> bounds the disk cost.
    /// </para>
    /// <para>
    /// It <b>refuses a root that holds neither the marker file nor the database</b>, because
    /// <c>NOTPAD_DATA_DIR</c> is accepted verbatim and a typo can point it at a real folder.
    /// It <b>only touches names this application could itself have written</b>, so a file dropped
    /// into the folder from outside is left where it is. And it <b>skips anything younger than an
    /// hour</b>, because a second instance may be between committing its bytes and inserting its
    /// row — a window that ends with a permanently broken tile if this wins the race.
    /// </para>
    /// <para>
    /// It also <b>declines entirely when the keep-set is empty and there are candidates</b>. An
    /// empty keep-set means the database has no attachments at all, which on a folder that holds
    /// some is never a reconciliation — it is a missing or replaced database, or the run that
    /// created a fresh one. Nothing legitimate is lost by waiting for the next start.
    /// </para>
    /// </remarks>
    public int SweepOrphans(IReadOnlySet<string> keep);

    /// <summary>Removes cached thumbnails whose attachment is gone. Returns how many.</summary>
    /// <remarks>
    /// A thumbnail is a regenerable cache entry, so this one really does delete. It is here
    /// because both delete paths are best-effort and a crash between the row delete and the file
    /// delete leaves an entry nothing else would ever remove.
    /// </remarks>
    public int SweepThumbnails(IReadOnlySet<string> keepThumbnailNames);

    /// <summary>
    /// Removes stale <c>.part</c> files from <c>tmp/</c>. Returns how many.
    /// </summary>
    /// <remarks>
    /// Age-scoped, so it can only ever remove a file from a process that is no longer running. A
    /// recording is capped at ten minutes, so an hour cannot mistake a live one for a leftover —
    /// and on Linux, where <c>unlink</c> on an open file succeeds, deleting a live staging file
    /// leaves the recorder writing into an unlinked inode and losing the whole recording at stop.
    /// </remarks>
    public int SweepStaging();

    /// <summary>Hard-deletes quarantined files older than the retention window. Returns how many.</summary>
    public int PurgeExpiredQuarantine();
}
