using Avalonia.Controls;
using NotPad.Core;
using NotPad.Core.Capture;
using NotPad.Core.Data;
using NotPad.Core.Data.Ef;
using NotPad.Core.Hotkeys;
using NotPad.Core.Imaging;
using NotPad.Core.Recording;
using NotPad.Core.Services;
using NotPad.Core.Spelling;
using NotPad.Core.Storage;
using NotPad.Core.Sync;
using NotPad.Services;

namespace NotPad;

/// <summary>The composition root. Everything the application owns is constructed here, once.</summary>
/// <remarks>
/// <para>
/// <b>There is no dependency-injection container, and that is a decision rather than an
/// oversight.</b> Sixteen services, one lifetime, zero runtime reflection — which matters under
/// <c>PublishSingleFile</c>, where a container's assembly scanning is exactly the thing that
/// breaks. The whole graph is visible in one constructor that the compiler type-checks, and the
/// construction order is strictly leaf to root, so a dependency that does not exist yet is a
/// build error rather than a null at startup.
/// </para>
/// <para>
/// <b><see cref="MainWindow"/> is settable and that is the one piece of mutable state here.</b>
/// The dialog and clipboard services need an owner window, and no window can exist before the
/// services that the window's ViewModel is built from. They therefore receive a function that
/// reads this property at call time, which also means a replaced main window is not a special
/// case.
/// </para>
/// <para>
/// <b><see cref="Dispose"/> tears down the thumbnail cache and the connection pool.</b>
/// <see cref="FileLogSink"/> opens, appends and closes per line on purpose — a buffered writer
/// would lose its buffer in exactly the crash the log exists to explain — so it has nothing to
/// release.
/// </para>
/// <para>
/// <b>Nothing constructed here may touch the Avalonia platform.</b> This constructor runs on a
/// thread-pool thread so the grammar corpus does not block the first frame, which means every
/// static initialiser it reaches runs there too. The closest call is
/// <see cref="ClipboardService"/>'s cached encoder options, which were checked and are a plain
/// options object with no platform-interface resolution behind them.
/// </para>
/// </remarks>
internal sealed class AppServices : IDisposable
{
    /// <summary>Startup waits at most this long for recovered recordings to be made seekable.</summary>
    private const int RECOVERY_BUDGET_MS = 60_000;
    private const string REMUX_SUFFIX = ".faststart.part";

    /// <summary>Shutdown waits at most this long for the background start-up work to notice cancellation.</summary>
    private const int MAINTENANCE_STOP_WAIT_MS = 2_000;

    private readonly CancellationTokenSource _shutdown = new();
    private readonly HunspellSpellChecker _spellChecker;
    private readonly FolderSyncService _folderSync;
    private Task? _maintenance;
    private bool _disposed;

    public AppServices()
    {
        Paths = new AppPaths();
        Log = new FileLogSink(Paths);

        ConnectionFactory = new NotPadDbContextFactory(Paths);
        Migrator = new DatabaseMigrator(ConnectionFactory, Log);
        AppMeta = new AppMetaRepository(ConnectionFactory);

        var noteRepository = new NoteRepository(ConnectionFactory);
        var attachmentRepository = new AttachmentRepository(ConnectionFactory);
        var quickNoteRepository = new QuickNoteRepository(ConnectionFactory);
        var fileStore = new AttachmentFileStore(Paths, Log);
        var codec = new SkiaImageCodec();
        // The token store is what stops a Wayland user approving the screen-share dialog before
        // every single recording, and it needs the metadata table, which exists by this point.
        var captureFactory = new ScreenCaptureFactory(codec, new AppMetaScreenCastTokenStore(AppMeta, Log), Log);
        var hotkeyFactory = new GlobalHotkeyBackendFactory(Log);

        NoteRows = noteRepository;
        AttachmentRows = attachmentRepository;
        FileStore = fileStore;
        Codec = codec;
        Mp4Exporter = new Mp4Exporter(codec, Log);

        // Reads the whole embedded TextMate grammar and theme corpus, so it is built exactly once
        // and then served from frozen lookups for the lifetime of the process.
        Languages = new LanguageCatalog();

        QuickNoteRows = quickNoteRepository;
        NoteVersions = new NoteVersionRepository(ConnectionFactory);
        SyncState = new SyncStateRepository(ConnectionFactory);
        var folderRepository = new NoteFolderRepository(ConnectionFactory);
        NoteFolders = new NoteFolderService(folderRepository, noteRepository, TimeProvider.System, Log);
        Notes = new NoteService(
            noteRepository,
            attachmentRepository,
            quickNoteRepository,
            fileStore,
            Paths,
            Languages,
            Log,
            NoteVersions,
            TimeProvider.System);

        // Both only store their arguments here; the dictionary and the preferences load in the background after start.
        _spellChecker = new HunspellSpellChecker(Paths.UserDictionaryPath, Log);
        SpellingPreferences = new SpellingPreferencesStore(AppMeta, Log);
        _folderSync = new FolderSyncService(noteRepository, Notes, SyncState, AppMeta, Paths, TimeProvider.System, Log, folderRepository);
        Attachments = new AttachmentService(attachmentRepository, noteRepository, fileStore, Paths, Log);
        Capabilities = new FfmpegCapabilities(Log, TimeProvider.System);
        Capture = new CaptureService(captureFactory, codec, fileStore, Paths, Capabilities, Log);

        Dialogs = new DialogService(() => DialogOwner?.Invoke() ?? MainWindow, Log);
        Clipboard = new ClipboardService(() => MainWindow, Log);
        Theme = new ThemeController(AppMeta, Log);
        Shell = new ShellService(Paths, Log);
        Thumbnails = new ThumbnailService(Paths, fileStore, codec, Log);

        // Constructed here and attached later. Its constructor stores two references and calls
        // nothing, so it keeps this class's promise that nothing built on the pool touches the
        // Avalonia platform: the backend is created inside Attach, on the UI thread, because the
        // X11 connection must be opened by the thread that hands it on and the Windows registration
        // needs a window handle that does not exist yet.
        Hotkeys = new GlobalHotkeyService(hotkeyFactory, Log);
    }

    /// <summary>Set by <c>App</c> once the shell window exists. Read by the dialog and clipboard seams.</summary>
    public Window? MainWindow { get; set; }

    /// <summary>The owner for dialogs; the shell brings itself back from the tray first, so a dialog is never invisible.</summary>
    public Func<Window?>? DialogOwner { get; set; }

    public IAppPaths Paths { get; }

    public ILogSink Log { get; }

    public NotPadDbContextFactory ConnectionFactory { get; }

    public DatabaseMigrator Migrator { get; }

    public IAppMetaRepository AppMeta { get; }

    /// <summary>Row access for the one case the note service cannot serve: opening a closed note.</summary>
    /// <remarks>
    /// Reopening a tab needs that single note, and the service's only route to a <c>Note</c> is
    /// <c>RestoreOpenTabsAsync</c>, which loads the body of every open note to answer it.
    /// </remarks>
    public INoteRepository NoteRows { get; }

    /// <summary>Row access for the one thing the attachment service does not offer: a count.</summary>
    /// <remarks>
    /// Correcting one note's badge after a screenshot is a single indexed <c>COUNT(*)</c>. Going
    /// through the service instead would list every attachment row on the note to measure the list.
    /// </remarks>
    public IAttachmentRepository AttachmentRows { get; }

    public IQuickNoteRepository QuickNoteRows { get; }

    public INoteVersionRepository NoteVersions { get; }

    /// <summary>Folder sync's per-note state.</summary>
    public ISyncStateRepository SyncState { get; }

    public IAttachmentFileStore FileStore { get; }

    /// <summary>The image codec, used by the recording player to decode frames off the UI thread.</summary>
    public IImageCodec Codec { get; }

    public Mp4Exporter Mp4Exporter { get; }

    public LanguageCatalog Languages { get; }

    public INoteService Notes { get; }

    /// <summary>Note folders: create, rename, delete (notes move to Unfiled) and filing a note.</summary>
    public INoteFolderService NoteFolders { get; }

    public IAttachmentService Attachments { get; }

    /// <summary>The Hunspell checker with the user dictionary. Not ready until its background load finishes.</summary>
    public ISpellChecker Spelling => _spellChecker;

    /// <summary>The global spell-check switch.</summary>
    public SpellingPreferencesStore SpellingPreferences { get; }

    /// <summary>Two-way Markdown mirror of the notes; started in the background after start-up.</summary>
    public IFolderSyncService Sync => _folderSync;

    /// <summary>
    /// Lets folder sync's background passes start. Call once the shell has attached to <see cref="Sync"/> and its
    /// database watcher is running, so the first pass's result is shown and its imports reach open tabs. Idempotent.
    /// </summary>
    public void AllowSyncPasses() => _folderSync.AllowPasses();

    public ICaptureService Capture { get; }

    /// <summary>The recorder's ffmpeg probes, shared by every recording and pre-warmed at startup.</summary>
    public FfmpegCapabilities Capabilities { get; }

    public IDialogService Dialogs { get; }

    public IClipboardService Clipboard { get; }

    /// <summary>Owns the light/dark theme choice: applies it live and persists it.</summary>
    public ThemeController Theme { get; }

    public IShellService Shell { get; }

    public IThumbnailService Thumbnails { get; }

    /// <summary>The system-wide capture chords. A property because <c>App</c> is its only consumer.</summary>
    /// <remarks>
    /// It has no interface: nothing substitutes it, so it does not get one.
    /// The substitutable seam is <c>IGlobalHotkeyBackend</c>, one layer down, which is where the
    /// three platform implementations and the tests are.
    /// </remarks>
    public GlobalHotkeyService Hotkeys { get; }

    /// <summary>Creates the data folder, migrates, and sweeps what a previous crash left behind.</summary>
    /// <remarks>
    /// <para>
    /// The order is load-bearing. The write probe runs before the migrator so a read-only folder
    /// produces "the folder cannot be written to" rather than an opaque SQLite error. Staging is
    /// swept before the orphan sweep because a recording killed mid-flight leaves its partial file
    /// in <c>tmp/</c>, and the orphan sweep only looks at <c>attachments/</c>.
    /// </para>
    /// </remarks>
    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        Paths.EnsureCreated();
        await ConnectionFactory.EnsureWritableAsync(cancellationToken);
        await Migrator.MigrateAsync(cancellationToken);

        RecoveredRecordingCount = await RecoverAbandonedRecordingsAsync(cancellationToken);
        var stagingRemoved = FileStore.SweepStaging();
        var orphansRemoved = await Attachments.SweepOrphansAsync(cancellationToken);

        Log.Info(
            $"AppServices - Started. Root={Paths.RootDirectory} StagingSwept={stagingRemoved} OrphansSwept={orphansRemoved} Recovered={RecoveredRecordingCount}");

        // Started last and not awaited: the dictionary load must not hold up the first frame. The task is kept so
        // Dispose can stop it before the connection pool goes.
        _maintenance = Task.Run(() => StartSpellingAndSyncAsync(_shutdown.Token), CancellationToken.None);
    }

    /// <summary>Loads the sync preferences and starts the sync loop while the dictionary loads alongside.</summary>
    /// <remarks>
    /// The preferences are a millisecond read and go first: queued behind the seconds-long dictionary load, a Settings
    /// window opened early showed sync off. The dictionary load is shared and ignores cancellation, so shutdown stops
    /// <i>waiting</i> for it (<c>WaitAsync</c>) rather than blocking the UI thread until it finishes; the resulting
    /// <see cref="OperationCanceledException"/> is the cancelled outcome <see cref="StopMaintenance"/> expects.
    /// </remarks>
    private async Task StartSpellingAndSyncAsync(CancellationToken cancellationToken)
    {
        var spelling = _spellChecker.LoadAsync(cancellationToken);
        await StartSyncAsync(cancellationToken);
        await spelling.WaitAsync(cancellationToken);
    }

    private async Task StartSyncAsync(CancellationToken cancellationToken)
    {
        try
        {
            await _folderSync.LoadAsync(cancellationToken);
        }
        catch (DataStoreException exception)
        {
            Log.Error($"AppServices - sync preferences could not be read; folder sync stays off this session - Failure={exception.Failure}", exception);
            return;
        }

        if (cancellationToken.IsCancellationRequested)
        {
            return;   // shutting down: starting the loop now would outlive Dispose
        }

        NoteFolders.FoldersChanged += OnFoldersChanged;
        _folderSync.Start();
    }

    /// <summary>A renamed, deleted or refiled folder moves files, and no note's timestamp says so.</summary>
    private void OnFoldersChanged(object? sender, EventArgs e) => _folderSync.RequestPass();

    /// <summary>How many recordings the last start found abandoned in <c>tmp/</c> and moved to <c>recovered/</c>.</summary>
    public int RecoveredRecordingCount { get; private set; }

    /// <summary>The folder those recordings were moved to.</summary>
    public string RecoveredDirectory => Path.Combine(Paths.RootDirectory, AppConstants.RECOVERED_DIRECTORY_NAME);

    /// <summary>
    /// ffmpeg writes a recording into <c>tmp/</c> and it is committed on stop. If the process died
    /// before that, the file is complete up to its last fragment and is the user's work; it is
    /// moved aside where nothing sweeps it, made seekable when ffmpeg is at hand, and the user is
    /// told to import it.
    /// </summary>
    /// <remarks>
    /// The remux is bounded by <see cref="RECOVERY_BUDGET_MS"/> in total, so a folder of huge or
    /// pathological files cannot hold startup hostage; whatever is not remuxed in time stays
    /// fragmented, which still plays.
    /// </remarks>
    private async Task<int> RecoverAbandonedRecordingsAsync(CancellationToken cancellationToken)
    {
        if (!Directory.Exists(Paths.TempDirectory))
        {
            return 0;
        }

        List<string> recovered = [];
        foreach (var path in Directory.EnumerateFiles(Paths.TempDirectory, "*" + AppConstants.MP4_EXTENSION))
        {
            try
            {
                // A jump clip is a disposable cut of an attachment the user already has, not an abandoned recording.
                if (Path.GetFileName(path).StartsWith(VideoJump.CLIP_PREFIX, StringComparison.Ordinal))
                {
                    File.Delete(path);
                    continue;
                }

                if (new FileInfo(path).Length == 0)
                {
                    File.Delete(path);
                    continue;
                }

                Directory.CreateDirectory(RecoveredDirectory);
                var destination = Path.Combine(RecoveredDirectory, Path.GetFileName(path));
                File.Move(path, destination, overwrite: false);
                recovered.Add(destination);
            }
            catch (IOException exception)
            {
                Log.Warn($"AppServices - an abandoned recording could not be recovered. Path={path} Error={exception.Message}");
            }
        }

        if (recovered.Count == 0)
        {
            return 0;
        }

        Log.Warn($"AppServices - recovered {recovered.Count} abandoned recording(s) into {RecoveredDirectory}");

        var ffmpeg = Mp4Exporter.FindFfmpeg();
        if (ffmpeg != null)
        {
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            budget.CancelAfter(RECOVERY_BUDGET_MS);
            foreach (var path in recovered)
            {
                if (budget.IsCancellationRequested)
                {
                    break;
                }

                await MakeSeekableAsync(ffmpeg, path, budget.Token);
            }
        }

        return recovered.Count;
    }

    private async Task MakeSeekableAsync(string ffmpeg, string path, CancellationToken cancellationToken)
    {
        var staging = path + REMUX_SUFFIX;
        var result = await Mp4Finalizer.FinalizeAsync(ffmpeg, path, staging, Log, cancellationToken);
        if (result.Outcome is not (Mp4FinalizeOutcome.Progressive or Mp4FinalizeOutcome.ProgressiveVideoOnly))
        {
            Log.Info($"AppServices - recovered recording left fragmented. File={Path.GetFileName(path)} Outcome={result.Outcome}");
            return;
        }

        try
        {
            File.Move(staging, path, overwrite: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Log.Warn($"AppServices - recovered recording left fragmented; the remux could not replace it. File={Path.GetFileName(path)} Error={exception.Message}");
            try
            {
                File.Delete(staging);
            }
            catch (Exception deleteException) when (deleteException is IOException or UnauthorizedAccessException)
            {
                Log.Warn($"AppServices - remux leftover could not be removed. File={Path.GetFileName(staging)} Error={deleteException.Message}");
            }
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        // First, and before anything else is torn down: the chords have to stop being able to start
        // a capture on an application that is exiting. Normally the shell's own close released them
        // already, and this is the backstop for a window that never opened at all — the corrupt
        // database "Quit" path.
        Hotkeys.Dispose();

        // Maintenance first, so the start-up task cannot start the sync loop after it has been stopped.
        StopMaintenance();
        NoteFolders.FoldersChanged -= OnFoldersChanged;
        StopSync();
        _spellChecker.Dispose();
        Thumbnails.Dispose();

        // Pooled connections keep the database file and its write-ahead log open until the process
        // exits. That is invisible to the shipping application and immediately visible to the first
        // test or tool that builds one of these against a temp folder and then tries to delete it.
        NotPadDbContextFactory.ClearPools();
        _shutdown.Dispose();
    }

    /// <summary>Stops the sync loop, off the UI thread's context so its continuations cannot wait on this one.</summary>
    private void StopSync()
    {
        try
        {
            if (!Task.Run(() => _folderSync.DisposeAsync().AsTask(), CancellationToken.None).Wait(AppConstants.SYNC_STOP_WAIT_MS))
            {
                Log.Warn("AppServices - folder sync still stopping at shutdown; it is abandoned");
            }
        }
        catch (AggregateException ex)
        {
            Log.Warn($"AppServices - folder sync ended with an error at shutdown - Error={ex.InnerException?.GetType().Name}");
        }
    }

    /// <summary>Cancels the background start-up work and waits briefly, so it is not mid-statement when the pool is cleared.</summary>
    private void StopMaintenance()
    {
        _shutdown.Cancel();
        if (_maintenance == null)
        {
            return;
        }

        try
        {
            if (!_maintenance.Wait(MAINTENANCE_STOP_WAIT_MS))
            {
                Log.Warn("AppServices - start-up work (spelling load or sync) still running at shutdown; it is abandoned");
            }
        }
        catch (AggregateException ex) when (ex.InnerExceptions.All(inner => inner is OperationCanceledException))
        {
            Log.Info("AppServices - start-up work stopped for shutdown");
        }
        catch (AggregateException ex)
        {
            Log.Warn($"AppServices - start-up work ended with an error at shutdown - Error={ex.InnerException?.GetType().Name}");
        }
    }
}
