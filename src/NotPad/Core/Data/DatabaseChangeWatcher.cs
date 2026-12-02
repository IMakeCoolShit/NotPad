namespace NotPad.Core.Data;

/// <summary>
/// Raises <see cref="Changed"/> shortly after the notes database changes on disk, so the app can
/// pick up writes made by another process, such as a second copy of the app, while it
/// is open.
/// </summary>
/// <remarks>
/// It watches the database file and its WAL/SHM/journal siblings and debounces the burst of
/// filesystem events one transaction produces into a single notification. It cannot tell this
/// process's own writes from another's, so the consumer must make its refresh cheap and idempotent:
/// a write the app made itself simply finds nothing new to apply.
/// </remarks>
internal sealed class DatabaseChangeWatcher : IDisposable
{
    // Long enough to fold a commit's file events (and a burst of them) into one notification, short
    // enough that an external change shows up promptly.
    private const int DEBOUNCE_MS = 800;

    private readonly FileSystemWatcher _watcher;
    private readonly System.Timers.Timer _debounce;
    private bool _disposed;

    public DatabaseChangeWatcher(string databasePath)
    {
        var fullPath = Path.GetFullPath(databasePath);
        var directory = Path.GetDirectoryName(fullPath)
            ?? throw new ArgumentException($"The database path has no directory: {databasePath}", nameof(databasePath));

        _watcher = new FileSystemWatcher(directory)
        {
            // notpad.db, notpad.db-wal, notpad.db-shm, notpad.db-journal — the whole SQLite set.
            Filter = Path.GetFileName(fullPath) + "*",
            NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName,
            IncludeSubdirectories = false
        };
        _watcher.Changed += OnFileEvent;
        _watcher.Created += OnFileEvent;
        _watcher.Deleted += OnFileEvent;
        _watcher.Renamed += (sender, e) => OnFileEvent(sender, e);

        _debounce = new System.Timers.Timer(DEBOUNCE_MS) { AutoReset = false };
        _debounce.Elapsed += (_, _) => Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Raised on a timer thread once the database has been quiet for the debounce interval.</summary>
    public event EventHandler? Changed;

    /// <summary>Begins watching. Call once, after the first load, so startup does not self-trigger.</summary>
    public void Start() => _watcher.EnableRaisingEvents = true;

    private void OnFileEvent(object sender, FileSystemEventArgs e)
    {
        if (_disposed)
        {
            return;
        }

        // Coalesce the burst of events one commit produces into a single Changed after it settles.
        _debounce.Stop();
        _debounce.Start();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _watcher.Dispose();
        _debounce.Dispose();
    }
}
