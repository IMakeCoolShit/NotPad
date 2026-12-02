namespace NotPad.Core;

/// <summary>Resolves the fixed per-OS data folder and every path inside it.</summary>
/// <remarks>
/// <para>
/// This is a seam for exactly one reason: tests must never touch the real user data folder.
/// Every test points <c>NOTPAD_DATA_DIR</c> at a throwaway directory, so the interface
/// also lets a caller substitute paths without an environment variable if that is ever needed.
/// </para>
/// </remarks>
internal interface IAppPaths
{
    /// <summary>The data folder root. Everything below lives inside it.</summary>
    public string RootDirectory { get; }

    public string DatabasePath { get; }

    /// <summary>The only place attachment bytes live.</summary>
    public string AttachmentsDirectory { get; }

    /// <summary>Untouched copies of marked-up images, one per attachment id, under the attachments folder.</summary>
    public string OriginalsDirectory { get; }

    /// <summary>Regenerable thumbnail cache. Safe to delete at any time.</summary>
    public string ThumbnailsDirectory { get; }

    /// <summary>
    /// Staging area for atomic writes. Deliberately inside <see cref="RootDirectory"/> so that
    /// moving a finished file into <see cref="AttachmentsDirectory"/> is a same-volume rename
    /// rather than a copy, which is what makes the write atomic.
    /// </summary>
    public string TempDirectory { get; }

    /// <summary>
    /// Where a swept orphan is moved to. Inside <see cref="TempDirectory"/>, so the move is a
    /// same-volume rename and so the folder is obviously scratch space.
    /// </summary>
    /// <remarks>
    /// The startup sweep quarantines rather than deletes. A database that was restored from a
    /// backup, quarantined by antivirus, or resolved backwards by a sync client makes every
    /// attachment look orphaned, and that must not be an irreversible loss of the user's
    /// screenshots. Quarantined files are hard-deleted only once they are a week old.
    /// </remarks>
    public string OrphansDirectory { get; }

    /// <summary>
    /// Where an autosave buffer is written when a concurrent writer won the row. Never swept.
    /// </summary>
    /// <remarks>
    /// This is the one directory whose contents are the user's own words and which nothing in the
    /// application ever removes. A conflict file is written precisely because the alternative was
    /// discarding text the user typed.
    /// </remarks>
    public string ConflictsDirectory { get; }

    public string LogFilePath { get; }

    public string CrashLogPath { get; }

    /// <summary>The marker file that identifies <see cref="RootDirectory"/> as this app's own.</summary>
    public string DataMarkerPath { get; }

    /// <summary>The words the user added to the spelling dictionary, one per line, under the data root.</summary>
    public string UserDictionaryPath { get; }

    /// <summary>Absolute path of one attachment's cached thumbnail. The file need not exist.</summary>
    /// <remarks>
    /// Keyed on the attachment id rather than its stored file name, so the naming rule is the
    /// same for images and recordings and does not end in a doubled extension. Both the services
    /// that delete attachments and the UI cache that produces thumbnails go through here, so
    /// there is exactly one place that decides what a thumbnail is called.
    /// </remarks>
    public string GetThumbnailPath(Guid attachmentId);

    /// <summary>Creates every directory above and writes the marker file. Idempotent.</summary>
    public void EnsureCreated();

    /// <summary>
    /// True when the root looks like this application's data folder: it holds either the marker
    /// file or the database.
    /// </summary>
    /// <remarks>
    /// The database counts because a root created by a build that predates the marker is still
    /// genuinely ours. Requiring the marker alone would make the first run after an upgrade
    /// refuse to sweep, which is safe but permanently so.
    /// </remarks>
    public bool LooksLikeDataRoot();

    /// <summary>Where the data would live with no pointer file and no environment override.</summary>
    public string DefaultRootDirectory { get; }

    /// <summary>
    /// Records that everything under <see cref="RootDirectory"/> must move to
    /// <paramref name="newRoot"/> on the next start, before any file is opened.
    /// </summary>
    public void ScheduleMove(string newRoot);
}
