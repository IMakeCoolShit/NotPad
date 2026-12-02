using System.Globalization;
using System.Text;
using NotPad.Core.Data;
using NotPad.Core.Models;
using NotPad.Core.Notes;
using NotPad.Core.Services;
using NotPad.Core.Storage;

namespace NotPad.Core.Sync;

/// <summary>Mirrors every unlinked note to a Markdown file in the sync folder, and imports edits made to those files.</summary>
/// <remarks>
/// <para>
/// <b>Data safety outranks freshness.</b> Each note is decided three ways by <see cref="SyncDecision"/> against the
/// hash both sides last agreed on. When both changed, the file is copied twice (into <c>.notpad-conflicts</c> in the
/// sync folder and into the data folder's conflicts directory) before the note is written over it; if either copy
/// fails the file is left alone. A file is deleted only when its note was deleted and its bytes still hash to what
/// sync last wrote, checked under a handle that stops anyone writing meanwhile. Every path is resolved and checked to
/// be inside the sync folder before use, and a sync folder that vanishes is reported, never recreated.
/// </para>
/// <para>
/// <b>Notes drive, files follow.</b> Folders map to one directory level. A pass never imports a file or directory it
/// did not write, never deletes a directory, and moves a file to follow a renamed or refiled note only while the file
/// is unchanged. Imports go through <see cref="INoteService.TryRewriteAsync(Guid, string, string?, DateTime, NoteVersionReason, CancellationToken)"/>,
/// which keeps a version first and refuses a note that changed meanwhile; a note open with unsaved edits is left for a
/// later pass. Line functions never reach the file; an import remaps them by line text.
/// </para>
/// <para>
/// <b>Bounded.</b> Each pass looks at most <see cref="AppConstants.MAX_SYNC_NOTES_PER_PASS"/> orphans, changed notes
/// and mapped files, skips files over <see cref="AppConstants.MAX_SYNC_FILE_BYTES"/>, and asks for another pass when a
/// page was full. Passes never overlap. A file changed between the last re-check and the swap is not lost either: the
/// write keeps the file it replaced and checks it, and a replaced file that is not what the pass read becomes a
/// conflict copy.
/// </para>
/// </remarks>
internal sealed class FolderSyncService(
    INoteRepository noteRows,
    INoteService notes,
    ISyncStateRepository state,
    IAppMetaRepository appMeta,
    IAppPaths paths,
    TimeProvider time,
    ILogSink log,
    INoteFolderRepository folders) : IFolderSyncService, IAsyncDisposable
{
    private const int DECISION_ATTEMPTS = 2;
    private const string CONFLICT_COPY_FORMAT = "{0} (conflict {1}){2}";
    private const string DATA_CONFLICT_COPY_FORMAT = "{0:N}-{1}-sync{2}";
    private const string UNIQUE_SUFFIX_FORMAT = "{0} {1:N}{2}";
    private const string REPLACED_FILE_FORMAT = ".{0}.{1:N}.replaced";

    private const string PROBLEM_DISABLED = "Choose a folder to sync with.";
    private const string PROBLEM_FOLDER_MISSING = "That folder could not be found or created.";
    private const string PROBLEM_FOLDER_NOT_WRITABLE = "NotPad cannot write to that folder.";
    private const string PROBLEM_FOLDER_INSIDE_DATA_ROOT = "Choose a folder outside NotPad's data folder.";

    private static readonly UTF8Encoding _writeEncoding = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly UTF8Encoding _strictEncoding = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private readonly SemaphoreSlim _passGate = new(1, 1);
    private readonly SemaphoreSlim _wake = new(0, 1);
    private readonly Lock _loopLock = new();

    /// <summary>
    /// The (note, file hash) conflicts already copied this session. Passes are serialised by <see cref="_passGate"/>, so
    /// no lock. A main file that cannot be written (read-only, locked) leaves the same conflict for every pass; without
    /// this each pass would write two more copies of the same text, forever.
    /// </summary>
    private readonly HashSet<(Guid NoteId, long TheirsHash)> _preservedConflicts = [];

    private readonly TaskCompletionSource _passesAllowed = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private SyncPreferences _preferences = new();
    private bool _configured;
    private volatile bool _disposed;
    private FolderSyncReport? _lastReport;
    private Guid? _cursor;
    private int _wakePending;
    private CancellationTokenSource? _loopCancellation;
    private Task? _loop;

    public event EventHandler<FolderSyncReport>? PassCompleted;

    /// <summary>A copy, so a caller cannot change what the next pass reads.</summary>
    public SyncPreferences Preferences
    {
        get
        {
            var current = Volatile.Read(ref _preferences);
            return new() { Enabled = current.Enabled, FolderPath = current.FolderPath };
        }
    }

    public FolderSyncReport? LastReport => Volatile.Read(ref _lastReport);

    /// <summary>Called on the sync thread; must be safe to call from any thread.</summary>
    public Func<Guid, bool>? IsNoteBeingEdited { get; set; }

    private DateTime NowUtc => time.GetUtcNow().UtcDateTime;

    public async Task LoadAsync(CancellationToken cancellationToken = default)
    {
        await _passGate.WaitAsync(cancellationToken);
        try
        {
            if (_configured)
            {
                // The user applied a choice while start-up was still loading; that choice is newer than the stored row.
                log.Info("FolderSyncService - preferences load skipped; already configured");
                return;
            }

            var stored = await appMeta.GetJsonAsync<SyncPreferences>(AppConstants.META_KEY_SYNC_PREFERENCES, cancellationToken);
            Volatile.Write(ref _preferences, stored ?? new());
            log.Info($"FolderSyncService - preferences loaded - Enabled={stored?.Enabled ?? false} Stored={stored != null}");
        }
        finally
        {
            _passGate.Release();
        }
    }

    /// <remarks>Runs on the thread pool: validating the folder probes the disk, which can block on a slow or offline share.</remarks>
    public Task<SyncProblem> ConfigureAsync(SyncPreferences preferences, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(preferences);
        return Task.Run(() => ConfigureCoreAsync(preferences, cancellationToken), cancellationToken);
    }

    /// <remarks>
    /// Runs on the thread pool, so a caller on the UI thread never resumes there between the pass's file reads, stats
    /// and hashes.
    /// </remarks>
    public Task<FolderSyncReport> RunPassNowAsync(CancellationToken cancellationToken = default) =>
        Task.Run(() => RunPassNowCoreAsync(cancellationToken), cancellationToken);

    private async Task<SyncProblem> ConfigureCoreAsync(SyncPreferences preferences, CancellationToken cancellationToken)
    {
        var folderPath = string.IsNullOrWhiteSpace(preferences.FolderPath) ? null : preferences.FolderPath.Trim();
        if (preferences.Enabled)
        {
            var problem = SyncFolderValidator.Validate(folderPath ?? string.Empty, paths, createIfMissing: true);
            if (problem != SyncProblem.None)
            {
                log.Warn($"FolderSyncService - folder refused; preferences not saved - Problem={problem}");
                throw new SyncConfigurationException(problem, Describe(problem));
            }

            folderPath = Path.GetFullPath(folderPath!);
        }

        SyncPreferences next = new() { Enabled = preferences.Enabled, FolderPath = folderPath };

        await _passGate.WaitAsync(cancellationToken);
        try
        {
            var previousKey = FolderKeyOrNull(Volatile.Read(ref _preferences));
            await appMeta.SetJsonAsync(AppConstants.META_KEY_SYNC_PREFERENCES, next, cancellationToken);
            Volatile.Write(ref _preferences, next);
            _configured = true;

            var nextKey = next.Enabled ? FolderKeyOrNull(next) : null;
            if (nextKey != null && !string.Equals(previousKey, nextKey, StringComparison.Ordinal))
            {
                // The old folder's rows are kept (rows are per folder): switching back must find sync's own files as
                // sync's, not adopt them as the user's.
                _cursor = null;
                log.Info("FolderSyncService - sync folder changed; the old folder's mappings are kept for a switch back");
            }

            if (next.Enabled)
            {
                RequestPass();   // inside the gate, so a dispose waiting for it cannot dispose the wake semaphore first
            }
        }
        finally
        {
            _passGate.Release();
        }

        log.Info($"FolderSyncService - configured - Enabled={next.Enabled}");
        return SyncProblem.None;
    }

    public void Start()
    {
        lock (_loopLock)
        {
            if (_loop != null)
            {
                return;
            }

            _loopCancellation = new();
            var token = _loopCancellation.Token;
            _loop = Task.Run(() => RunLoopAsync(token), CancellationToken.None);
        }

        log.Info("FolderSyncService - started");
    }

    public void RequestPass()
    {
        if (_disposed)
        {
            return;
        }

        // Only the 0 -> 1 transition releases, so the wake semaphore never exceeds its maximum of one.
        if (Interlocked.Exchange(ref _wakePending, 1) == 0)
        {
            try
            {
                _wake.Release();
            }
            catch (ObjectDisposedException)
            {
                // A request from another thread raced the dispose past the check above; there is no loop to wake.
                log.Info("FolderSyncService - pass requested after dispose; ignored");
            }
        }
    }

    /// <summary>
    /// Lets the background loop run its passes. Until called, the loop waits: the first pass must not run before
    /// the shell has subscribed to <see cref="PassCompleted"/> and its database watcher is running, or a start-up
    /// conflict is never shown and an import into a restored tab goes unseen. Idempotent; manual passes never wait.
    /// </summary>
    public void AllowPasses()
    {
        if (_passesAllowed.TrySetResult())
        {
            log.Info("FolderSyncService - background passes allowed");
        }
    }

    private async Task<FolderSyncReport> RunPassNowCoreAsync(CancellationToken cancellationToken)
    {
        FolderSyncReport report;

        await _passGate.WaitAsync(cancellationToken);
        try
        {
            report = await RunPassAsync(cancellationToken);
            Volatile.Write(ref _lastReport, report);
            if (report.HasMore)
            {
                RequestPass();   // inside the gate, so a dispose waiting for it cannot dispose the wake semaphore first
            }
        }
        finally
        {
            _passGate.Release();
        }

        PassCompleted?.Invoke(this, report);
        return report;
    }

    public Task StopAsync() => StopLoopAsync();

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        // A manual pass or a configure runs outside the loop and still holds the gate: wait for it, or leave both
        // semaphores undisposed so its Release cannot throw ObjectDisposedException.
        if (await StopLoopAsync() && await _passGate.WaitAsync(TimeSpan.FromMilliseconds(AppConstants.SYNC_STOP_WAIT_MS)))
        {
            _passGate.Dispose();
            _wake.Dispose();
        }
    }

    /// <summary>The key a folder's rows are stored under: its full path without a trailing separator, lower-cased on Windows.</summary>
    internal static string FolderKey(string folderPath)
    {
        var full = Path.GetFullPath(folderPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return OperatingSystem.IsWindows() ? full.ToLowerInvariant() : full;
    }

    private static string? FolderKeyOrNull(SyncPreferences preferences) =>
        string.IsNullOrWhiteSpace(preferences.FolderPath) ? null : FolderKey(preferences.FolderPath);

    private static string Describe(SyncProblem problem) => problem switch
    {
        SyncProblem.FolderMissing => PROBLEM_FOLDER_MISSING,
        SyncProblem.FolderNotWritable => PROBLEM_FOLDER_NOT_WRITABLE,
        SyncProblem.FolderInsideDataRoot => PROBLEM_FOLDER_INSIDE_DATA_ROOT,
        _ => PROBLEM_DISABLED
    };

    /// <summary>True when the loop has stopped (or never ran); false when it was abandoned still running.</summary>
    private async Task<bool> StopLoopAsync()
    {
        Task? loop;
        CancellationTokenSource? cancellation;
        lock (_loopLock)
        {
            loop = _loop;
            cancellation = _loopCancellation;
            _loop = null;
            _loopCancellation = null;
        }

        if (loop == null || cancellation == null)
        {
            return true;
        }

        await cancellation.CancelAsync();
        try
        {
            await loop.WaitAsync(TimeSpan.FromMilliseconds(AppConstants.SYNC_STOP_WAIT_MS));
        }
        catch (TimeoutException)
        {
            // Not disposed: the abandoned pass still observes the token.
            log.Warn("FolderSyncService - pass still running at shutdown; it is abandoned");
            return false;
        }

        cancellation.Dispose();
        log.Info("FolderSyncService - stopped");
        return true;
    }

    private async Task RunLoopAsync(CancellationToken cancellationToken)
    {
        var interval = TimeSpan.FromSeconds(AppConstants.SYNC_PASS_INTERVAL_SECONDS);
        var debounce = TimeSpan.FromMilliseconds(AppConstants.SYNC_REQUEST_DEBOUNCE_MS);

        try
        {
            await _passesAllowed.Task.WaitAsync(cancellationToken);
            await RunLoggedPassAsync(cancellationToken);

            while (true)
            {
                if (await _wake.WaitAsync(interval, cancellationToken))
                {
                    await Task.Delay(debounce, time, cancellationToken);
                    Interlocked.Exchange(ref _wakePending, 0);
                }

                await RunLoggedPassAsync(cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            log.Info("FolderSyncService - loop cancelled");
        }
    }

    private async Task RunLoggedPassAsync(CancellationToken cancellationToken)
    {
        try
        {
            await RunPassNowAsync(cancellationToken);
        }
        catch (DataStoreException exception)
        {
            log.Error($"FolderSyncService - pass failed; retried at the next interval - Failure={exception.Failure}", exception);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            log.Error($"FolderSyncService - pass failed on the sync folder; retried at the next interval - Error={exception.GetType().Name}", exception);
        }
    }

    private async Task<FolderSyncReport> RunPassAsync(CancellationToken cancellationToken)
    {
        var preferences = Volatile.Read(ref _preferences);
        if (!preferences.Enabled || string.IsNullOrWhiteSpace(preferences.FolderPath))
        {
            return FolderSyncReport.Disabled(NowUtc);
        }

        var problem = SyncFolderValidator.Validate(preferences.FolderPath, paths, createIfMissing: false);
        if (problem != SyncProblem.None)
        {
            log.Warn($"FolderSyncService - pass skipped; no file touched - Problem={problem}");
            return new(NowUtc, 0, 0, 0, 0, 0, 0, 0, HasMore: false, problem, LastConflictPath: null);
        }

        var root = Path.GetFullPath(preferences.FolderPath);
        var folderNames = (await folders.ListAsync(cancellationToken)).ToDictionary(folder => folder.Id, folder => folder.Name);
        SyncPass pass = new(root, FolderKey(root), folderNames);

        var orphans = await state.ListOrphansAsync(pass.FolderKey, AppConstants.MAX_SYNC_NOTES_PER_PASS, cancellationToken);
        foreach (var orphan in orphans)
        {
            if (!IsRootPresent(pass))
            {
                break;
            }

            await RemoveOrphanAsync(orphan, pass, cancellationToken);
        }

        IReadOnlyList<SyncCandidate> changed = [];
        if (pass.Problem == SyncProblem.None)
        {
            changed = await state.ListChangedNotesAsync(pass.FolderKey, AppConstants.MAX_SYNC_NOTES_PER_PASS, cancellationToken);
            foreach (var candidate in changed)
            {
                if (!IsRootPresent(pass))
                {
                    break;
                }

                if (!pass.Processed.Contains(candidate.NoteId))
                {
                    await SyncNoteGuardedAsync(candidate.NoteId, row: null, pass, cancellationToken);
                }
            }
        }

        var scanned = 0;
        if (pass.Problem == SyncProblem.None)
        {
            var page = await state.ListAfterWithNotesAsync(pass.FolderKey, _cursor, AppConstants.MAX_SYNC_NOTES_PER_PASS, cancellationToken);
            foreach (var row in page)
            {
                if (!IsRootPresent(pass))
                {
                    break;
                }

                scanned++;
                if (!pass.Processed.Contains(row.State.NoteId))
                {
                    await SyncNoteGuardedAsync(row.State.NoteId, row, pass, cancellationToken);
                }
            }

            if (pass.Problem == SyncProblem.None)
            {
                _cursor = page.Count < AppConstants.MAX_SYNC_NOTES_PER_PASS ? null : page[^1].State.NoteId;
            }
        }

        var hasMore = pass.Problem == SyncProblem.None
            && (orphans.Count >= AppConstants.MAX_SYNC_NOTES_PER_PASS
                || changed.Count >= AppConstants.MAX_SYNC_NOTES_PER_PASS
                || scanned >= AppConstants.MAX_SYNC_NOTES_PER_PASS);

        FolderSyncReport report = new(
            NowUtc, pass.Written, pass.Imported, pass.Conflicts, pass.Renamed, pass.Deleted, pass.Skipped, pass.Errors,
            hasMore, pass.Problem, pass.LastConflictPath, pass.Unsyncable);

        log.Info(
            $"FolderSyncService - pass finished - Written={report.Written} Imported={report.Imported} Conflicts={report.Conflicts} "
            + $"Renamed={report.Renamed} Deleted={report.Deleted} Skipped={report.Skipped} Errors={report.Errors} "
            + $"HasMore={report.HasMore} Problem={report.Problem}");
        return report;
    }

    /// <summary>False, from the moment the sync folder is found gone mid-pass: the pass stops and never recreates it.</summary>
    private bool IsRootPresent(SyncPass pass)
    {
        if (pass.Problem != SyncProblem.None)
        {
            return false;
        }

        if (Directory.Exists(pass.Root))
        {
            return true;
        }

        pass.Problem = SyncProblem.FolderMissing;
        log.Warn("FolderSyncService - sync folder vanished mid-pass; pass stopped without recreating it");
        return false;
    }

    private async Task RemoveOrphanAsync(SyncFileState orphan, SyncPass pass, CancellationToken cancellationToken)
    {
        var full = SyncFolderValidator.ResolveInside(pass.Root, orphan.RelativePath);
        if (full == null)
        {
            log.Warn($"FolderSyncService - mapping points outside the sync folder; forgotten, nothing deleted - NoteId={orphan.NoteId}");
            await state.DeleteAsync(orphan.NoteId, pass.FolderKey, cancellationToken);
            return;
        }

        if (orphan.Adopted)
        {
            // The user's own file, mapped because it already held the note's text: never sync's to delete.
            log.Info($"FolderSyncService - file of a deleted note was adopted, not written by sync; kept - NoteId={orphan.NoteId}");
            await state.DeleteAsync(orphan.NoteId, pass.FolderKey, cancellationToken);
            return;
        }

        try
        {
            if (!File.Exists(full))
            {
                log.Info($"FolderSyncService - file of a deleted note already gone - NoteId={orphan.NoteId}");
            }
            else if (DeleteIfUnchanged(full, orphan.SyncedHash))
            {
                pass.Deleted++;
                log.Info($"FolderSyncService - file of a deleted note removed - NoteId={orphan.NoteId}");
            }
            else
            {
                log.Info($"FolderSyncService - file of a deleted note changed since the last sync; kept - NoteId={orphan.NoteId}");
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            pass.Errors++;
            log.Warn($"FolderSyncService - file of a deleted note could not be checked; retried next pass - NoteId={orphan.NoteId} Error={exception.GetType().Name}");
            return;
        }

        await state.DeleteAsync(orphan.NoteId, pass.FolderKey, cancellationToken);
    }

    /// <summary>Deletes the file only while it still hashes to <paramref name="syncedHash"/>; no one can write to it meanwhile.</summary>
    private static bool DeleteIfUnchanged(string full, long syncedHash)
    {
        // Held until the method returns, so the delete below happens while no writer can open the file.
        using FileStream stream = new(full, FileMode.Open, FileAccess.Read, FileShare.Delete);
        if (stream.Length > AppConstants.MAX_SYNC_FILE_BYTES)
        {
            return false;
        }

        var bytes = new byte[stream.Length];
        stream.ReadExactly(bytes);
        if (ContentHash.OfFileBytes(bytes) != syncedHash)
        {
            return false;
        }

        File.Delete(full);   // allowed by FileShare.Delete
        return true;
    }

    private async Task SyncNoteGuardedAsync(Guid noteId, SyncRowWithNote? row, SyncPass pass, CancellationToken cancellationToken)
    {
        try
        {
            if (row != null && !NeedsAttention(row, pass))
            {
                return;
            }

            pass.Processed.Add(noteId);
            await SyncNoteAsync(noteId, pass, cancellationToken);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            pass.Errors++;
            log.Warn($"FolderSyncService - note left for the next pass after a file error - NoteId={noteId} Error={exception.GetType().Name}");
        }
    }

    /// <summary>A mapped file needs a look when it was touched outside the app or no longer sits where its note says.</summary>
    private static bool NeedsAttention(SyncRowWithNote row, SyncPass pass)
    {
        var full = SyncFolderValidator.ResolveInside(pass.Root, row.State.RelativePath);
        if (full == null)
        {
            return true;
        }

        FileInfo info = new(full);
        if (!info.Exists || info.Length != row.State.FileLength || info.LastWriteTimeUtc != row.State.FileMtimeUtc)
        {
            return true;
        }

        return NeedsMove(row.State.RelativePath, SegmentFor(row.FolderId, pass), row.Title, row.State.NoteId);
    }

    private static bool NeedsMove(string relativePath, string? segment, string title, Guid noteId)
    {
        var currentDirectory = Path.GetDirectoryName(relativePath) ?? string.Empty;
        if (!string.Equals(currentDirectory, segment ?? string.Empty, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return !SyncFileNamer.IsNameFor(Path.GetFileName(relativePath), title, noteId);
    }

    private static string? SegmentFor(Guid? folderId, SyncPass pass) =>
        folderId is { } id && pass.FolderNames.TryGetValue(id, out var name) ? SyncFileNamer.FolderSegment(name) : null;

    private async Task SyncNoteAsync(Guid noteId, SyncPass pass, CancellationToken cancellationToken)
    {
        var note = await noteRows.GetAsync(noteId, cancellationToken);
        if (note == null)
        {
            return;   // deleted since it was listed: the orphan step handles its file next pass
        }

        var row = await state.GetAsync(noteId, pass.FolderKey, cancellationToken);
        if (note.LinkedFilePath != null)
        {
            if (row != null)
            {
                await state.DeleteAsync(noteId, pass.FolderKey, cancellationToken);
                log.Info($"FolderSyncService - note is linked to a file; mapping dropped, mirrored file kept - NoteId={noteId}");
            }

            return;
        }

        var segment = SegmentFor(note.FolderId, pass);
        var relative = row?.RelativePath
            ?? await SyncFileNamer.ChooseAsync(pass.Root, pass.FolderKey, segment, note.Title, noteId, requireFreeOnDisk: false, state, cancellationToken);

        for (var attempt = 1; attempt <= DECISION_ATTEMPTS; attempt++)
        {
            var full = SyncFolderValidator.ResolveInside(pass.Root, relative);
            if (full == null)
            {
                pass.Errors++;
                log.Warn($"FolderSyncService - mapping points outside the sync folder; forgotten, nothing written - NoteId={noteId}");
                await state.DeleteAsync(noteId, pass.FolderKey, cancellationToken);
                return;
            }

            var file = await ReadFileAsync(full, cancellationToken);
            if (file.TooLarge)
            {
                pass.Skipped++;
                pass.Unsyncable++;
                log.Warn($"FolderSyncService - file too large to sync; left untouched - NoteId={noteId} Bytes={file.Length}");
                return;
            }

            var action = SyncDecision.Decide(row != null, row?.SyncedHash ?? 0, ContentHash.Of(note.Content), file.Exists, file.Hash);
            if (action == SyncAction.AdoptExisting && row == null && await noteRows.FindByLinkedPathAsync(full, cancellationToken) != null)
            {
                // Another note is bound to that very file; mapping it here would let sync write over it or delete it.
                action = SyncAction.CreateUnderNewName;
            }

            if (action == SyncAction.CreateUnderNewName)
            {
                // A stranger's file holds the name: leave it be and decide afresh against a name free on disk too.
                relative = await SyncFileNamer.ChooseAsync(
                    pass.Root, pass.FolderKey, segment, note.Title, noteId, requireFreeOnDisk: true, state, cancellationToken);
                continue;
            }

            if (await ApplyAsync(action, note, row, relative, full, file, segment, pass, cancellationToken))
            {
                return;
            }
        }

        pass.Skipped++;
        log.Info($"FolderSyncService - file kept changing during the pass; left for the next one - NoteId={noteId}");
    }

    /// <summary>Carries out one decision. False when the file changed under it and the note must be decided again.</summary>
    private async Task<bool> ApplyAsync(
        SyncAction action,
        Note note,
        SyncFileState? row,
        string relative,
        string full,
        FileSnapshot file,
        string? segment,
        SyncPass pass,
        CancellationToken cancellationToken)
    {
        switch (action)
        {
            case SyncAction.WriteOurs:
            case SyncAction.RecreateFile:
            case SyncAction.CreateFile:
                return await WriteOursAsync(note, relative, full, file, pass, cancellationToken);

            case SyncAction.ImportTheirs:
                return await ImportTheirsAsync(note, relative, full, file, pass, cancellationToken);

            case SyncAction.Conflict:
                return await ResolveConflictAsync(note, relative, full, file, pass, cancellationToken);

            case SyncAction.AdoptExisting:
                // Without a row the file predates this mapping: the user's, so it is marked and never deleted by sync.
                await state.UpsertAsync(
                    new SyncFileState(
                        note.Id, pass.FolderKey, relative, ContentHash.Of(note.Content), note.UpdatedUtc, file.Length, file.MtimeUtc, Adopted: row == null),
                    cancellationToken);
                return true;

            case SyncAction.UpToDate:
                await KeepOrMoveAsync(note, row!, full, file, segment, pass, cancellationToken);
                return true;

            default:
                throw new InvalidOperationException($"Unhandled sync action {action}.");
        }
    }

    private async Task<bool> WriteOursAsync(Note note, string relative, string full, FileSnapshot expected, SyncPass pass, CancellationToken cancellationToken)
    {
        if (!EnsureParentDirectory(full, pass))
        {
            return true;
        }

        // Last look before overwriting: a file edited since it was read is decided again, never written over.
        var current = await ReadFileAsync(full, cancellationToken);
        if (!current.SameContentAs(expected))
        {
            return false;
        }

        // The swap keeps what it replaced: an edit that landed after the re-check above is caught here, not lost.
        var replaced = Path.Combine(
            Path.GetDirectoryName(full)!,
            string.Format(CultureInfo.InvariantCulture, REPLACED_FILE_FORMAT, Path.GetFileName(full), Guid.NewGuid()));
        if (await AtomicFile.WriteAllTextKeepingReplacedAsync(full, note.Content, _writeEncoding, replaced, cancellationToken))
        {
            await KeepReplacedIfChangedAsync(note, relative, expected, replaced, pass, cancellationToken);
        }

        FileInfo written = new(full);
        await RecordAsync(note.Id, pass, relative, ContentHash.Of(note.Content), note.UpdatedUtc, written.Length, written.LastWriteTimeUtc, cancellationToken);
        pass.Written++;
        return true;
    }

    /// <summary>Imports the file into the note. False when the file changed under a fallback write and must be decided again.</summary>
    private async Task<bool> ImportTheirsAsync(
        Note note, string relative, string full, FileSnapshot file, SyncPass pass, CancellationToken cancellationToken)
    {
        if (IsNoteBeingEdited?.Invoke(note.Id) == true)
        {
            pass.Skipped++;
            log.Info($"FolderSyncService - note has unsaved edits; import deferred - NoteId={note.Id}");
            return true;
        }

        if (!TryDecode(file.Bytes!, out var text))
        {
            pass.Skipped++;
            pass.Unsyncable++;
            log.Warn($"FolderSyncService - file is not valid UTF-8; not imported, left untouched - NoteId={note.Id}");
            return true;
        }

        var result = await notes.TryRewriteAsync(
            note.Id,
            text,
            LineFunctionCodec.Remap(note.Content, note.LineFunctions, text),
            note.UpdatedUtc,
            NoteVersionReason.BeforeSyncImport,
            cancellationToken);
        switch (result.Outcome)
        {
            case RewriteOutcome.Applied:
                await RecordAsync(note.Id, pass, relative, file.Hash, result.UpdatedUtc, file.Length, file.MtimeUtc, cancellationToken);
                pass.Imported++;
                log.Info($"FolderSyncService - file imported into note - NoteId={note.Id}");
                break;

            case RewriteOutcome.NothingToChange:
                // The file is the agreed base now; if the note still differs, the next pass writes it out.
                await RecordAsync(note.Id, pass, relative, file.Hash, note.UpdatedUtc, file.Length, file.MtimeUtc, cancellationToken);
                break;

            case RewriteOutcome.Stale:
                pass.Skipped++;
                log.Info($"FolderSyncService - note changed during import; decided again next pass - NoteId={note.Id}");
                break;

            case RewriteOutcome.NoteMissing:
                break;

            case RewriteOutcome.TooLargeToKeep:
                // The note's text could not be kept as a version, so it must not be replaced. Keep both sides as a
                // conflict instead: the file's text goes to the two conflict copies and the note is written out.
                log.Warn($"FolderSyncService - note too large to keep a version of; file kept as a conflict copy instead - NoteId={note.Id}");
                return await ResolveConflictAsync(note, relative, full, file, pass, cancellationToken);

            case RewriteOutcome.LinkedFile:
                // Not reached by the pass, which skips linked notes; refused by the store all the same.
                pass.Skipped++;
                log.Info($"FolderSyncService - note is linked to a file; not imported - NoteId={note.Id}");
                break;

            default:
                throw new InvalidOperationException($"Unhandled rewrite outcome {result.Outcome}.");
        }

        return true;
    }

    private async Task<bool> ResolveConflictAsync(Note note, string relative, string full, FileSnapshot file, SyncPass pass, CancellationToken cancellationToken)
    {
        if (!IsRootPresent(pass))
        {
            return true;
        }

        if (_preservedConflicts.Contains((note.Id, file.Hash)))
        {
            // This exact text is already in both conflict folders: only the main write is still owed.
            log.Info($"FolderSyncService - conflict already copied this session; retrying the write only - NoteId={note.Id}");
            return await WriteOursAsync(note, relative, full, file, pass, cancellationToken);
        }

        // Both copies before the main file is touched: a failure here throws and leaves the file as it was.
        await PreserveTheirsAsync(note.Id, relative, file.Bytes!, pass, cancellationToken);
        _preservedConflicts.Add((note.Id, file.Hash));
        log.Warn($"FolderSyncService - both sides changed; file copied twice, note kept and written - NoteId={note.Id}");

        return await WriteOursAsync(note, relative, full, file, pass, cancellationToken);
    }

    /// <summary>Writes the file's text into both conflict folders and counts a conflict.</summary>
    private async Task PreserveTheirsAsync(Guid noteId, string relative, byte[] bytes, SyncPass pass, CancellationToken cancellationToken)
    {
        var stamp = NowUtc.ToString(AppConstants.SYNC_CONFLICT_TIMESTAMP_FORMAT, CultureInfo.InvariantCulture);
        var extension = AppConstants.SYNC_FILE_EXTENSION;

        var syncConflicts = Path.Combine(pass.Root, AppConstants.SYNC_CONFLICTS_DIRECTORY_NAME);
        Directory.CreateDirectory(syncConflicts);
        var syncCopy = UniquePath(syncConflicts, string.Format(
            CultureInfo.InvariantCulture, CONFLICT_COPY_FORMAT, Path.GetFileNameWithoutExtension(relative), stamp, extension));

        Directory.CreateDirectory(paths.ConflictsDirectory);
        var dataCopy = UniquePath(paths.ConflictsDirectory, string.Format(
            CultureInfo.InvariantCulture, DATA_CONFLICT_COPY_FORMAT, noteId, stamp, extension));

        await WriteNewFileAsync(syncCopy, bytes, cancellationToken);
        await WriteNewFileAsync(dataCopy, bytes, cancellationToken);

        pass.Conflicts++;
        pass.LastConflictPath = syncCopy;
    }

    /// <summary>
    /// Checks the file a write just swapped out. The pass's own bytes are deleted; anything else was written by
    /// someone else between the re-check and the swap, and is kept as a conflict copy.
    /// </summary>
    private async Task KeepReplacedIfChangedAsync(
        Note note, string relative, FileSnapshot expected, string replaced, SyncPass pass, CancellationToken cancellationToken)
    {
        var previous = await ReadFileAsync(replaced, cancellationToken);
        if (previous.Exists && !previous.TooLarge && expected.Exists && !expected.TooLarge && previous.Hash == expected.Hash)
        {
            AtomicFile.TryDelete(replaced);
            return;
        }

        if (previous.TooLarge)
        {
            // Too large to copy through memory: move it, as it is, into the sync folder's conflict folder.
            var syncConflicts = Path.Combine(pass.Root, AppConstants.SYNC_CONFLICTS_DIRECTORY_NAME);
            Directory.CreateDirectory(syncConflicts);
            var stamp = NowUtc.ToString(AppConstants.SYNC_CONFLICT_TIMESTAMP_FORMAT, CultureInfo.InvariantCulture);
            var target = UniquePath(syncConflicts, string.Format(
                CultureInfo.InvariantCulture, CONFLICT_COPY_FORMAT, Path.GetFileNameWithoutExtension(relative), stamp, AppConstants.SYNC_FILE_EXTENSION));
            File.Move(replaced, target);
            pass.Conflicts++;
            pass.LastConflictPath = target;
        }
        else if (previous.Exists)
        {
            await PreserveTheirsAsync(note.Id, relative, previous.Bytes!, pass, cancellationToken);
            AtomicFile.TryDelete(replaced);
        }

        log.Warn($"FolderSyncService - file changed during the write; the replaced text kept as a conflict copy - NoteId={note.Id}");
    }

    private async Task KeepOrMoveAsync(
        Note note, SyncFileState row, string full, FileSnapshot file, string? segment, SyncPass pass, CancellationToken cancellationToken)
    {
        if (NeedsMove(row.RelativePath, segment, note.Title, note.Id))
        {
            // UpToDate means the file still holds exactly what sync last wrote, so moving it loses nothing.
            var target = await SyncFileNamer.ChooseAsync(
                pass.Root, pass.FolderKey, segment, note.Title, note.Id, requireFreeOnDisk: true, state, cancellationToken);
            var targetFull = SyncFolderValidator.ResolveInside(pass.Root, target);
            if (targetFull != null && EnsureParentDirectory(targetFull, pass))
            {
                File.Move(full, targetFull, overwrite: false);

                FileInfo moved = new(targetFull);
                await RecordAsync(note.Id, pass, target, row.SyncedHash, note.UpdatedUtc, moved.Length, moved.LastWriteTimeUtc, cancellationToken);
                pass.Renamed++;
                log.Info($"FolderSyncService - unchanged file moved to follow its note - NoteId={note.Id}");
                return;
            }
        }

        if (row.SyncedUpdatedUtc != note.UpdatedUtc || row.FileLength != file.Length || row.FileMtimeUtc != file.MtimeUtc)
        {
            await RecordAsync(note.Id, pass, row.RelativePath, row.SyncedHash, note.UpdatedUtc, file.Length, file.MtimeUtc, cancellationToken);
        }
    }

    private Task RecordAsync(
        Guid noteId, SyncPass pass, string relative, long hash, DateTime updatedUtc, long length, DateTime mtimeUtc, CancellationToken cancellationToken) =>
        state.UpsertAsync(new SyncFileState(noteId, pass.FolderKey, relative, hash, updatedUtc, length, mtimeUtc), cancellationToken);

    /// <summary>Creates the note's directory under the sync folder, but only while the sync folder itself exists.</summary>
    private bool EnsureParentDirectory(string full, SyncPass pass)
    {
        if (!IsRootPresent(pass))
        {
            return false;
        }

        var parent = Path.GetDirectoryName(full);
        if (parent != null && !Directory.Exists(parent))
        {
            Directory.CreateDirectory(parent);
        }

        return true;
    }

    private static async Task<FileSnapshot> ReadFileAsync(string full, CancellationToken cancellationToken)
    {
        FileInfo info = new(full);
        if (!info.Exists)
        {
            return FileSnapshot.Missing;
        }

        if (info.Length > AppConstants.MAX_SYNC_FILE_BYTES)
        {
            return new(Exists: true, TooLarge: true, Bytes: null, Hash: 0, info.Length, info.LastWriteTimeUtc);
        }

        var bytes = await File.ReadAllBytesAsync(full, cancellationToken);
        if (bytes.LongLength > AppConstants.MAX_SYNC_FILE_BYTES)
        {
            return new(Exists: true, TooLarge: true, Bytes: null, Hash: 0, bytes.LongLength, info.LastWriteTimeUtc);
        }

        return new(Exists: true, TooLarge: false, bytes, ContentHash.OfFileBytes(bytes), info.Length, info.LastWriteTimeUtc);
    }

    private static bool TryDecode(byte[] bytes, out string text)
    {
        try
        {
            text = _strictEncoding.GetString(ContentHash.WithoutBom(bytes));
            return true;
        }
        catch (DecoderFallbackException)
        {
            // Reported by the caller as skipped: a file that is not UTF-8 is never imported or rewritten.
            text = string.Empty;
            return false;
        }
    }

    private static async Task WriteNewFileAsync(string path, byte[] bytes, CancellationToken cancellationToken)
    {
        await using FileStream stream = new(
            path, FileMode.CreateNew, FileAccess.Write, FileShare.None, AppConstants.FILE_STREAM_BUFFER_BYTES, FileOptions.Asynchronous);
        await stream.WriteAsync(bytes, cancellationToken);
        stream.Flush(flushToDisk: true);
    }

    private static string UniquePath(string directory, string fileName)
    {
        var path = Path.Combine(directory, fileName);
        if (!File.Exists(path))
        {
            return path;
        }

        var unique = string.Format(
            CultureInfo.InvariantCulture, UNIQUE_SUFFIX_FORMAT, Path.GetFileNameWithoutExtension(fileName), Guid.NewGuid(), Path.GetExtension(fileName));
        return Path.Combine(directory, unique);
    }

    /// <summary>A file as one pass read it.</summary>
    private readonly record struct FileSnapshot(bool Exists, bool TooLarge, byte[]? Bytes, long Hash, long Length, DateTime MtimeUtc)
    {
        public static FileSnapshot Missing { get; } = new(Exists: false, TooLarge: false, Bytes: null, Hash: 0, Length: 0, MtimeUtc: default);

        public bool SameContentAs(FileSnapshot other) =>
            Exists == other.Exists && (!Exists || (!TooLarge && !other.TooLarge && Hash == other.Hash));
    }

    /// <summary>One pass's folder, folder names and counters.</summary>
    private sealed class SyncPass(string root, string folderKey, IReadOnlyDictionary<Guid, string> folderNames)
    {
        public string Root { get; } = root;

        public string FolderKey { get; } = folderKey;

        public IReadOnlyDictionary<Guid, string> FolderNames { get; } = folderNames;

        public HashSet<Guid> Processed { get; } = [];

        public SyncProblem Problem { get; set; }

        public string? LastConflictPath { get; set; }

        public int Written { get; set; }

        public int Imported { get; set; }

        public int Conflicts { get; set; }

        public int Renamed { get; set; }

        public int Deleted { get; set; }

        public int Skipped { get; set; }

        public int Errors { get; set; }

        /// <summary>Files skipped for a reason that will not go away by itself: too large, or not UTF-8.</summary>
        public int Unsyncable { get; set; }
    }
}
