namespace NotPad.Core.Sync;

/// <summary>Two-way mirror of every unlinked note to a Markdown file in a folder the user picks.</summary>
internal interface IFolderSyncService
{
    /// <summary>The saved preferences. Read-only by contract: change them through <see cref="ConfigureAsync"/>.</summary>
    public SyncPreferences Preferences { get; }

    /// <summary>The last finished pass, or null before the first.</summary>
    public FolderSyncReport? LastReport { get; }

    /// <summary>Raised after every pass, on the thread that ran it.</summary>
    public event EventHandler<FolderSyncReport>? PassCompleted;

    /// <summary>True when a note has unsaved edits open; an import into it waits for a later pass.</summary>
    public Func<Guid, bool>? IsNoteBeingEdited { get; set; }

    /// <summary>Validates and saves the preferences, then requests a pass.</summary>
    /// <exception cref="SyncConfigurationException">The folder was refused; nothing was saved.</exception>
    public Task<SyncProblem> ConfigureAsync(SyncPreferences preferences, CancellationToken cancellationToken = default);

    /// <summary>Reads the saved preferences. Call once before <see cref="Start"/>.</summary>
    public Task LoadAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Starts the background loop: its first pass runs once <c>AllowPasses</c> (on the service) has been called, then
    /// every interval and shortly after each request.
    /// </summary>
    public void Start();

    /// <summary>Asks for a pass soon. Requests arriving together are coalesced into one.</summary>
    public void RequestPass();

    /// <summary>Runs one pass now, after any pass already running.</summary>
    public Task<FolderSyncReport> RunPassNowAsync(CancellationToken cancellationToken = default);

    /// <summary>The note whose mirrored file <paramref name="fullPath"/> is in the current sync folder, or null.</summary>
    public Task<Guid?> FindMappedNoteAsync(string fullPath, CancellationToken cancellationToken = default);

    /// <summary>Stops the loop, waiting a bounded time for a running pass to notice.</summary>
    public Task StopAsync();
}