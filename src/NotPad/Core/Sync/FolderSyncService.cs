using System.Text;
using NotPad.Core.Data;
using NotPad.Core.Models;
using NotPad.Core.Services;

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
internal sealed partial class FolderSyncService(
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
        catch (Exception exception) when (ExceptionFilters.IsFileAccessFailure(exception))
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
}
