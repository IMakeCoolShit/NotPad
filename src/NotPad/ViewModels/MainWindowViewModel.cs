using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Runtime;
using System.Runtime.ExceptionServices;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using NotPad.Core;
using NotPad.Core.Data;
using NotPad.Core.Imaging;
using NotPad.Core.Instance;
using NotPad.Core.Models;
using NotPad.Core.Services;
using NotPad.Core.Spelling;
using NotPad.Core.Storage;
using NotPad.Core.Sync;
using NotPad.Models;
using NotPad.Services;
using TextMateSharp.Registry;

namespace NotPad.ViewModels;

/// <summary>The shell: tabs, the notes board, the menus and everything shutdown has to finish.</summary>
/// <remarks>
/// <para>
/// <b>Closing a tab is not deleting a note.</b> It sets <c>is_open = 0</c> and the note stays in
/// the side panel forever. The only path in this class that removes anything is
/// <see cref="DeleteNoteAsync"/>, and it is behind a confirmation that names the note and counts
/// its attachments. That separation is the product's central promise.
/// </para>
/// <para>
/// <b>There is no Settings menu and there will not be one.</b> File, Edit, View and Capture is
/// the whole menu bar. The four Capture submenus are the only configurable state in the
/// application, and they live in the menu that uses them.
/// </para>
/// <para>
/// <b>Every command body runs inside <c>ExecuteGuardedAsync</c>.</b> A failure becomes a log line
/// naming the operation and a dialog the user can read, and the application keeps running with
/// their notes intact.
/// </para>
/// <para>
/// <b>The board pages.</b> Everything past the two-hundredth note used to be invisible — and
/// therefore undeletable, because the delete verb only exists on a row the panel never built.
/// </para>
/// </remarks>
internal sealed partial class MainWindowViewModel : ViewModelBase, IShellHost, INoteListCommands, INoteNavigator, INoteWriter, IDisposable
{
    /// <summary>Milliseconds the compositor is given to finish minimising before a capture.</summary>
    private const int CAPTURE_SETTLE_MS = 250;

    /// <summary>Milliseconds of idle typing in the search box before the query runs.</summary>
    private const int SEARCH_DEBOUNCE_MS = 250;

    private const string UNTITLED_FILE_EXTENSION = ".txt";
    private const string TRAY_NOTICE_KEEP_RUNNING = "Keep running";
    private const string TRAY_NOTICE_EXIT = "Exit";
    private const string TRAY_NOTICE_TITLE = "Keep running in the tray";
    private const string TRAY_NOTICE_HIDDEN =
        AppConstants.APP_NAME + " keeps running in the tray so " + AppConstants.SHORTCUT_QUICK_CAPTURE
        + " still works. Use the tray icon or start " + AppConstants.APP_NAME + " again to come back.";

    /// <summary>How long shutdown waits for the quick-note panel's queued writes; a stuck write must not trap the user.</summary>
    private const int QUICK_NOTE_WRITES_SHUTDOWN_WAIT_MS = 5000;

    private const int MAX_RECENTLY_CLOSED_TABS = 50;

    private const int LAST_TAB_SHORTCUT_NUMBER = 9;

    private const string TEMPLATE_ID_FORMAT = "D";

    private const string SYNC_FOLDER_MISSING_MESSAGE = "Sync folder not found. Sync is paused until it is back.";

    internal const string SYNC_FOLDER_INSIDE_DATA_MESSAGE =
        "The sync folder is inside NotPad's data folder, so sync is off. Choose another folder in Settings > Folder sync.";

    internal const string HISTORY_UNAVAILABLE_MESSAGE = "Version history is not kept for a file shown straight from disk.";

    private const string INSERT_TEMPLATE_NO_NOTE_MESSAGE = "Open a note to insert a template into.";

    /// <summary>
    /// The open tabs by note id, for the sync thread. Written only on the UI thread, where tabs are added and removed;
    /// read from the sync pool through <see cref="IsNoteBeingEdited"/>, which is why it is concurrent.
    /// </summary>
    private readonly ConcurrentDictionary<Guid, NoteTabViewModel> _openTabsById = new();

    private IFolderSyncService? _sync;

    /// <summary>"Sync folder is inside the data folder" is said once per session.</summary>
    private bool _syncFolderInsideDataShown;

    /// <summary>"Sync could not handle N file(s)" is said once per session.</summary>
    private bool _syncNeedsAttentionShown;

    /// <summary>"Sync folder not found" is said once per session, not after every pass.</summary>
    private bool _syncFolderMissingShown;

    /// <summary>Note ids in close order, newest last, for Ctrl+Shift+T. Session-only.</summary>
    private readonly List<Guid> _recentlyClosed = [];

    private int _notesRefreshGeneration;

    /// <summary>The tab each scope last had active, so switching back to a folder returns to it. Session only.</summary>
    private readonly Dictionary<NoteListScope, Guid> _activeTabByScope = [];

    /// <summary>Notes this window moved with Move to Folder since the last tab-folder read: their tab leaves the strip instead of being followed.</summary>
    private readonly HashSet<Guid> _movedHere = [];

    /// <summary>The tab <see cref="ActivateTab"/> is switching the dropdown for; read by the scope handler it triggers.</summary>
    private NoteTabViewModel? _activating;

    /// <summary>Bumped per tab-folder read; an older read that finishes after a newer one is discarded.</summary>
    private int _tabFoldersGeneration;

    /// <summary>Bumped per scope change; only the newest choice is written, so rapid switching cannot store a folder passed through.</summary>
    private int _scopePersistGeneration;

    /// <summary>The scope writes, chained, so an older write can never land after a newer one.</summary>
    private Task _scopePersistTail = Task.CompletedTask;

    private readonly INoteService _notes;
    private readonly INoteRepository _noteRows;
    private readonly INoteFolderService _noteFolders;
    private readonly IAttachmentRepository _attachmentRows;
    private readonly IAppMetaRepository _appMeta;
    private readonly LanguageCatalog _languages;
    private readonly IAttachmentFileStore _fileStore;
    private readonly IImageCodec _codec;
    private readonly IThumbnailService _thumbnails;
    private readonly IAttachmentService _attachmentService;
    private readonly IClipboardService _clipboard;
    private QuickCaptureViewModel? _quickCapture;

    /// <summary>
    /// The last append to each note through <see cref="AppendToNoteAsync"/>: its text, and the note's time stamp after a
    /// store append (null after a tab append, whose save time the tab owns). <see cref="RemoveAppendedAsync"/> uses it to
    /// refuse an undo once the note was written after the append, not only once its end stopped matching.
    /// </summary>
    private readonly Dictionary<Guid, (string Appended, DateTime? UpdatedUtc)> _lastAppends = [];

    /// <summary>The one build of the box, shared by every caller, so nobody gets a box whose draft is still loading.</summary>
    private Task<QuickCaptureViewModel>? _quickCaptureBuild;
    private readonly QuickNoteDraftStore _quickNoteDrafts;

    /// <summary>Completes when <see cref="InitializeAsync"/> has finished, whether or not it succeeded.</summary>
    /// <remarks>The hotkeys are taken before the tabs are restored, so a jot can arrive before the Inbox tab could be open.</remarks>
    private readonly TaskCompletionSource _initialized = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly DispatcherTimer _searchTimer;

    /// <summary>Back/Forward between notes, this session only.</summary>
    private readonly NoteNavigationHistory _history = new();

    /// <summary>Set while Back or Forward runs, so the opens it makes are not recorded as new jumps.</summary>
    private bool _navigatingHistory;
    private Task? _shutdownTask;
    private bool _disposed;

    public MainWindowViewModel(
        INoteService notes,
        INoteRepository noteRows,
        INoteFolderService noteFolders,
        IAttachmentRepository attachmentRows,
        IAppMetaRepository appMeta,
        LanguageCatalog languages,
        IAttachmentFileStore fileStore,
        IImageCodec codec,
        IThumbnailService thumbnails,
        IAttachmentService attachmentService,
        AttachmentsPanelViewModel attachments,
        QuickNotesPanelViewModel quickNotes,
        StatusBarViewModel statusBar,
        CaptureOptionsViewModel captureOptions,
        IAppPaths paths,
        IShellService shell,
        IClipboardService clipboard,
        IDialogService dialogs,
        ILogSink log)
        : base(dialogs, log)
    {
        _clipboard = clipboard;
        _paths = paths;
        _shell = shell;
        _notes = notes;
        _noteRows = noteRows;
        _noteFolders = noteFolders;
        _attachmentRows = attachmentRows;
        _appMeta = appMeta;
        _languages = languages;
        _fileStore = fileStore;
        _codec = codec;
        _thumbnails = thumbnails;
        _attachmentService = attachmentService;
        NotesPreferences = new NotesPreferencesStore(appMeta, log);
        _quickNoteDrafts = new QuickNoteDraftStore(paths, log);

        Attachments = attachments;
        QuickNotes = quickNotes;
        QuickNotes.InsertQuickNotes = ids => View?.InsertQuickNotesAsync(ids) ?? Task.CompletedTask;
        StatusBar = statusBar;
        CaptureOptions = captureOptions;

        Attachments.Host = this;
        QuickNotes.Host = new QuickNoteShellHost(
            AppendToNoteAsync,
            CreateUntitledNoteWithTextAsync,
            OpenNoteAsync,
            clipboard.SetTextAsync,
            statusBar.ShowTransientMessage,
            CreateNotePicker);
        Attachments.PropertyChanged += OnAttachmentsPropertyChanged;
        QuickNotes.ReturnFocusRequested += OnQuickNotesReturnFocusRequested;
        Switcher = new QuickSwitcherViewModel(notes, languages, this, dialogs, log);

        List<MenuChoiceViewModel> languageChoices = [];
        foreach (var language in languages.Languages)
        {
            languageChoices.Add(new MenuChoiceViewModel(language.DisplayName, language.Id, SetLanguageCommand));
        }

        Languages = languageChoices;

        _searchTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(SEARCH_DEBOUNCE_MS) };
        _searchTimer.Tick += OnSearchTick;

        Folders = new FolderListViewModel(noteFolders, dialogs, statusBar.ShowTransientMessage, log);
        Folders.ScopeChanged += OnFolderScopeChanged;
        Folders.NotesMoved += OnFolderNotesMoved;
        Folders.FoldersReloaded += OnFoldersReloaded;

        Inbox = new InboxNoteLocator(notes, noteRows, appMeta, log);
        Daily = new DailyNoteCoordinator(notes, noteRows, this, clipboard, TimeProvider.System, statusBar.ShowTransientMessage, log)
        {
            FileNewNote = (noteId, cancellationToken) => FileInScopeAsync(noteId, cancellationToken)
        };

        RightPanel = new RightPanelViewModel(quickNotes, appMeta, dialogs, log)
        {
            Todos = new TodoPanelViewModel(
                (line, column, length) => View?.SelectInLine(line, column, length), statusBar.ShowTransientMessage, dialogs, log),
            IsVisible = IsQuickNotesVisible
        };
    }

    /// <summary>The spell checker the editor squiggles with. Set by the composition root; null leaves text unchecked.</summary>
    [ObservableProperty]
    public partial ISpellChecker? Spelling { get; set; }

    /// <summary>The global "Check spelling" preference. Each note can still opt out on its own.</summary>
    [ObservableProperty]
    public partial bool IsSpellingEnabled { get; set; }

    /// <summary>Version history is kept for notes, not for a file shown straight from disk.</summary>
    public bool CanShowHistory => SelectedTab?.CanShowHistory == true;

    /// <summary>Per-note spell checking applies to prose (plain text, Markdown) in the ordinary editor.</summary>
    public bool CanToggleSpellCheck => SelectedTab is { IsHugeFile: false } tab && ProseLanguages.IsProse(tab.LanguageId);

    /// <summary>
    /// Whether a note has typing not yet in the database. Called by folder sync on its own thread, so it reads a
    /// concurrent map and the tab's volatile flag and never touches the UI thread.
    /// </summary>
    /// <remarks>
    /// A false answer that goes stale a moment later is safe: the import is a conditional rewrite, so the tab's next
    /// autosave comes back stale and its conflict path keeps the typed text.
    /// </remarks>
    public bool IsNoteBeingEdited(Guid noteId) =>
        _openTabsById.TryGetValue(noteId, out var tab) && tab.HasPendingEdits;

    /// <summary>Connects folder sync: it asks which notes are being edited, and its results reach the status strip.</summary>
    public void AttachSync(IFolderSyncService sync)
    {
        if (_sync != null)
        {
            _sync.PassCompleted -= OnSyncPassCompleted;
        }

        _sync = sync;
        sync.IsNoteBeingEdited = IsNoteBeingEdited;
        sync.PassCompleted += OnSyncPassCompleted;
    }

    // Raised on the sync thread.
    private void OnSyncPassCompleted(object? sender, FolderSyncReport report) =>
        Dispatcher.UIThread.Post(() => ShowSyncResult(report));

    /// <summary>
    /// Conflicts stay on screen. A missing folder, a folder inside the data folder, and files sync could not handle
    /// (errors, or files too large or not UTF-8) are each said once per session, so a pass every minute does not nag.
    /// </summary>
    internal void ShowSyncResult(FolderSyncReport report)
    {
        if (_disposed)
        {
            return;
        }

        if (report.Conflicts > 0)
        {
            StatusBar.ShowStickyMessage(string.Create(
                CultureInfo.InvariantCulture,
                $"Sync kept both versions of {report.Conflicts} note(s). Copies are in {AppConstants.SYNC_CONFLICTS_DIRECTORY_NAME}."));
            return;
        }

        if (report.Problem == SyncProblem.FolderMissing && !_syncFolderMissingShown)
        {
            _syncFolderMissingShown = true;
            StatusBar.ShowStickyMessage(SYNC_FOLDER_MISSING_MESSAGE);
            return;
        }

        if (report.Problem == SyncProblem.FolderInsideDataRoot && !_syncFolderInsideDataShown)
        {
            _syncFolderInsideDataShown = true;
            StatusBar.ShowStickyMessage(SYNC_FOLDER_INSIDE_DATA_MESSAGE);
            return;
        }

        if (report.NeedsAttention && !_syncNeedsAttentionShown)
        {
            _syncNeedsAttentionShown = true;
            StatusBar.ShowStickyMessage(string.Create(
                CultureInfo.InvariantCulture,
                $"Sync could not handle {report.Errors + report.Unsyncable} file(s); see Settings > Folder sync."));
        }
    }

    /// <summary>Where quick capture appends by default.</summary>
    public InboxNoteLocator Inbox { get; }

    /// <summary>The side panel's folders: which notes the board lists and which open tabs the strip shows, and where Ctrl+N files a new one.</summary>
    public FolderListViewModel Folders { get; }

    /// <summary>The board and the tab strip follow the chosen folder; the choice is kept for the next start.</summary>
    private void OnFolderScopeChanged(object? sender, EventArgs e)
    {
        ShowTabs(_activating ?? PickTabForScope());
        _ = ExecuteGuardedAsync(() => RefreshNotesAsync(CancellationToken.None), nameof(OnFolderScopeChanged));
        _scopePersistTail = PersistScopeAsync(_scopePersistTail, ++_scopePersistGeneration);
    }

    /// <summary>A note changed folder: its tab may leave or join the strip, and the board may gain or lose it.</summary>
    private void OnFolderNotesMoved(object? sender, EventArgs e)
    {
        if (Folders.LastMovedNoteId is { } movedId)
        {
            _movedHere.Add(movedId);
        }

        _ = ExecuteGuardedAsync(
            async () =>
            {
                await RefreshTabFoldersAsync(CancellationToken.None);
                await RefreshNotesAsync(CancellationToken.None);
            },
            nameof(OnFolderNotesMoved));
    }

    /// <summary>A folder appeared or went: a tab whose folder was not listed may belong elsewhere now.</summary>
    private void OnFoldersReloaded(object? sender, EventArgs e) => ReconcileVisibleTabs();

    /// <summary>Remembers the scope once the previous write has ended, unless a newer choice is already queued.</summary>
    /// <remarks>Fire-and-forget: a failure costs only the choice at the next start, so it is logged. Never throws.</remarks>
    private async Task PersistScopeAsync(Task previous, int generation)
    {
        // WhenAny only waits: the previous write logs its own failure.
        await Task.WhenAny(previous);
        if (generation != _scopePersistGeneration)
        {
            return;
        }

        var scope = Folders.Scope;
        try
        {
            await _appMeta.SetJsonAsync(
                AppConstants.META_KEY_NOTE_LIST_SCOPE, new StoredNoteListScope(scope.Kind, scope.FolderId), CancellationToken.None);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            Log.Warn($"MainWindow - note list scope not saved - Kind={scope.Kind} Reason={exception.GetType().Name}");
        }
    }

    /// <summary>The stored form of <see cref="NoteListScope"/> (the metadata JSON helpers take reference types).</summary>
    private sealed record StoredNoteListScope(NoteListScopeKind Kind, Guid? FolderId)
    {
        public NoteListScope ToScope() => Kind switch
        {
            NoteListScopeKind.Folder when FolderId is { } id => NoteListScope.InFolder(id),
            NoteListScopeKind.Unfiled => NoteListScope.Unfiled,
            _ => NoteListScope.All
        };
    }

    /// <summary>Today's note and the templates.</summary>
    public DailyNoteCoordinator Daily { get; }

    /// <summary>Assigned by the window's code-behind. Null before the window is constructed, and
    /// again after it closes.</summary>
    /// <remarks>
    /// It is nulled on close because <c>ReadBounds</c> against a closed window reads a platform
    /// implementation that is gone: the position degrades to the origin while the size keeps its
    /// last value, and the resulting rectangle looks valid enough to persist. The next launch then
    /// opens the shell jammed into the top-left corner of the primary monitor.
    /// </remarks>
    public IMainWindowView? View { get; set; }

    /// <summary>The window's code-behind reports a failure here so that it reaches the log.</summary>
    /// <remarks>
    /// The code-behind holds no services by design, so a shutdown or viewer failure is handed to
    /// the ViewModel rather than swallowed or sent to a static logger.
    /// </remarks>
    public void ReportViewFailure(string message, Exception exception) =>
        Log.Error($"MainWindow - {message}", exception);

    /// <summary>Every open tab, shown or not; persisted order. The strip shows <see cref="VisibleTabs"/>.</summary>
    public ObservableCollection<NoteTabViewModel> OpenTabs { get; } = [];

    /// <summary>The open tabs the strip shows: those in the folder the dropdown has selected, in <see cref="OpenTabs"/> order.</summary>
    public ObservableCollection<NoteTabViewModel> VisibleTabs { get; } = [];

    public ObservableCollection<NoteListItemViewModel> Notes { get; } = [];

    public AttachmentsPanelViewModel Attachments { get; }

    public QuickNotesPanelViewModel QuickNotes { get; }

    public StatusBarViewModel StatusBar { get; }

    /// <summary>The Ctrl+P overlay.</summary>
    public QuickSwitcherViewModel Switcher { get; }

    /// <summary>Whether Back has somewhere to go. Bound to the Back button's enabled state.</summary>
    public bool CanGoBack => _history.CanGoBack;

    /// <summary>Whether Forward has somewhere to go; only after Back, and cleared by a new jump.</summary>
    public bool CanGoForward => _history.CanGoForward;

    /// <summary>Edit &gt; Insert Template: one entry per "Template: " note, refreshed after every database change.</summary>
    public ObservableCollection<MenuChoiceViewModel> InsertTemplateChoices { get; } = [];

    /// <summary>File &gt; New Note from Template: the same templates as <see cref="InsertTemplateChoices"/>.</summary>
    public ObservableCollection<MenuChoiceViewModel> NewFromTemplateChoices { get; } = [];

    /// <summary>Whether any template note exists; the two template submenus are disabled while none does.</summary>
    [ObservableProperty]
    public partial bool HasTemplates { get; set; }

    /// <summary>The right-hand column's tab container.</summary>
    public RightPanelViewModel RightPanel { get; }

    public CaptureOptionsViewModel CaptureOptions { get; }

    /// <summary>Every language the View menu offers, from the TextMate corpus.</summary>
    /// <remarks>
    /// Built once, in the constructor. The corpus does not change while the app is running, and
    /// rebuilding several hundred menu items on every tab switch would be visible.
    /// </remarks>
    public IReadOnlyList<MenuChoiceViewModel> Languages { get; }

    /// <summary>The grammar registry the editor control needs. Passed through, never used here.</summary>
    public IRegistryOptions TextMateRegistry => _languages.Registry;

    [ObservableProperty]
    public partial NoteTabViewModel? SelectedTab { get; set; }

    /// <summary>The note list row that mirrors the active tab, so the side panel shows where you are.</summary>
    [ObservableProperty]
    public partial NoteListItemViewModel? SelectedNoteItem { get; set; }

    [ObservableProperty]
    public partial string SearchTerm { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool IsSidePanelVisible { get; set; } = true;

    /// <summary>The panel width the user chose, which is what gets persisted.</summary>
    [ObservableProperty]
    public partial double SidePanelWidth { get; set; } = AppConstants.DEFAULT_SIDE_PANEL_WIDTH;

    /// <summary>The width actually given to the grid column. Zero collapses it entirely.</summary>
    /// <remarks>
    /// <para>
    /// <b>The width has to live on the column, not on the child.</b> A <c>GridSplitter</c> writes a
    /// <c>GridLength</c> into the adjacent <c>ColumnDefinition</c>; it cannot write the child's
    /// <c>Width</c>. The panel used to carry a two-way binding on its own width inside an
    /// <c>Auto</c> column, so dragging moved the column while the child stayed put, the binding
    /// never fired back, and the persisted width was always the field initialiser.
    /// </para>
    /// <para>
    /// It is a second property rather than binding <see cref="SidePanelWidth"/> directly because
    /// hiding the panel has to collapse the column to nothing — and writing that zero into the
    /// persisted width would mean F9 permanently forgot how wide the panel was.
    /// </para>
    /// </remarks>
    [ObservableProperty]
    public partial double SidePanelColumnWidth { get; set; } = AppConstants.DEFAULT_SIDE_PANEL_WIDTH;

    [ObservableProperty]
    public partial int EditorFontSize { get; set; } = AppConstants.DEFAULT_EDITOR_FONT_SIZE;

    /// <summary>Line numbers in the editor gutter. Off by default; this is a notepad, not an IDE.</summary>
    [ObservableProperty]
    public partial bool ShowLineNumbers { get; set; }

    /// <summary>The function column beside the line numbers (To do, Done...). Shown by default; hiding it keeps the functions.</summary>
    [ObservableProperty]
    public partial bool ShowFunctionColumn { get; set; } = true;

    /// <summary>The monospace face instead of the writing face. Off by default, for the same reason.</summary>
    [ObservableProperty]
    public partial bool UseMonospaceFont { get; set; }

    /// <summary>Keeps the window above other applications; persisted.</summary>
    [ObservableProperty]
    public partial bool AlwaysOnTop { get; set; }

    /// <summary>
    /// What the window's Topmost follows: Always on Top, except while recording, so the shell never
    /// sits over the area being recorded or over the recording indicator.
    /// </summary>
    public bool IsWindowTopmost => AlwaysOnTop && !Attachments.IsRecording;

    partial void OnAlwaysOnTopChanged(bool value) => OnPropertyChanged(nameof(IsWindowTopmost));

    private void OnAttachmentsPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(AttachmentsPanelViewModel.IsRecording))
        {
            OnPropertyChanged(nameof(IsWindowTopmost));
        }
    }

    /// <summary>How many notes match the current search, including the ones not yet shown.</summary>
    [ObservableProperty]
    public partial int TotalNoteCount { get; set; }

    public bool HasSelectedTab => SelectedTab != null;

    /// <summary>The rich-editor toolbar applies to notes, not to a huge file's own editor, so it hides there.</summary>
    /// <summary>The editor toolbar and status extras apply to any editable tab, huge or not (but not while streaming).</summary>
    public bool IsEditorActive => SelectedTab is { IsStreaming: false };

    /// <summary>Zero while the panel is hidden, so the collapsed column keeps no minimum.</summary>
    public double SidePanelMinWidth => IsSidePanelVisible ? AppConstants.MIN_SIDE_PANEL_WIDTH : 0d;

    /// <summary>The chevron on the handle: points the way the panel will move.</summary>
    public string SidePanelHandleGlyph => IsSidePanelVisible ? "‹" : "›";

    /// <summary>The quick notes panel on the right. Hidden by default; F10 or its handle shows it.</summary>
    [ObservableProperty]
    public partial bool IsQuickNotesVisible { get; set; }

    public string QuickNotesHandleGlyph => IsQuickNotesVisible ? "›" : "‹";

    public double QuickNotesPanelWidth => AppConstants.QUICK_NOTES_PANEL_WIDTH;

    partial void OnIsQuickNotesVisibleChanged(bool value)
    {
        OnPropertyChanged(nameof(QuickNotesHandleGlyph));
        RightPanel.IsVisible = value;
    }

    /// <summary>True when the board is showing fewer notes than match the search.</summary>
    public bool HasMoreNotes => Notes.Count < TotalNoteCount;

    /// <summary>"Showing 200 of 5312", shown only while something is being withheld.</summary>
    public string NoteCountText =>
        string.Create(CultureInfo.InvariantCulture, $"Showing {Notes.Count} of {TotalNoteCount}");

    /// <summary>Restores the previous session: tabs, selection, panel geometry and capture options.</summary>
    /// <remarks>
    /// <para>
    /// An untitled note is created only when the database holds no notes at all, which is the
    /// plan's rule. A user who deliberately closed every tab gets an empty editor area and their
    /// board intact, rather than having a tab reopened for them that they just dismissed.
    /// </para>
    /// </remarks>
    public async Task InitializeAsync(string? startupFilePath, CancellationToken cancellationToken = default)
    {
        try
        {
            await InitializeCoreAsync(startupFilePath, cancellationToken);
        }
        finally
        {
            _initialized.TrySetResult();
        }
    }

    /// <summary>Completes when the first load has finished; a write that needs the restored tabs waits for it.</summary>
    internal Task WhenInitializedAsync() => _initialized.Task;

    private async Task InitializeCoreAsync(string? startupFilePath, CancellationToken cancellationToken)
    {
        await NotesPreferences.LoadAsync(cancellationToken);
        await CaptureOptions.LoadAsync(cancellationToken);
        Attachments.RefreshCaptureSupport();

        await RestoreLayoutAsync(cancellationToken);

        var restored = await _notes.RestoreOpenTabsAsync(cancellationToken);
        foreach (var note in restored)
        {
            AddTab(note);
        }

        if (!string.IsNullOrWhiteSpace(startupFilePath))
        {
            await OpenStartupPathAsync(startupFilePath, cancellationToken);
        }

        if (OpenTabs.Count == 0)
        {
            var matches = await _notes.CountNotesAsync(null, cancellationToken);
            if (matches == 0)
            {
                AddTab(await CreateNoteInScopeAsync(cancellationToken));
            }
        }

        await SelectRestoredTabAsync(cancellationToken);
        await RefreshNotesAsync(cancellationToken);

        // Now that the first load is on screen, start watching the database so writes from another
        // process (a second copy of the app, say) show up without a manual reload.
        _databaseWatcher = new DatabaseChangeWatcher(_paths.DatabasePath);
        _databaseWatcher.Changed += OnDatabaseChangedExternally;
        _databaseWatcher.Start();
    }

    // The database changed on disk. It may have been this process — the watcher cannot tell — so the
    // sync below applies only what is genuinely new and does nothing when the change was our own.
    private void OnDatabaseChangedExternally(object? sender, EventArgs e)
    {
        // Our own saves arrive here too; the sync loop debounces and coalesces the requests.
        _sync?.RequestPass();
        Dispatcher.UIThread.Post(() => _ = SyncFromExternalChangeAsync());
    }

    private async Task SyncFromExternalChangeAsync()
    {
        // Coalesce overlapping notifications: a change that arrives mid-sync folds into one more pass.
        if (_externalSyncRunning)
        {
            _externalSyncPending = true;
            return;
        }

        _externalSyncRunning = true;
        try
        {
            do
            {
                _externalSyncPending = false;
                await ApplyExternalChangesAsync(CancellationToken.None);
            }
            while (_externalSyncPending && !_disposed);
        }
        catch (Exception exception)
        {
            // A refresh failing is not worth a dialog — the next change, or the next open, corrects it.
            Log.Warn($"MainWindow - external database sync failed. Reason={exception.Message}");
        }
        finally
        {
            _externalSyncRunning = false;
        }
    }

    private async Task ApplyExternalChangesAsync(CancellationToken cancellationToken)
    {
        if (_disposed)
        {
            return;
        }

        // Each step is isolated: a side-panel failure must not stop an external edit reaching an open tab.
        // Folders first: a folder deleted elsewhere falls back to All notes before the list is read in its scope;
        // then the open tabs' folders, so a move made elsewhere moves the tab too.
        await RunSyncStepAsync(() => SyncFoldersAsync(cancellationToken), nameof(SyncFoldersAsync));
        await RunSyncStepAsync(() => RefreshTabFoldersAsync(cancellationToken), nameof(RefreshTabFoldersAsync));
        await RunSyncStepAsync(() => SyncNoteListAsync(cancellationToken), nameof(SyncNoteListAsync));
        await RunSyncStepAsync(() => SyncOpenTabsAsync(cancellationToken), nameof(SyncOpenTabsAsync));

        await RunSyncStepAsync(() => RefreshTemplatesAsync(cancellationToken), nameof(RefreshTemplatesAsync));

        // The active note's quick notes: the MCP server and another copy add and remove them.
        await RunSyncStepAsync(() => QuickNotes.RefreshIfChangedAsync(cancellationToken), nameof(QuickNotes.RefreshIfChangedAsync));

        // The active note's attachments (another process can add and remove them).
        await Attachments.RefreshIfExternallyChangedAsync(cancellationToken);
    }

    /// <summary>Runs one step of the external sync; a failure is logged and the steps after it still run.</summary>
    private async Task RunSyncStepAsync(Func<Task> step, string stepName)
    {
        try
        {
            await step();
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            Log.Warn($"MainWindow - external database sync step failed. Step={stepName} Reason={exception.Message}");
        }
    }

    /// <summary>
    /// Renames update their rows in place, so "Load more" pages survive; the board is rebuilt only when the
    /// set of notes changed. The app's own autosave, which merely re-times a note already shown, never churns the list.
    /// </summary>
    private async Task SyncNoteListAsync(CancellationToken cancellationToken)
    {
        var scope = Folders.Scope;
        var summaries = await _notes.SearchPageAsync(SearchTerm, scope, 0, cancellationToken);
        var total = await _notes.CountNotesAsync(SearchTerm, scope, cancellationToken);
        if (!TryApplyExternalTitles(summaries, total))
        {
            await RefreshNotesAsync(cancellationToken);
        }
    }

    /// <summary>
    /// Reloads the folder list when another writer changed its folders, names or counts. Every save comes through here,
    /// the shell's own included, and rebuilding an unchanged list would churn the side panel on every keystroke pause.
    /// </summary>
    private async Task SyncFoldersAsync(CancellationToken cancellationToken)
    {
        var listed = await _noteFolders.ListAsync(cancellationToken);
        var shown = Folders.Items.Where(item => item.IsRealFolder).ToList();
        var unchanged = listed.Count == shown.Count
            && listed.Zip(shown).All(pair => pair.First.Id == pair.Second.FolderId
                && string.Equals(pair.First.Name, pair.Second.Name, StringComparison.Ordinal)
                && pair.First.NoteCount == pair.Second.NoteCount);
        if (!unchanged)
        {
            await Folders.LoadAsync(Folders.Scope);
        }
    }

    /// <summary>Pulls an external edit into each open tab, unless the tab has unsaved local changes.</summary>
    private async Task SyncOpenTabsAsync(CancellationToken cancellationToken)
    {
        foreach (var tab in OpenTabs.ToList())
        {
            try
            {
                await tab.ReloadFromDatabaseIfChangedAsync(cancellationToken);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                Log.Warn($"MainWindow - external change could not be reloaded. NoteId={tab.Id} Reason={exception.Message}");
            }
        }
    }

    /// <summary>
    /// Applies external renames to the rows already shown and says whether that was enough. False means the set of
    /// notes changed (a count change, or a note new to the top page) and the board must be rebuilt.
    /// </summary>
    /// <remarks>A pure reorder (a note re-timed by its own autosave) is not a change, so typing never rebuilds the list.</remarks>
    private bool TryApplyExternalTitles(IReadOnlyList<NoteSummary> summaries, int total)
    {
        if (total != TotalNoteCount)
        {
            return false;
        }

        // A lookup, not a dictionary: a row shown twice must not make every later sync throw.
        var shown = Notes.ToLookup(note => note.Id);
        foreach (var summary in summaries)
        {
            if (!shown.Contains(summary.Id))
            {
                return false;
            }
        }

        foreach (var summary in summaries)
        {
            // An open tab's title is the newest there is; the summary may have been read before its last save.
            var title = FindTab(summary.Id)?.Title ?? summary.Title;
            foreach (var row in shown[summary.Id])
            {
                row.ApplyTitle(title);
            }
        }

        return true;
    }

    /// <summary>Everything that must finish before the process may exit. Runs at most once.</summary>
    /// <remarks>
    /// <para>
    /// Order matters. The recording is stopped first so its frames become an attachment rather
    /// than a swept staging file; the buffers are written next; the layout is written last,
    /// because it is the only part whose loss costs nothing.
    /// </para>
    /// <para>
    /// <b>Single-shot.</b> An operating-system logoff arriving while the user's own close is
    /// mid-flush would otherwise run two concurrent passes over the same tabs — and
    /// <c>NoteTabViewModel.FlushAsync</c> is not re-entrant. Every caller is on the UI thread, so
    /// the assignment needs no lock.
    /// </para>
    /// </remarks>
    public Task ShutdownAsync() => _shutdownTask ??= ShutdownCoreAsync();

    public async Task FlushPendingEditsAsync(CancellationToken cancellationToken = default)
    {
        // One tab's failure must not leave the tabs after it unwritten, at shutdown least of all.
        Exception? firstFailure = null;
        foreach (var tab in OpenTabs.ToList())
        {
            try
            {
                await tab.FlushAsync(cancellationToken);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                Log.Error($"MainWindow - Pending edits could not be flushed. NoteId={tab.Id}", exception);
                if (firstFailure == null)
                {
                    firstFailure = exception;
                }
            }
        }

        if (firstFailure != null)
        {
            ExceptionDispatchInfo.Capture(firstFailure).Throw();
        }
    }

    /// <summary>False whenever there is no window, which is the honest answer during shutdown.</summary>
    public bool IsStatusVisibleToUser => View?.IsStatusVisibleToUser ?? false;

    public async Task OpenNoteForCaptureAsync(CancellationToken cancellationToken = default)
    {
        // A chord pressed while the tabs are still being restored must not add a note beside the one about to be selected.
        await _initialized.Task;
        if (SelectedTab != null || _disposed)
        {
            return;
        }

        var tab = ActivateTab(AddTab(await CreateNoteInScopeAsync(cancellationToken)));
        await PersistTabOrderAsync(cancellationToken);

        // Loaded here rather than left to the selection's own load, so the capture that asked sees the note at once.
        await Attachments.LoadAsync(tab.Id, cancellationToken);
        await RefreshNotesAsync(cancellationToken);
    }

    public async Task PrepareForCaptureAsync(bool hideWindow)
    {
        if (!hideWindow)
        {
            return;
        }

        View?.MinimiseForCapture();

        // Without this the capture lands during the minimise animation and the screenshot is a
        // picture of the application fading out.
        await Task.Delay(CAPTURE_SETTLE_MS);
    }

    public void FinishCapture() => View?.RestoreFromCapture();

    public Task<RegionSelection> SelectCaptureRegionAsync() =>
        View?.SelectCaptureRegionAsync() ?? Task.FromResult(RegionSelection.WholeScreen);

    public void ShowRecordingIndicator(Func<Task> stopAsync) => View?.ShowRecordingIndicator(stopAsync);

    public void UpdateRecordingIndicator(RecordingIndicatorState state) => View?.UpdateRecordingIndicator(state);

    /// <summary>The pill's click handler is <c>async void</c>; this is where an escape from it is logged.</summary>
    public void ReportRecordingIndicatorFailure(Exception exception) =>
        Log.Error("MainWindowViewModel - The recording pill's Stop failed.", exception);

    public void HideRecordingIndicator() => View?.HideRecordingIndicator();

    /// <summary>Opens the viewer on one attachment, with its siblings for next/previous.</summary>
    /// <remarks>
    /// The window is given the ViewModel <i>before</i> it is loaded, because handing it over is
    /// what disposes the previous one. Loading first meant a second reader and up to a cache of
    /// decoded frames were resident alongside the ones they were replacing — and a load that threw
    /// left the new ViewModel owned by nobody, with its file handle open for the life of the
    /// process, which on Windows also blocks deleting that attachment.
    /// </remarks>
    public async Task OpenViewerAsync(
        IReadOnlyList<Attachment> attachments, Guid selectedId, bool startAnnotating = false, long? startPositionMs = null)
    {
        var view = View;
        if (view == null)
        {
            return;
        }

        var viewer = CreateViewer();

        try
        {
            await view.ShowViewerAsync(viewer);
            await viewer.ShowAsync(attachments, selectedId, startAnnotating, startPositionMs);
        }
        catch
        {
            // Nothing else owns it on this path, and it may already hold a reader and a file handle.
            viewer.Dispose();
            throw;
        }
    }

    /// <summary>Refreshes one note's badge, without rebuilding the whole board.</summary>
    public async Task NotifyAttachmentsChangedAsync(Guid noteId)
    {
        var row = FindRow(noteId);
        if (row == null)
        {
            // The note is not on the current page — or the search filtered it out — so there is no
            // badge to correct and no reason to re-query two hundred rows.
            return;
        }

        row.AttachmentCount = await _attachmentRows.CountForNoteAsync(noteId, CancellationToken.None);
    }

    public Task NotifyAttachmentRemovedAsync(Guid attachmentId) =>
        View?.NotifyViewerAttachmentRemovedAsync(attachmentId) ?? Task.CompletedTask;

    /// <summary>Selects the note's tab, reopening it from the store when it is closed. A jump to another note is Back history.</summary>
    public Task OpenNoteAsync(Guid noteId) => ExecuteGuardedAsync(
        async () =>
        {
            var origin = CaptureHistoryEntry();
            if (await OpenNoteCoreAsync(noteId, CancellationToken.None))
            {
                RecordJump(origin, noteId, allowSameNote: false);
            }
        },
        nameof(OpenNoteAsync));

    public async Task<bool> OpenNoteAtAsync(Guid noteId, int? lineOneBased, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        // The open reports its own failures; whether the tab is now the selected one is the answer.
        var origin = CaptureHistoryEntry();
        await ExecuteGuardedAsync(
            async () =>
            {
                if (await OpenNoteCoreAsync(noteId, cancellationToken))
                {
                    RecordJump(origin, noteId, allowSameNote: false);
                }
            },
            nameof(OpenNoteAtAsync));

        if (SelectedTab?.Id != noteId)
        {
            return false;
        }

        if (lineOneBased is { } line)
        {
            View?.GoToPosition(line, 1);
        }

        return true;
    }

    public Task RenameNoteAsync(Guid noteId) => ExecuteGuardedAsync(
        async () =>
        {
            var row = FindRow(noteId);

            // An open tab knows its title even when its row is not on a loaded page; failing both, the row says.
            var current = FindTab(noteId)?.Title
                ?? row?.Title
                ?? await _noteRows.GetTitleAsync(noteId, CancellationToken.None)
                ?? AppConstants.UNTITLED_NOTE_TITLE;

            var title = await Dialogs.PromptTextAsync("Rename note", "Title", current);
            if (string.IsNullOrWhiteSpace(title) || string.Equals(title, current, StringComparison.Ordinal))
            {
                return;
            }

            var tab = FindTab(noteId);
            if (tab != null)
            {
                // The row follows through OnTabPropertyChanged.
                await tab.ApplyTitleAsync(title, CancellationToken.None);
            }
            else
            {
                var result = await _notes.RenameAsync(noteId, title, expectedUpdatedUtc: default, CancellationToken.None);
                row?.ApplyTitle(result.Title);
            }
        },
        nameof(RenameNoteAsync));

    /// <summary>The one path in the application that removes a note. Confirmed, and never silent.</summary>
    /// <remarks>
    /// <para>
    /// <b>The row is deleted before the tab is removed.</b> The reverse order disposed the tab —
    /// discarding whatever had been typed in the last debounce interval — and only then attempted
    /// a delete that could fail on a lock or a full disk, leaving the user watching the note
    /// disappear, reading an error, and finding it back as an open tab on the next launch.
    /// </para>
    /// <para>
    /// <b>A note being recorded cannot be deleted.</b> The recording's insert would fail its
    /// foreign key on stop, and the bytes are the irreplaceable half: the bug it captured has
    /// already happened.
    /// </para>
    /// </remarks>
    public Task DeleteNoteAsync(Guid noteId) => ExecuteGuardedAsync(
        async () =>
        {
            if (Attachments.IsRecordingNote(noteId))
            {
                await Dialogs.ShowErrorAsync(
                    "Recording in progress",
                    "This note is being recorded. Stop the recording before deleting it, or the recording cannot be attached to anything.");
                return;
            }

            var row = FindRow(noteId);
            var title = row?.Title ?? AppConstants.UNTITLED_NOTE_TITLE;
            var attachmentCount = row?.AttachmentCount ?? 0;

            var message = attachmentCount > 0
                ? string.Create(
                    CultureInfo.InvariantCulture,
                    $"Delete \"{title}\" and its {attachmentCount} attachment(s)? This cannot be undone.")
                : $"Delete \"{title}\"? This cannot be undone.";

            var confirmed = await Dialogs.ConfirmAsync(
                "Delete note",
                message,
                DialogButtons.DELETE,
                DialogButtons.CANCEL,
                destructive: true);

            if (!confirmed)
            {
                return;
            }

            // The thumbnail ids have to be read before the cascade removes the rows that name them.
            var attachmentIds = await ReadAttachmentIdsAsync(noteId, CancellationToken.None);

            await _notes.DeleteAsync(noteId, CancellationToken.None);
            _history.Forget(noteId);
            NotifyHistoryChanged();

            foreach (var attachmentId in attachmentIds)
            {
                _thumbnails.Invalidate(attachmentId);
            }

            var tab = FindTab(noteId);
            if (tab != null)
            {
                // Only the deleted active tab hands focus on, to its neighbour as a close does; any other keeps it.
                var wasSelected = ReferenceEquals(SelectedTab, tab);
                var index = VisibleTabs.IndexOf(tab);
                RemoveTab(tab);
                if (wasSelected && index >= 0 && VisibleTabs.Count > 0)
                {
                    SelectedTab = VisibleTabs[Math.Clamp(index, 0, VisibleTabs.Count - 1)];
                }
                else if (SelectedTab == null)
                {
                    await SelectNeighbourAsync(CancellationToken.None);
                }
            }

            await RefreshNotesAsync(CancellationToken.None);
            await EnsureANoteIsOpenAsync(CancellationToken.None);

            StatusBar.ShowTransientMessage($"Deleted \"{title}\".");
        },
        nameof(DeleteNoteAsync));

    /// <summary>
    /// Deletes several notes after one confirmation that counts them and their attachments. One note goes through
    /// <see cref="DeleteNoteAsync"/>. The same rules hold per note: rows first, then tabs; nothing while one is recorded.
    /// </summary>
    public Task DeleteNotesAsync(IReadOnlyList<Guid> noteIds)
    {
        var ids = noteIds.Distinct().ToList();
        if (ids.Count == 1)
        {
            return DeleteNoteAsync(ids[0]);
        }

        return ExecuteGuardedAsync(
            async () =>
            {
                if (ids.Count == 0)
                {
                    return;
                }

                if (ids.Any(Attachments.IsRecordingNote))
                {
                    await Dialogs.ShowErrorAsync(
                        "Recording in progress",
                        "One of these notes is being recorded. Stop the recording before deleting it, or the recording cannot be attached to anything.");
                    return;
                }

                var attachmentCount = ids.Sum(id => FindRow(id)?.AttachmentCount ?? 0);
                var message = attachmentCount > 0
                    ? string.Create(
                        CultureInfo.InvariantCulture,
                        $"Delete {ids.Count} notes and their {attachmentCount} attachment(s)? This cannot be undone.")
                    : string.Create(CultureInfo.InvariantCulture, $"Delete {ids.Count} notes? This cannot be undone.");

                var confirmed = await Dialogs.ConfirmAsync(
                    "Delete notes",
                    message,
                    DialogButtons.DELETE,
                    DialogButtons.CANCEL,
                    destructive: true);

                if (!confirmed)
                {
                    return;
                }

                var selectedIndex = SelectedTab != null && ids.Contains(SelectedTab.Id) ? VisibleTabs.IndexOf(SelectedTab) : -1;
                var deleted = 0;
                try
                {
                    foreach (var noteId in ids)
                    {
                        // The thumbnail ids have to be read before the cascade removes the rows that name them.
                        var attachmentIds = await ReadAttachmentIdsAsync(noteId, CancellationToken.None);
                        await _notes.DeleteAsync(noteId, CancellationToken.None);
                        deleted++;
                        _history.Forget(noteId);
                        foreach (var attachmentId in attachmentIds)
                        {
                            _thumbnails.Invalidate(attachmentId);
                        }

                        if (FindTab(noteId) is { } tab)
                        {
                            RemoveTab(tab);
                        }
                    }
                }
                finally
                {
                    // Even when one delete fails, the ones before it are gone: the board and tabs must say so.
                    NotifyHistoryChanged();
                    if (selectedIndex >= 0 && (SelectedTab == null || ids.Contains(SelectedTab.Id)) && VisibleTabs.Count > 0)
                    {
                        SelectedTab = VisibleTabs[Math.Clamp(selectedIndex, 0, VisibleTabs.Count - 1)];
                    }
                    else if (SelectedTab == null)
                    {
                        await SelectNeighbourAsync(CancellationToken.None);
                    }

                    await RefreshNotesAsync(CancellationToken.None);
                    await EnsureANoteIsOpenAsync(CancellationToken.None);
                }

                StatusBar.ShowTransientMessage(string.Create(CultureInfo.InvariantCulture, $"Deleted {deleted} notes."));
            },
            nameof(DeleteNotesAsync));
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _searchTimer.Stop();
        _searchTimer.Tick -= OnSearchTick;
        Attachments.PropertyChanged -= OnAttachmentsPropertyChanged;
        QuickNotes.ReturnFocusRequested -= OnQuickNotesReturnFocusRequested;
        Folders.ScopeChanged -= OnFolderScopeChanged;
        Folders.NotesMoved -= OnFolderNotesMoved;
        Folders.FoldersReloaded -= OnFoldersReloaded;
        Folders.Dispose();

        if (_databaseWatcher != null)
        {
            _databaseWatcher.Changed -= OnDatabaseChangedExternally;
            _databaseWatcher.Dispose();
        }

        if (_sync != null)
        {
            _sync.PassCompleted -= OnSyncPassCompleted;
        }

        // Cleared first: the editor control holds a subscription to whatever is selected, and
        // leaving it bound to a disposed tab keeps both alive and the document attached.
        SelectedTab = null;
        VisibleTabs.Clear();

        foreach (var tab in OpenTabs)
        {
            tab.CloseRequested -= OnTabCloseRequested;
            tab.TabCommandRequested -= OnTabCommandRequested;
            tab.PropertyChanged -= OnTabPropertyChanged;
            tab.AutosaveBlocked -= OnAutosaveBlocked;
            tab.Dispose();
        }

        OpenTabs.Clear();
        _openTabsById.Clear();
        RightPanel.Todos?.Dispose();
        Inbox.Dispose();
        Daily.Dispose();
        Attachments.Dispose();
        StatusBar.Dispose();
        NotesPreferences.Dispose();
        _quickNoteDrafts.Dispose();
    }

    partial void OnSearchTermChanged(string value)
    {
        _searchTimer.Stop();
        _searchTimer.Start();
    }

    partial void OnSelectedTabChanged(NoteTabViewModel? value)
    {
        if (value != null)
        {
            _activeTabByScope[Folders.Scope] = value.Id;
        }

        OnPropertyChanged(nameof(HasSelectedTab));
        OnPropertyChanged(nameof(IsEditorActive));
        NotifySelectedTabCapabilities();
        SyncSelectedNoteToActiveTab();
        RightPanel.Todos?.ShowTab(value);
        _ = ExecuteGuardedAsync(() => ApplySelectedTabAsync(value, CancellationToken.None), nameof(OnSelectedTabChanged));
    }

    /// <summary>Points the side-panel selection at the active tab's note, if that note is on the board.</summary>
    private void SyncSelectedNoteToActiveTab() =>
        SelectedNoteItem = SelectedTab is { } tab ? Notes.FirstOrDefault(note => note.Id == tab.Id) : null;

    partial void OnSelectedNoteItemChanged(NoteListItemViewModel? value)
    {
        // Single-click a row to open it. When the change came from syncing to the active tab the note is
        // already the selected tab, so this is a no-op — which is also what keeps select and open from
        // looping into each other. A programmatic list rebuild ( _refreshingNotes ) is not a click, so
        // it never opens a note: that would let a background write steal the user's current tab.
        if (value != null && !_refreshingNotes && SelectedTab?.Id != value.Id)
        {
            _ = OpenNoteAsync(value.Id);
        }
    }

    partial void OnIsSidePanelVisibleChanged(bool value)
    {
        OnPropertyChanged(nameof(SidePanelHandleGlyph));
        OnPropertyChanged(nameof(SidePanelMinWidth));
        SidePanelColumnWidth = value ? SidePanelWidth : 0d;
    }

    partial void OnSidePanelColumnWidthChanged(double value)
    {
        // The splitter writes here. A collapsed column is F9, not a width the user chose, so it is
        // deliberately not carried back into the value that gets persisted.
        if (IsSidePanelVisible && value >= AppConstants.MIN_SIDE_PANEL_WIDTH)
        {
            SidePanelWidth = value;
        }
    }

    partial void OnTotalNoteCountChanged(int value)
    {
        OnPropertyChanged(nameof(HasMoreNotes));
        OnPropertyChanged(nameof(NoteCountText));
    }

    [RelayCommand]
    private Task NewNoteAsync() => ExecuteGuardedAsync(
        async () =>
        {
            await FlushPendingEditsAsync(CancellationToken.None);

            // Filed where the user is looking, so it does not vanish from a folder-scoped board.
            var note = await CreateNoteInScopeAsync(CancellationToken.None);
            ActivateTab(AddTab(note));

            await PersistTabOrderAsync(CancellationToken.None);
            await RefreshNotesAsync(CancellationToken.None);
        },
        nameof(NewNoteAsync));

    [RelayCommand]
    private Task OpenFileAsync() => ExecuteGuardedAsync(
        async () =>
        {
            var paths = await Dialogs.OpenFilesAsync("Open file", allowMultiple: true, FilePickerFilters.TextFiles);
            if (paths.Count == 0)
            {
                return;
            }

            foreach (var path in paths)
            {
                await OpenPathAsync(path, CancellationToken.None);
            }

            await PersistTabOrderAsync(CancellationToken.None);
            await RefreshNotesAsync(CancellationToken.None);
        },
        nameof(OpenFileAsync));

    [RelayCommand]
    private Task SaveAsync() => ExecuteGuardedAsync(
        async () =>
        {
            var tab = SelectedTab;
            if (tab == null)
            {
                return;
            }

            if (tab.IsHugeFile)
            {
                // A huge-file tab writes its edits back to the same file, itself.
                if (tab.HugeFile != null)
                {
                    await tab.HugeFile.SaveAsync();
                }

                return;
            }

            if (tab.LinkedFilePath == null)
            {
                await SaveTabAsAsync(tab, CancellationToken.None);
                return;
            }

            await WriteTabToFileAsync(tab, tab.LinkedFilePath, CancellationToken.None);
        },
        nameof(SaveAsync));

    [RelayCommand]
    private Task SaveAsAsync() => ExecuteGuardedAsync(
        async () =>
        {
            var tab = SelectedTab;
            if (tab != null)
            {
                await SaveTabAsAsync(tab, CancellationToken.None);
            }
        },
        nameof(SaveAsAsync));

    [RelayCommand]
    private Task CloseTabAsync() => ExecuteGuardedAsync(
        async () =>
        {
            var tab = SelectedTab;
            if (tab != null)
            {
                await CloseAndPersistAsync(tab, CancellationToken.None);
            }
        },
        nameof(CloseTabAsync));

    [RelayCommand]
    private Task ShowQuickSwitcherAsync() => Switcher.ShowAsync();

    /// <summary>Selects the note's tab, reopening it from the store when it is closed. Unguarded, and records no history.</summary>
    /// <returns>True when the note ended up as the selected tab.</returns>
    private async Task<bool> OpenNoteCoreAsync(Guid noteId, CancellationToken cancellationToken)
    {
        foreach (var tab in OpenTabs)
        {
            if (tab.Id == noteId)
            {
                ActivateTab(tab);
                return SelectedTab?.Id == noteId;
            }
        }

        await _notes.ReopenTabAsync(noteId, cancellationToken);

        var note = await _noteRows.GetAsync(noteId, cancellationToken);
        if (note == null)
        {
            // The row went away between the list being built and the row being clicked, which
            // means another action deleted it. Refreshing shows the user the truth.
            Log.Warn($"MainWindow - Note to open no longer exists. NoteId={noteId}");
            await RefreshNotesAsync(cancellationToken);
            return false;
        }

        ActivateTab(AddTab(note));
        await PersistTabOrderAsync(cancellationToken);
        return SelectedTab?.Id == noteId;
    }

    /// <summary>Alt+Left, the mouse back button or the tab bar's arrow: the note (and place) before the last jump.</summary>
    [RelayCommand]
    private Task GoBackAsync() => StepHistoryAsync(back: true);

    /// <summary>Alt+Right, the mouse forward button or the tab bar's arrow: undoes the last Back.</summary>
    [RelayCommand]
    private Task GoForwardAsync() => StepHistoryAsync(back: false);

    /// <summary>
    /// Opens the newest entry of the Back (or Forward) stack and puts its place back. A deleted note, or one that cannot be
    /// opened, is dropped and the next entry tried; a tab still closing leaves history as it is, for another try.
    /// </summary>
    private Task StepHistoryAsync(bool back) => ExecuteGuardedAsync(
        async () =>
        {
            if (_navigatingHistory)
            {
                return;
            }

            _navigatingHistory = true;
            try
            {
                while (_history.Peek(back) is { } entry)
                {
                    var open = FindOpenTab(entry.NoteId);
                    if (open?.IsClosing == true)
                    {
                        return;
                    }

                    if (open == null && !await _noteRows.ExistsAsync(entry.NoteId, CancellationToken.None))
                    {
                        _history.Drop(back, entry);
                        continue;
                    }

                    var current = CaptureHistoryEntry();
                    if (!await OpenNoteCoreAsync(entry.NoteId, CancellationToken.None))
                    {
                        _history.Drop(back, entry);
                        continue;
                    }

                    _history.Step(back, entry, current);
                    if (entry.Place is { } place)
                    {
                        View?.RestoreEditorPlace(place);
                    }

                    break;
                }
            }
            finally
            {
                _navigatingHistory = false;
                NotifyHistoryChanged();
            }
        },
        nameof(StepHistoryAsync));

    /// <summary>Where the user is now: the selected tab's note and the editor's place in it; null with no tab.</summary>
    private NoteHistoryEntry? CaptureHistoryEntry()
    {
        var tab = SelectedTab;
        return tab == null ? null : new NoteHistoryEntry(tab.Id, View?.ReadEditorPlace());
    }

    /// <summary>Records a finished jump from <paramref name="origin"/> to <paramref name="toId"/>.</summary>
    /// <remarks>
    /// Back/Forward's own step never comes here (it opens through <see cref="OpenNoteCoreAsync"/>), so a link or switcher
    /// jump the user makes while a step is still awaiting is recorded like any other.
    /// </remarks>
    private void RecordJump(NoteHistoryEntry? origin, Guid toId, bool allowSameNote)
    {
        if (origin == null || (!allowSameNote && origin.NoteId == toId))
        {
            return;
        }

        _history.Record(origin);
        NotifyHistoryChanged();
    }

    private void NotifyHistoryChanged()
    {
        OnPropertyChanged(nameof(CanGoBack));
        OnPropertyChanged(nameof(CanGoForward));
    }

    /// <summary>Ctrl+Shift+H: the selected note's kept versions, a diff against its text, and restore.</summary>
    /// <remarks>Always runs, so the chord on a huge or file-backed tab says why there is no history; the menus bind <see cref="CanShowHistory"/>.</remarks>
    [RelayCommand]
    private Task ShowHistoryAsync() => ExecuteGuardedAsync(
        () => ShowHistoryForAsync(SelectedTab),
        nameof(ShowHistoryAsync));

    private async Task ShowHistoryForAsync(NoteTabViewModel? tab)
    {
        var view = View;
        if (tab == null || view == null)
        {
            return;
        }

        if (!tab.CanShowHistory)
        {
            StatusBar.ShowTransientMessage(HISTORY_UNAVAILABLE_MESSAGE);
            return;
        }

        // The typing so far is in the row, so the newest text the diff and a restore see is what is on screen.
        await tab.FlushAsync(CancellationToken.None);

        HistoryViewModel history = new(
            tab.Id, tab.Title, _notes, _noteRows, this, _clipboard, StatusBar.ShowTransientMessage, Dialogs, Log);
        try
        {
            await history.LoadAsync(CancellationToken.None);
            await view.ShowHistoryAsync(history);
        }
        catch
        {
            // The window disposes it on close; on this path no window ever took it.
            history.Dispose();
            throw;
        }
    }

    /// <summary>View &gt; Check Spelling: this note's own switch, kept with the note.</summary>
    [RelayCommand]
    private Task ToggleSpellCheckAsync() => ExecuteGuardedAsync(
        async () =>
        {
            var tab = SelectedTab;
            if (tab != null && CanToggleSpellCheck)
            {
                await tab.ApplySpellCheckAsync(!tab.SpellCheck, CancellationToken.None);
            }
        },
        nameof(ToggleSpellCheckAsync));

    /// <summary>The menu commands that depend on what the selected tab is.</summary>
    private void NotifySelectedTabCapabilities()
    {
        OnPropertyChanged(nameof(CanShowHistory));
        OnPropertyChanged(nameof(CanToggleSpellCheck));
    }

    /// <summary>Ctrl+click on a web address in a note.</summary>
    public void OpenWebAddress(Uri address)
    {
        if (!_shell.TryOpenWebAddress(address, out var refusalReason))
        {
            StatusBar.ShowTransientMessage(refusalReason ?? "The address could not be opened.");
        }
    }

    /// <summary>Ctrl+Tab / Ctrl+PageDown: the next tab, wrapping round.</summary>
    [RelayCommand]
    private void SelectNextTab() => CycleTab(1);

    /// <summary>Ctrl+Shift+Tab / Ctrl+PageUp: the previous tab, wrapping round.</summary>
    [RelayCommand]
    private void SelectPreviousTab() => CycleTab(-1);

    /// <summary>Ctrl+1..8 pick that tab; Ctrl+9 is always the last one, as in a browser.</summary>
    [RelayCommand]
    private void SelectTabAt(int number)
    {
        if (VisibleTabs.Count == 0 || number < 1)
        {
            return;
        }

        var index = number >= LAST_TAB_SHORTCUT_NUMBER ? VisibleTabs.Count - 1 : number - 1;
        if (index < VisibleTabs.Count)
        {
            SelectedTab = VisibleTabs[index];
        }
    }

    /// <summary>Ctrl+Shift+T: brings back the most recently closed tab that still exists.</summary>
    [RelayCommand]
    private Task ReopenClosedTabAsync() => ExecuteGuardedAsync(
        async () =>
        {
            while (_recentlyClosed.Count > 0)
            {
                var noteId = _recentlyClosed[^1];
                if (FindTab(noteId) != null)
                {
                    _recentlyClosed.Remove(noteId);
                    continue;
                }

                // ExistsAsync can throw on a busy database; the id stays on the stack until the answer is known.
                if (!await _noteRows.ExistsAsync(noteId, CancellationToken.None))
                {
                    _recentlyClosed.Remove(noteId);
                    continue;
                }

                _recentlyClosed.Remove(noteId);
                await OpenNoteAsync(noteId);

                // OpenNoteAsync reports its own failure; a tab that did not open stays reopenable.
                if (FindTab(noteId) == null)
                {
                    RememberClosedTab(noteId);
                }

                return;
            }

            StatusBar.ShowTransientMessage("No closed tabs to reopen.");
        },
        nameof(ReopenClosedTabAsync));

    private void CycleTab(int step)
    {
        if (VisibleTabs.Count == 0 || (VisibleTabs.Count == 1 && SelectedTab != null))
        {
            return;
        }

        // With no active tab, the next one is the first and the previous one the last.
        var current = SelectedTab == null ? (step > 0 ? -1 : VisibleTabs.Count) : VisibleTabs.IndexOf(SelectedTab);
        SelectedTab = VisibleTabs[QuickSwitcherViewModel.Wrap(current + step, VisibleTabs.Count)];
    }

    private void RememberClosedTab(Guid noteId)
    {
        _recentlyClosed.Remove(noteId);
        _recentlyClosed.Add(noteId);
        if (_recentlyClosed.Count > MAX_RECENTLY_CLOSED_TABS)
        {
            _recentlyClosed.RemoveAt(0);
        }
    }

    [RelayCommand]
    private void Exit() => View?.RequestClose();

    private readonly IAppPaths _paths;
    private DatabaseChangeWatcher? _databaseWatcher;
    private bool _externalSyncRunning;
    private bool _externalSyncPending;
    private bool _refreshingNotes;
    private readonly IShellService _shell;

    /// <summary>Shown in the File menu so the answer to "where is my data" is one click away.</summary>
    public string DataFolderText => "Data folder: " + _paths.RootDirectory;

    [RelayCommand]
    private void OpenDataFolder()
    {
        if (!_shell.TryRevealInFileManager(_paths.DatabasePath))
        {
            StatusBar.ShowTransientMessage("The file manager could not be opened. Data folder: " + _paths.RootDirectory);
        }
    }

    /// <summary>The settings dialog's view model, supplied by the composition root.</summary>
    public SettingsViewModel? Settings { get; set; }

    [RelayCommand]
    private void OpenSettings()
    {
        if (Settings != null)
        {
            View?.ShowSettings(Settings);
        }
    }

    /// <summary>Picks a new folder, then moves everything there on a restart with nothing open.</summary>
    [RelayCommand]
    private Task MoveDataFolderAsync() => ExecuteGuardedAsync(
        async () =>
        {
            var chosen = await Dialogs.OpenFolderAsync("Choose where NotPad keeps your notes and attachments");
            if (string.IsNullOrWhiteSpace(chosen))
            {
                return;
            }

            var target = Path.GetFullPath(chosen);
            var current = Path.GetFullPath(_paths.RootDirectory);

            if (string.Equals(target, current, StringComparison.OrdinalIgnoreCase))
            {
                StatusBar.ShowTransientMessage("That is already the data folder.");
                return;
            }

            if (target.StartsWith(current + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                await Dialogs.ShowErrorAsync("Cannot move", "The new folder cannot be inside the current data folder.");
                return;
            }

            if (File.Exists(Path.Combine(target, AppConstants.DATABASE_FILE_NAME)))
            {
                await Dialogs.ShowErrorAsync(
                    "Cannot move",
                    "That folder already holds NotPad data. Choose an empty folder, or one that has never been used by NotPad.");
                return;
            }

            var confirmed = await Dialogs.ConfirmAsync(
                "Move data folder",
                $"Move all notes, screenshots and recordings to:{Environment.NewLine}{target}{Environment.NewLine}{Environment.NewLine}NotPad will restart to do it. Nothing is deleted until the move has completed.",
                DialogButtons.OK,
                DialogButtons.CANCEL,
                destructive: false);

            if (!confirmed)
            {
                return;
            }

            await FlushPendingEditsAsync(CancellationToken.None);
            _paths.ScheduleMove(target);
            Log.Info($"MainWindow - data move scheduled - From={current} To={target}");
            View?.RestartApplication();
        },
        nameof(MoveDataFolderAsync));

    /// <summary>Asks for a line number and puts the caret there. Nonsense answers are ignored.</summary>
    [RelayCommand]
    private Task GoToLineAsync() => ExecuteGuardedAsync(
        async () =>
        {
            var tab = SelectedTab;
            if (tab == null)
            {
                return;
            }

            var answer = await Dialogs.PromptTextAsync(
                "Go to line",
                string.Create(CultureInfo.InvariantCulture, $"Line number (1 to {tab.EditorDocument.LineCount})"),
                tab.CaretLine.ToString(CultureInfo.InvariantCulture));

            if (int.TryParse(answer?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var line))
            {
                View?.GoToLine(line);
            }
        },
        nameof(GoToLineAsync));

    [RelayCommand]
    private void RunEditorAction(string? action)
    {
        if (Enum.TryParse<EditorAction>(action, ignoreCase: true, out var parsed))
        {
            View?.InvokeEditorAction(parsed);
        }
    }

    /// <summary>Appends the next page of notes to the board.</summary>
    [RelayCommand]
    private Task LoadMoreNotesAsync() => ExecuteGuardedAsync(
        async () =>
        {
            var page = await _notes.SearchPageAsync(SearchTerm, Folders.Scope, Notes.Count, CancellationToken.None);

            // An autosave since the first page moves a note to the top and shifts the rest down by one, so the next
            // page can repeat a note already shown.
            var shownIds = Notes.Select(note => note.Id).ToHashSet();
            foreach (var summary in page)
            {
                if (!shownIds.Add(summary.Id))
                {
                    continue;
                }

                Notes.Add(CreateRow(summary));
            }

            OnPropertyChanged(nameof(HasMoreNotes));
            OnPropertyChanged(nameof(NoteCountText));
        },
        nameof(LoadMoreNotesAsync));

    [RelayCommand]
    private Task ToggleWordWrapAsync() => ExecuteGuardedAsync(
        async () =>
        {
            var tab = SelectedTab;
            if (tab != null)
            {
                await tab.ApplyWordWrapAsync(!tab.WordWrap, CancellationToken.None);
            }
        },
        nameof(ToggleWordWrapAsync));

    [RelayCommand]
    private Task SetLanguageAsync(string? languageId) => ExecuteGuardedAsync(
        async () =>
        {
            var tab = SelectedTab;
            if (tab == null || string.IsNullOrEmpty(languageId))
            {
                return;
            }

            await tab.ApplyLanguageAsync(languageId, CancellationToken.None);
            await RefreshNotesAsync(CancellationToken.None);
        },
        nameof(SetLanguageAsync));

    [RelayCommand]
    private Task ZoomInAsync() => ChangeFontSizeAsync(EditorFontSize + 1);

    [RelayCommand]
    private Task ZoomOutAsync() => ChangeFontSizeAsync(EditorFontSize - 1);

    [RelayCommand]
    private Task ResetZoomAsync() => ChangeFontSizeAsync(AppConstants.DEFAULT_EDITOR_FONT_SIZE);

    [RelayCommand]
    private Task ToggleSidePanelAsync() => ExecuteGuardedAsync(
        async () =>
        {
            IsSidePanelVisible = !IsSidePanelVisible;
            await _appMeta.SetAsync(
                AppConstants.META_KEY_SIDE_PANEL_VISIBLE,
                IsSidePanelVisible ? bool.TrueString : bool.FalseString,
                CancellationToken.None);
        },
        nameof(ToggleSidePanelAsync));

    [RelayCommand]
    private Task ToggleQuickNotesAsync() => ExecuteGuardedAsync(
        async () =>
        {
            IsQuickNotesVisible = !IsQuickNotesVisible;
            if (IsQuickNotesVisible)
            {
                // The keyboard goes with the panel, so the cards are reachable without a click. Posted below layout, so
                // the panel just made visible has realized its cards before the view looks for one.
                RightPanel.SelectedTab = RightPanelTab.QuickNotes;
                Dispatcher.UIThread.Post(QuickNotes.RequestFocus, DispatcherPriority.Background);
            }

            await _appMeta.SetAsync(
                AppConstants.META_KEY_QUICK_NOTES_VISIBLE,
                IsQuickNotesVisible ? bool.TrueString : bool.FalseString,
                CancellationToken.None);
        },
        nameof(ToggleQuickNotesAsync));

    /// <summary>Esc on a card with nothing selected: the keyboard goes back to the note.</summary>
    private void OnQuickNotesReturnFocusRequested(object? sender, EventArgs e) => View?.InvokeEditorAction(EditorAction.Focus);

    /// <summary>Ctrl+Shift+3, from anywhere: the jot box comes up aimed at the Inbox or the current note, or goes away.</summary>
    [RelayCommand]
    private Task ToggleQuickCaptureAsync() => ExecuteGuardedAsync(
        async () =>
        {
            var capture = await EnsureQuickCaptureAsync();
            if (!IsShuttingDown)
            {
                View?.ToggleQuickCapture(capture);
            }
        },
        nameof(ToggleQuickCaptureAsync));

    /// <summary>Quick note and tray preferences; the one writer of them, shared by the box, Settings and the shell.</summary>
    public NotesPreferencesStore NotesPreferences { get; }

    /// <summary>The jot box's ViewModel once it is built and its draft is loaded, for the shutdown flush; null otherwise.</summary>
    internal QuickCaptureViewModel? QuickCaptureIfBuilt => _quickCapture;

    /// <summary>True when the tray icon is shown, so hiding the shell leaves a way back. Set by <c>App</c>.</summary>
    public bool IsTrayAvailable { get; set; }

    /// <summary>Whether a user close hides the shell to the tray rather than exiting.</summary>
    /// <remarks>
    /// Only where the tray is known to give the window back. Elsewhere a close is a real exit: a minimise is ignored by
    /// tiling compositors, which would leave a window that cannot be closed.
    /// </remarks>
    public bool KeepRunningInTray => IsTrayAvailable && CanHideToTray && NotesPreferences.Current.KeepRunningInTray;

    /// <summary>
    /// True when the tray is known to give the window back. Set by <c>App</c>. A Linux desktop without a tray host
    /// accepts the icon and shows nothing, so there it is false.
    /// </summary>
    public bool CanHideToTray { get; set; }

    /// <summary>True once shutdown has begun; nothing new is shown after the draft has been flushed.</summary>
    private bool IsShuttingDown => _shutdownTask != null;

    /// <summary>Raised first in shutdown, before any flush: the hotkeys, the tray and the instance channel are let go.</summary>
    public event EventHandler? ShutdownStarting;

    /// <summary>
    /// Before the first hide to the tray, says once that NotPad keeps running there. True to hide; false when the user
    /// chose Exit (or no dialog could be shown, which is a plain close).
    /// </summary>
    internal async Task<bool> ConfirmKeepRunningInTrayAsync()
    {
        if (NotesPreferences.Current.TrayNoticeShown)
        {
            return true;
        }

        var keepRunning = await Dialogs.ConfirmAsync(
            TRAY_NOTICE_TITLE,
            TRAY_NOTICE_HIDDEN,
            TRAY_NOTICE_KEEP_RUNNING,
            TRAY_NOTICE_EXIT);

        // Exit is the user's answer for next time too, so later closes exit silently; Settings turns it back on. The store
        // logs and absorbs its own write failures, and the notice then simply comes back next time.
        await NotesPreferences.UpdateAsync(
            preferences =>
            {
                preferences.TrayNoticeShown = true;
                preferences.KeepRunningInTray = keepRunning;
            },
            CancellationToken.None);
        return keepRunning;
    }

    /// <summary>Waits, for a bounded time, for the quick-note panel's queued writes. Never throws.</summary>
    internal async Task DrainQuickNoteWritesAsync()
    {
        var pending = QuickNotes.PendingWrites;
        var finished = await Task.WhenAny(pending, Task.Delay(QUICK_NOTE_WRITES_SHUTDOWN_WAIT_MS));
        if (finished != pending)
        {
            Log.Warn($"MainWindow - quick note writes still running at close - WaitMs={QUICK_NOTE_WRITES_SHUTDOWN_WAIT_MS}");
        }
        else if (pending.IsFaulted)
        {
            Log.Warn($"MainWindow - a queued quick note write failed - Error={pending.Exception?.InnerException?.GetType().Name}");
        }
    }

    /// <summary>Logs how long the box took from the press to typeable; the one number the instant-open goal is measured by.</summary>
    internal void ReportQuickCaptureShown(long elapsedMs) => Log.Info($"QuickCapture - shown - Ms={elapsedMs}");

    /// <summary>The tray and the menu: the box comes up without remembering a window to return to.</summary>
    [RelayCommand]
    private Task ShowQuickCaptureAsync() => ExecuteGuardedAsync(
        async () =>
        {
            var capture = await EnsureQuickCaptureAsync();
            if (!IsShuttingDown)
            {
                View?.ShowQuickCapture(capture, rememberForeground: false);
            }
        },
        nameof(ShowQuickCaptureAsync));

    /// <summary>Builds the box and its window, hidden, after start-up, so the first press is instant.</summary>
    internal async Task PrewarmQuickCaptureAsync()
    {
        try
        {
            var capture = await EnsureQuickCaptureAsync();
            View?.PrewarmQuickCapture(capture);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // A deliberately silent boundary: a cold first press is the only cost, and the press builds (and reports)
            // whatever the warm-up could not.
            Log.Warn($"MainWindow - quick note warm-up failed - Error={exception.GetType().Name}");
        }
    }

    /// <summary>Does what a second copy of the application asked: show the shell, open the box, or open a file.</summary>
    internal Task HandleInstanceCommandAsync(InstanceCommand command) => ExecuteGuardedAsync(
        async () =>
        {
            Log.Info($"MainWindow - instance command - Kind={command.Kind}");
            if (IsShuttingDown)
            {
                // Arrived just before the channel stopped: the draft is already flushed, so nothing new opens.
                return;
            }

            switch (command.Kind)
            {
                case InstanceCommandKind.QuickNote:
                    var capture = await EnsureQuickCaptureAsync();

                    // Again after the build: shutdown may have put the box away and flushed its draft meanwhile.
                    if (!IsShuttingDown)
                    {
                        View?.ShowQuickCapture(capture, rememberForeground: true);
                    }

                    break;
                case InstanceCommandKind.Open when command.Path is { } path && File.Exists(path):
                    View?.ShowFromTray();
                    await WhenInitializedAsync();
                    await OpenStartupPathAsync(path, CancellationToken.None);
                    break;
                case InstanceCommandKind.Open:
                    // The path is the user's own file name, so it is never logged.
                    Log.Warn("MainWindow - instance command ignored, the file is gone - Kind=Open");
                    View?.ShowFromTray();
                    break;
                default:
                    View?.ShowFromTray();
                    break;
            }
        },
        nameof(HandleInstanceCommandAsync));

    /// <summary>A new note holding <paramref name="text"/>, titled by its first line and not opened; for "Move to new note".</summary>
    private async Task<Guid> CreateUntitledNoteWithTextAsync(string text, CancellationToken cancellationToken)
    {
        var created = await _notes.CreateWithContentAsync(null, text, openTab: false, cancellationToken);
        await RefreshNotesAsync(cancellationToken);
        return created.Id;
    }

    /// <summary>A fresh note picker over this shell's notes.</summary>
    internal NotePickerViewModel CreateNotePicker() => new(_notes, Dialogs, Log);

    /// <summary>The jot box's ViewModel, built on first use; every caller waits for the same load of the target and draft.</summary>
    /// <remarks>A build that failed is tried again on the next call rather than cached.</remarks>
    internal Task<QuickCaptureViewModel> EnsureQuickCaptureAsync()
    {
        if (_quickCaptureBuild is { IsFaulted: true } or { IsCanceled: true })
        {
            _quickCaptureBuild = null;
        }

        return _quickCaptureBuild ??= BuildQuickCaptureAsync();
    }

    private async Task<QuickCaptureViewModel> BuildQuickCaptureAsync()
    {
        QuickCaptureViewModel capture = new(
            QuickNotes,
            Attachments,
            () => SelectedTab,
            this,
            Inbox,
            NotesPreferences,
            _quickNoteDrafts,
            CreateNotePicker(),
            StatusBar.ShowStickyMessage,
            Dialogs,
            Log);

        // Idempotent: the shell loads the preferences at startup, and this covers a box built before that finished.
        await NotesPreferences.LoadAsync(CancellationToken.None);
        await capture.LoadAsync(CancellationToken.None);

        // Published only now: a shutdown flush of a box whose draft never loaded would replace that draft.
        _quickCapture = capture;
        return capture;
    }

    public NoteTabViewModel? FindOpenTab(Guid noteId) => OpenTabs.FirstOrDefault(tab => tab.Id == noteId);

    public async Task<NoteAppendReceipt> AppendToNoteAsync(Guid noteId, string text, CancellationToken cancellationToken = default)
    {
        // Before the tabs are restored, a write to the store would land underneath the Inbox's own tab.
        await WhenInitializedAsync().WaitAsync(cancellationToken);
        var tab = FindOpenTab(noteId);
        if (tab != null)
        {
            if (!tab.CanAppend)
            {
                return new NoteAppendReceipt(NoteWriteOutcome.NotAppendable, string.Empty);
            }

            var appended = tab.AppendText(text);
            _lastAppends[noteId] = (appended, null);

            // Lands now; the tab's own expectation keeps the write conditional on nobody else having written.
            await tab.FlushAsync(cancellationToken);
            return new NoteAppendReceipt(NoteWriteOutcome.AppendedToTab, appended);
        }

        try
        {
            var result = await _notes.AppendAsync(noteId, text, cancellationToken);
            if (!result.Applied)
            {
                return new NoteAppendReceipt(NoteWriteOutcome.NoteMissing, string.Empty);
            }

            _lastAppends[noteId] = (result.Appended, result.UpdatedUtc);
            return new NoteAppendReceipt(NoteWriteOutcome.AppendedToStore, result.Appended);
        }
        catch (InvalidOperationException exception)
        {
            Log.Warn($"MainWindow - append refused, the note is bound to a file - NoteId={noteId} Reason={exception.Message}");
            return new NoteAppendReceipt(NoteWriteOutcome.NotAppendable, string.Empty);
        }
    }

    public async Task<JotUndoOutcome> RemoveAppendedAsync(Guid noteId, string appended, CancellationToken cancellationToken = default)
    {
        await WhenInitializedAsync().WaitAsync(cancellationToken);
        var tab = FindOpenTab(noteId);
        if (tab != null)
        {
            if (!tab.CanAppend)
            {
                return JotUndoOutcome.NotWritable;
            }

            if (!tab.TryRemoveAppended(appended))
            {
                return JotUndoOutcome.Changed;
            }

            await tab.FlushAsync(cancellationToken);
            return JotUndoOutcome.Removed;
        }

        // A later append to the same note (another jot, a card sent there) means this one is no longer last.
        DateTime? expectedUpdatedUtc = null;
        if (_lastAppends.TryGetValue(noteId, out var last))
        {
            if (!string.Equals(last.Appended, appended, StringComparison.Ordinal))
            {
                Log.Info($"MainWindow - appended text not taken back, another append followed it - NoteId={noteId}");
                return JotUndoOutcome.Changed;
            }

            expectedUpdatedUtc = last.UpdatedUtc;
        }

        var result = await _notes.RemoveTrailingTextAsync(noteId, appended, expectedUpdatedUtc, cancellationToken);
        if (result.Outcome == RewriteOutcome.Applied)
        {
            _lastAppends.Remove(noteId);
        }

        var outcome = result.Outcome switch
        {
            RewriteOutcome.Applied => JotUndoOutcome.Removed,
            RewriteOutcome.NoteMissing => JotUndoOutcome.NoteMissing,
            RewriteOutcome.LinkedFile or RewriteOutcome.TooLargeToKeep => JotUndoOutcome.NotWritable,
            _ => JotUndoOutcome.Changed
        };

        Log.Info($"MainWindow - appended text taken back - NoteId={noteId} Rewrite={result.Outcome} Outcome={outcome}");
        return outcome;
    }

    /// <summary>Opens the Inbox note, creating it when there is none yet.</summary>
    [RelayCommand]
    private Task OpenInboxAsync() => ExecuteGuardedAsync(
        async () =>
        {
            var id = await Inbox.GetOrCreateAsync(CancellationToken.None);
            await OpenNoteAsync(id);
        },
        nameof(OpenInboxAsync));

    /// <summary>Ctrl+Shift+D: today's note, made from "Template: Daily" the first time each day.</summary>
    [RelayCommand]
    private Task OpenDailyNoteAsync() => ExecuteGuardedAsync(
        async () =>
        {
            await FlushOpenTemplatesAsync();
            await Daily.OpenTodayAsync(CancellationToken.None);
        },
        nameof(OpenDailyNoteAsync));

    [RelayCommand]
    private Task CreateTemplateAsync() => ExecuteGuardedAsync(
        () => Daily.CreateTemplateAsync(CancellationToken.None),
        nameof(CreateTemplateAsync));

    /// <summary>Ctrl+Shift+L: shows the right column on its Todos tab.</summary>
    [RelayCommand]
    private Task ShowTodosAsync() => ExecuteGuardedAsync(
        async () =>
        {
            RightPanel.SelectedTab = RightPanelTab.Todos;
            if (!IsQuickNotesVisible)
            {
                IsQuickNotesVisible = true;
                await _appMeta.SetAsync(AppConstants.META_KEY_QUICK_NOTES_VISIBLE, bool.TrueString, CancellationToken.None);
            }
        },
        nameof(ShowTodosAsync));

    /// <summary>Edit &gt; Insert Template: the expanded template at the caret, as one undo step.</summary>
    [RelayCommand]
    private Task InsertTemplateAsync(string templateId) => ExecuteGuardedAsync(
        async () =>
        {
            var view = View;
            var tab = SelectedTab;
            if (view == null || tab is not { CanAppend: true })
            {
                StatusBar.ShowTransientMessage(INSERT_TEMPLATE_NO_NOTE_MESSAGE);
                return;
            }

            await FlushOpenTemplatesAsync();
            await Daily.InsertTemplateAsync(Guid.Parse(templateId), view, tab.Title, CancellationToken.None);
        },
        nameof(InsertTemplateAsync));

    /// <summary>File &gt; New Note from Template.</summary>
    [RelayCommand]
    private Task NewNoteFromTemplateAsync(string templateId) => ExecuteGuardedAsync(
        async () =>
        {
            await FlushOpenTemplatesAsync();
            await Daily.CreateFromTemplateAsync(Guid.Parse(templateId), CancellationToken.None);
        },
        nameof(NewNoteFromTemplateAsync));

    /// <summary>Saves any open template tab first: a template is read from the database, and typing in it may not be there yet.</summary>
    private async Task FlushOpenTemplatesAsync()
    {
        foreach (var tab in OpenTabs.ToList())
        {
            if (tab.Title.StartsWith(AppConstants.TEMPLATE_TITLE_PREFIX, StringComparison.OrdinalIgnoreCase))
            {
                await tab.FlushAsync(CancellationToken.None);
            }
        }
    }

    /// <summary>Rebuilds the template submenus, only when the set of templates or their names changed.</summary>
    /// <remarks>
    /// Called on load and after every database change, the shell's own autosaves included, so a template
    /// appears, renames and disappears without a restart. An unchanged list leaves the menus alone.
    /// </remarks>
    internal async Task RefreshTemplatesAsync(CancellationToken cancellationToken)
    {
        var templates = await _notes.ListTemplatesAsync(cancellationToken);
        var unchanged = templates.Count == InsertTemplateChoices.Count
            && templates.Select(template => template.Id.ToString(TEMPLATE_ID_FORMAT, CultureInfo.InvariantCulture))
                .SequenceEqual(InsertTemplateChoices.Select(choice => choice.Parameter), StringComparer.Ordinal)
            && templates.Select(template => DailyNoteCoordinator.TemplateNameOf(template.Title))
                .SequenceEqual(InsertTemplateChoices.Select(choice => choice.Label), StringComparer.Ordinal);
        if (unchanged)
        {
            return;
        }

        InsertTemplateChoices.Clear();
        NewFromTemplateChoices.Clear();
        foreach (var template in templates)
        {
            var id = template.Id.ToString(TEMPLATE_ID_FORMAT, CultureInfo.InvariantCulture);
            var name = DailyNoteCoordinator.TemplateNameOf(template.Title);
            InsertTemplateChoices.Add(new MenuChoiceViewModel(name, id, InsertTemplateCommand));
            NewFromTemplateChoices.Add(new MenuChoiceViewModel(name, id, NewNoteFromTemplateCommand));
        }

        HasTemplates = templates.Count > 0;
    }

    private async Task ShutdownCoreAsync()
    {
        try
        {
            // First: the chords, the tray and the instance channel go before the flush, so nothing starts new work.
            ShutdownStarting?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception exception)
        {
            // Last-resort boundary for the subscribers: shutdown must still write everything below.
            Log.Error("MainWindow - A shutdown-starting handler failed.", exception);
        }

        try
        {
            await Attachments.StopRecordingIfRunningAsync();
        }
        catch (Exception exception)
        {
            // A failed stop must not prevent the note buffers below from being written. The
            // session's own error handling has already preserved whatever frames reached disk.
            Log.Error("MainWindow - Recording could not be stopped during shutdown.", exception);
        }

        // Before the tabs: a card restored by an editor undo is queued here, and the note is saved without its text.
        // A card still in F2 edit is saved as Enter would, quietly: no dialog over a closing app. It queues, so drain after.
        await QuickNotes.FlushPendingEditsAsync(quiet: true);
        await DrainQuickNoteWritesAsync();

        try
        {
            await FlushPendingEditsAsync(CancellationToken.None);
        }
        catch (Exception exception)
        {
            Log.Error("MainWindow - Pending edits could not be flushed during shutdown.", exception);
        }

        if (QuickCaptureIfBuilt is { } capture)
        {
            // Never throws: the box's unsent text is the one thing here that exists nowhere else.
            await capture.FlushDraftAsync();
        }

        // A deferred autosave has no next tick once the process exits.
        foreach (var tab in OpenTabs.ToList())
        {
            try
            {
                if (await tab.SaveUnsavedCopyIfPendingAsync(CancellationToken.None) is { } copyPath)
                {
                    Log.Warn($"MainWindow - Unsaved edits were written to the conflicts folder. NoteId={tab.Id} Path={copyPath}");
                }
            }
            catch (Exception exception)
            {
                Log.Error($"MainWindow - Unsaved edits could not be preserved during shutdown. NoteId={tab.Id}", exception);
            }
        }

        try
        {
            await PersistLayoutAsync(CancellationToken.None);
        }
        catch (Exception exception)
        {
            Log.Error("MainWindow - Layout could not be persisted during shutdown.", exception);
        }
    }

    [RelayCommand]
    private Task ToggleLineNumbersAsync() => ExecuteGuardedAsync(
        async () =>
        {
            ShowLineNumbers = !ShowLineNumbers;
            await _appMeta.SetAsync(AppConstants.META_KEY_EDITOR_LINE_NUMBERS, ShowLineNumbers ? "1" : "0", CancellationToken.None);
        },
        nameof(ToggleLineNumbersAsync));

    [RelayCommand]
    private Task ToggleFunctionColumnAsync() => ExecuteGuardedAsync(
        async () =>
        {
            ShowFunctionColumn = !ShowFunctionColumn;
            await _appMeta.SetAsync(AppConstants.META_KEY_EDITOR_FUNCTION_COLUMN, ShowFunctionColumn ? "1" : "0", CancellationToken.None);
        },
        nameof(ToggleFunctionColumnAsync));

    [RelayCommand]
    private Task ToggleAlwaysOnTopAsync() => ExecuteGuardedAsync(
        async () =>
        {
            AlwaysOnTop = !AlwaysOnTop;
            await _appMeta.SetAsync(AppConstants.META_KEY_ALWAYS_ON_TOP, AlwaysOnTop ? "1" : "0", CancellationToken.None);
        },
        nameof(ToggleAlwaysOnTopAsync));

    [RelayCommand]
    private Task ToggleMonospaceFontAsync() => ExecuteGuardedAsync(
        async () =>
        {
            UseMonospaceFont = !UseMonospaceFont;
            await _appMeta.SetAsync(AppConstants.META_KEY_EDITOR_MONOSPACE, UseMonospaceFont ? "1" : "0", CancellationToken.None);
        },
        nameof(ToggleMonospaceFontAsync));

    private Task ChangeFontSizeAsync(int size) => ExecuteGuardedAsync(
        async () =>
        {
            var clamped = Math.Clamp(size, AppConstants.MIN_EDITOR_FONT_SIZE, AppConstants.MAX_EDITOR_FONT_SIZE);
            if (clamped == EditorFontSize)
            {
                return;
            }

            EditorFontSize = clamped;
            await _appMeta.SetAsync(
                AppConstants.META_KEY_EDITOR_FONT_SIZE,
                clamped.ToString(CultureInfo.InvariantCulture),
                CancellationToken.None);
        },
        nameof(ChangeFontSizeAsync));

    /// <summary>Handles the path the process was launched with, whatever kind of file it is.</summary>
    /// <remarks>
    /// <para>
    /// <b>An attachment is not text.</b> Both installers register <c>.nxrec</c>, so double-clicking
    /// a recording in Explorer or a file manager is a normal, expected gesture — and it used to
    /// read up to sixty-four megabytes of JPEG frame data through a UTF-8 <c>StreamReader</c> and
    /// persist the mojibake as a note. That is the one place where an ordinary action wrote garbage
    /// into the store this product exists to protect.
    /// </para>
    /// <para>
    /// The note has to exist before an attachment can hang off it, so an empty board gets the
    /// untitled note it would have got anyway.
    /// </para>
    /// </remarks>
    private async Task OpenStartupPathAsync(string path, CancellationToken cancellationToken)
    {
        var extension = Path.GetExtension(path);

        if (!AppConstants.AllowedAttachmentExtensions.Contains(extension))
        {
            await OpenPathAsync(path, cancellationToken);
            return;
        }

        if (SelectedTab == null && VisibleTabs.Count > 0)
        {
            SelectedTab = VisibleTabs[0];
        }

        // A folder whose tabs are all hidden still gets a note for the attachment, rather than dropping it.
        if (SelectedTab == null)
        {
            ActivateTab(AddTab(await CreateNoteInScopeAsync(cancellationToken)));
        }

        var targetTab = SelectedTab;
        if (targetTab == null)
        {
            return;
        }

        try
        {
            var attachment = await Attachments.ImportStartupFileAsync(targetTab.Id, path, cancellationToken);
            if (attachment != null)
            {
                await OpenViewerAsync([attachment], attachment.Id);
            }
        }
        catch (Exception exception) when (exception
            is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            Log.Error($"MainWindow - Startup attachment could not be imported. File={Path.GetFileName(path)}", exception);
            await Dialogs.ShowErrorAsync(
                "Could not open file",
                $"{Path.GetFileName(path)} was not opened. {Describe(exception)}");
        }
    }

    /// <summary>Opens a text file, reattaching to the note that already owns it when there is one.</summary>
    /// <remarks>
    /// <para>
    /// <b>The path is resolved first, and every comparison uses the resolved form.</b> A tab's
    /// stored path is always absolute; the argument is whatever was passed in. Launching
    /// <c>notpad notes.txt</c> from the folder holding an already-open <c>C:\work\notes.txt</c>
    /// used to miss the match, create a second note bound to the same file, and then let Ctrl+S in
    /// either tab silently overwrite the other's work — in the user's own file, outside the
    /// application's storage, while the losing tab reported itself as saved.
    /// </para>
    /// <para>
    /// <b>Reopening a file reattaches to its note rather than forking one.</b> Opening
    /// <c>crash.log</c>, attaching three screenshots, closing the tab and opening it again next
    /// week used to produce a brand-new row, with the evidence on a note the user was no longer
    /// looking at.
    /// </para>
    /// </remarks>
    private async Task OpenPathAsync(string path, CancellationToken cancellationToken)
    {
        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(path);
        }
        catch (Exception exception) when (exception
            is ArgumentException or NotSupportedException or PathTooLongException or IOException)
        {
            Log.Error($"MainWindow - Path could not be resolved. File={Path.GetFileName(path)}", exception);
            await Dialogs.ShowErrorAsync("Could not open file", $"That path could not be resolved. {Describe(exception)}");
            return;
        }

        foreach (var tab in OpenTabs)
        {
            if (string.Equals(tab.LinkedFilePath, fullPath, StringComparison.OrdinalIgnoreCase))
            {
                ActivateTab(tab);
                return;
            }
        }

        try
        {
            var existing = await _notes.FindByLinkedPathAsync(fullPath, cancellationToken);

            Note note;
            if (existing == null)
            {
                note = await _notes.CreateFromFileAsync(fullPath, cancellationToken);
                note.FolderId = await FileInScopeAsync(note.Id, cancellationToken) ?? note.FolderId;
            }
            else
            {
                // Marked open only once the reload worked, so a failed reload leaves no open row without a tab. Open,
                // the tab's folder is re-read like every other tab's, and the tab comes back at the next start.
                note = await _notes.ReloadFromFileAsync(existing.Id, fullPath, cancellationToken);
                await _notes.ReopenTabAsync(existing.Id, cancellationToken);
            }

            ActivateTab(AddTab(note));
            await PersistTabOrderAsync(cancellationToken);
        }
        catch (Exception exception) when (exception
            is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            // A file that cannot be opened is a normal outcome — it may be locked, gone, or a
            // gigabyte of log. The rest of the multi-select still opens.
            Log.Error($"MainWindow - File could not be opened. File={Path.GetFileName(fullPath)}", exception);
            await Dialogs.ShowErrorAsync("Could not open file", $"{Path.GetFileName(fullPath)} was not opened. {Describe(exception)}");
        }
    }

    private async Task SaveTabAsAsync(NoteTabViewModel tab, CancellationToken cancellationToken)
    {
        var suggested = FileNameSanitizer.ToSafeFileName(
            tab.Title,
            Path.GetExtension(tab.LinkedFilePath ?? string.Empty) is { Length: > 0 } extension
                ? extension
                : UNTITLED_FILE_EXTENSION);

        var path = await Dialogs.SaveFileAsync("Save as", suggested, UNTITLED_FILE_EXTENSION, FilePickerFilters.TextFiles);
        if (path == null)
        {
            return;
        }

        await WriteTabToFileAsync(tab, path, cancellationToken);
    }

    /// <summary>Writes the buffer to disk and brings the tab and the board back into agreement.</summary>
    /// <remarks>
    /// <c>SaveToFileAsync</c> renames the note to the file's name, so the tab header and the side
    /// panel both have to follow. Without this the tab strip kept reading "Untitled" while the
    /// database — and therefore the next launch — said <c>bug-123.txt</c>, and a rename straight
    /// afterwards prompted with the stale title.
    /// </remarks>
    private async Task WriteTabToFileAsync(NoteTabViewModel tab, string path, CancellationToken cancellationToken)
    {
        var encoding = tab.ResolveEncoding();
        var writtenContentHash = tab.ComputeContentHash();
        if (tab.IsFileBacked)
        {
            await _notes.SaveStreamedToFileAsync(tab.Id, path, tab.WriteContentTo, encoding, cancellationToken);
        }
        else
        {
            // Text and functions read at the same instant: the row takes both, so it never holds the new text with
            // functions encoded for the old one. The file gets the text only.
            await _notes.SaveToFileAsync(tab.Id, path, tab.GetContentForSave(), tab.EncodeLineFunctions(), encoding, cancellationToken);
        }
        await tab.MarkFileSavedAsync(path, encoding, writtenContentHash, cancellationToken);

        StatusBar.ShowTransientMessage($"Saved {Path.GetFileName(path)}");
        await RefreshNotesAsync(cancellationToken);
    }

    private async Task CloseAndPersistAsync(NoteTabViewModel tab, CancellationToken cancellationToken)
    {
        var wasSelected = ReferenceEquals(SelectedTab, tab);
        var index = VisibleTabs.IndexOf(tab);
        var scope = Folders.Scope;
        if (!await CloseTabCoreAsync(tab, cancellationToken))
        {
            return;
        }

        // Like a browser: closing the active tab activates its right-hand neighbour, else the left, among the
        // tabs this folder shows; closing a background tab leaves the active one alone. The index means nothing
        // once the folder changed during the close (a save prompt is awaited), so then only an invalid selection is fixed.
        if (wasSelected && scope == Folders.Scope && VisibleTabs.Count > 0)
        {
            SelectedTab = VisibleTabs[Math.Clamp(index, 0, VisibleTabs.Count - 1)];
        }
        else if (SelectedTab == null || !VisibleTabs.Contains(SelectedTab))
        {
            await SelectNeighbourAsync(cancellationToken);
        }

        await PersistTabOrderAsync(cancellationToken);
        await RefreshNotesAsync(cancellationToken);
    }

    /// <summary>
    /// Prompts for unsaved file changes, then marks the note closed and drops its tab. False when the
    /// user cancelled. Selection, tab order and the board are the caller's to update.
    /// </summary>
    private async Task<bool> CloseTabCoreAsync(NoteTabViewModel tab, CancellationToken cancellationToken)
    {
        // Two closes of one tab (Close Others while its X is clicked) must not both run: the second
        // would find a disposed, emptied buffer and offer to save it over the file.
        if (tab.IsClosing || !OpenTabs.Contains(tab))
        {
            return false;
        }

        tab.IsClosing = true;
        try
        {
            return await CloseTabGuardedAsync(tab, cancellationToken);
        }
        finally
        {
            tab.IsClosing = false;
        }
    }

    private async Task<bool> CloseTabGuardedAsync(NoteTabViewModel tab, CancellationToken cancellationToken)
    {
        // A huge-file tab is a real note whose edits live in the file, not the buffer. Offer to save
        // those, mark the note closed (the row stays), then tear down the disk reader.
        if (tab.IsHugeFile)
        {
            if (tab.HugeFile is { IsModified: true })
            {
                var answer = await Dialogs.AskSaveChangesAsync(tab.DescribeForPrompt());
                if (answer == SaveChangesResult.Cancel)
                {
                    return false;
                }

                if (answer == SaveChangesResult.Save)
                {
                    await tab.HugeFile.SaveAsync();
                }
            }

            await _notes.CloseTabAsync(tab.Id, cancellationToken);
            RememberClosedTab(tab.Id);
            RemoveTab(tab);
            return true;
        }

        // Hash compare, not the optimistic dirty flag: a note edited then reverted to exactly the file's
        // content has "no changes" and must not prompt (report #2).
        if (tab.HasUnsavedFileChanges)
        {
            var answer = await Dialogs.AskSaveChangesAsync(tab.DescribeForPrompt());

            if (answer == SaveChangesResult.Cancel)
            {
                return false;
            }

            if (answer == SaveChangesResult.Save)
            {
                if (tab.LinkedFilePath == null)
                {
                    await SaveTabAsAsync(tab, cancellationToken);
                }
                else
                {
                    await WriteTabToFileAsync(tab, tab.LinkedFilePath, cancellationToken);
                }
            }
        }

        await tab.FlushAsync(cancellationToken);

        // Closing sets is_open = 0 and nothing else. The note stays in the board forever.
        await _notes.CloseTabAsync(tab.Id, cancellationToken);

        RememberClosedTab(tab.Id);
        RemoveTab(tab);
        return true;
    }

    /// <summary>
    /// A file too large to load into the ordinary editor opens in the custom huge-file editor instead:
    /// it is read, edited and searched straight from disk and saved back to the same file, so a file of
    /// any size costs almost no memory and never a temporary copy. Returns true when it took the file.
    /// </summary>
    /// <summary>Whether a note's linked file is too large for the ordinary editor and belongs in the huge-file one.</summary>
    private static bool IsHugeLinkedFile(string? path)
    {
        if (path == null || IsRecordingExtension(path))
        {
            return false;
        }

        try
        {
            FileInfo info = new(path);
            return info.Exists && info.Length > AppConstants.LARGE_TEXT_FILE_BYTES;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }

    private static bool IsRecordingExtension(string path) =>
        string.Equals(Path.GetExtension(path), AppConstants.RECORDING_EXTENSION, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Adds a tab for a note. A note whose linked file is too large for the ordinary editor opens in
    /// the huge-file editor (read, edited and saved straight from disk); every note — huge or not — is
    /// a real database row, so screenshots, quick notes and formatting attach to it correctly.
    /// Shown in the strip only when the selected folder shows it; callers activate it with <see cref="ActivateTab"/>.
    /// </summary>
    private NoteTabViewModel AddTab(Note note)
    {
        if (IsHugeLinkedFile(note.LinkedFilePath))
        {
            LargeFileViewModel largeFile = new(note.LinkedFilePath!, Log, _languages);
            var hugeTab = NoteTabViewModel.CreateHugeFile(note, largeFile, _notes, _noteRows, _languages, Dialogs, Log);
            hugeTab.CloseRequested += OnTabCloseRequested;
            hugeTab.TabCommandRequested += OnTabCommandRequested;
            hugeTab.PropertyChanged += OnTabPropertyChanged;
            hugeTab.AutosaveBlocked += OnAutosaveBlocked;
            OpenTabs.Add(hugeTab);
            _openTabsById[hugeTab.Id] = hugeTab;
            if (IsShown(hugeTab))
            {
                VisibleTabs.Add(hugeTab);
            }

            // The one-time scan runs in the background; the tab is already on screen showing progress.
            _ = largeFile.InitializeAsync();
            return hugeTab;
        }

        NoteTabViewModel tab = new(note, _notes, _noteRows, _languages, Dialogs, Log);
        tab.CloseRequested += OnTabCloseRequested;
        tab.TabCommandRequested += OnTabCommandRequested;
        tab.PropertyChanged += OnTabPropertyChanged;
        tab.AutosaveBlocked += OnAutosaveBlocked;
        OpenTabs.Add(tab);
        _openTabsById[tab.Id] = tab;
        if (IsShown(tab))
        {
            VisibleTabs.Add(tab);
        }

        if (tab.IsFileBacked)
        {
            // The text is on disk, not in the row: fetch it in the background while the tab is
            // already on screen. Async void boundary through the guard, which reports failures.
            _ = ExecuteGuardedAsync(() => tab.StreamFromFileAsync(CancellationToken.None), nameof(AddTab));
        }

        return tab;
    }

    /// <summary>
    /// A file dropped onto, or browsed from, a fresh empty note: the note takes the file over
    /// instead of a new tab opening. A note with text or a link of its own gets the ordinary
    /// open-in-a-new-tab behaviour.
    /// </summary>
    public Task OpenFileIntoSelectedTabAsync(string path) => ExecuteGuardedAsync(
        async () =>
        {
            var fullPath = Path.GetFullPath(path);

            // A file too large for the ordinary editor never gets adopted into the current note; it
            // opens as its own huge-file tab (a real note) through the normal open path.
            var tab = SelectedTab;
            if (IsHugeLinkedFile(fullPath) || tab == null || tab.LinkedFilePath != null || tab.ContentLength > 0 || tab.IsStreaming)
            {
                await OpenPathAsync(path, CancellationToken.None);
                return;
            }
            foreach (var other in OpenTabs)
            {
                if (string.Equals(other.LinkedFilePath, fullPath, StringComparison.OrdinalIgnoreCase))
                {
                    ActivateTab(other);
                    return;
                }
            }

            var note = await _notes.ReloadFromFileAsync(tab.Id, fullPath, CancellationToken.None);
            await tab.ApplyLanguageAsync(_languages.ResolveByPath(fullPath), CancellationToken.None);
            await tab.AdoptFileAsync(note, CancellationToken.None);
            await RefreshNotesAsync(CancellationToken.None);
            StatusBar.ShowTransientMessage($"Opened {Path.GetFileName(fullPath)} in this note");
        },
        nameof(OpenFileIntoSelectedTabAsync));

    /// <summary>The drop zone's Browse button.</summary>
    [RelayCommand]
    private Task BrowseFileIntoSelectedTabAsync() => ExecuteGuardedAsync(
        async () =>
        {
            var paths = await Dialogs.OpenFilesAsync("Open file in this note", allowMultiple: false, FilePickerFilters.TextFiles);
            if (paths.Count > 0)
            {
                await OpenFileIntoSelectedTabAsync(paths[0]);
            }
        },
        nameof(BrowseFileIntoSelectedTabAsync));

    private void RemoveTab(NoteTabViewModel tab)
    {
        tab.CloseRequested -= OnTabCloseRequested;
        tab.TabCommandRequested -= OnTabCommandRequested;
        tab.PropertyChanged -= OnTabPropertyChanged;
        tab.AutosaveBlocked -= OnAutosaveBlocked;
        VisibleTabs.Remove(tab);
        OpenTabs.Remove(tab);

        // Only this tab's entry: a second tab over the same note (never expected) keeps its own.
        _openTabsById.TryRemove(new KeyValuePair<Guid, NoteTabViewModel>(tab.Id, tab));
        tab.Dispose();

        if (tab.HadLargeDocument)
        {
            ReclaimLargeAllocations();
        }
    }

    /// <summary>
    /// Hands the memory a just-closed large note used back to the operating system. .NET keeps
    /// freed gigabytes on its own heap by default, so after a streamed file is closed the process
    /// stays as large as it was until this runs: a compacting collection that shrinks the working
    /// set. Rare and deliberate, only after a multi-gigabyte note closes.
    /// </summary>
    private static void ReclaimLargeAllocations()
    {
        GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
        GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
    }

    /// <summary>The attachment ids on a note, read before anything deletes the rows.</summary>
    private async Task<IReadOnlyList<Guid>> ReadAttachmentIdsAsync(Guid noteId, CancellationToken cancellationToken)
    {
        var attachments = await _attachmentRows.ListForNoteAsync(noteId, cancellationToken);

        List<Guid> ids = new(attachments.Count);
        foreach (var attachment in attachments)
        {
            ids.Add(attachment.Id);
        }

        return ids;
    }

    /// <summary>Creates an untitled note when the last one has just been deleted.</summary>
    /// <remarks>
    /// The application is never empty. Deleting the only note used to leave an empty editor and an
    /// empty board until the user thought to press Ctrl+N, which is the one moment where "there is
    /// always a note open" is visibly untrue.
    /// </remarks>
    private async Task EnsureANoteIsOpenAsync(CancellationToken cancellationToken)
    {
        if (OpenTabs.Count > 0 || TotalNoteCount > 0)
        {
            return;
        }

        ActivateTab(AddTab(await CreateNoteInScopeAsync(cancellationToken)));
        await RefreshNotesAsync(cancellationToken);
    }

    private async Task SelectNeighbourAsync(CancellationToken cancellationToken)
    {
        SelectedTab = VisibleTabs.Count > 0 ? VisibleTabs[^1] : null;

        if (SelectedTab == null)
        {
            await Attachments.LoadAsync(null, cancellationToken);
            await QuickNotes.LoadAsync(null, cancellationToken);
        }
    }

    private async Task SelectRestoredTabAsync(CancellationToken cancellationToken)
    {
        // Only the restored folder's tabs: a stored active note that folder hides is not selected, the folder wins.
        if (VisibleTabs.Count == 0)
        {
            await Attachments.LoadAsync(null, cancellationToken);
            await QuickNotes.LoadAsync(null, cancellationToken);
            return;
        }

        if (SelectedTab != null)
        {
            // A startup file argument already chose one, and it is the one the user asked for.
            return;
        }

        var storedId = await _appMeta.GetAsync(AppConstants.META_KEY_ACTIVE_NOTE_ID, cancellationToken);
        if (Guid.TryParse(storedId, out var activeId))
        {
            foreach (var tab in VisibleTabs)
            {
                if (tab.Id == activeId)
                {
                    SelectedTab = tab;
                    return;
                }
            }
        }

        SelectedTab = VisibleTabs[0];
    }

    private async Task ApplySelectedTabAsync(NoteTabViewModel? tab, CancellationToken cancellationToken)
    {
        // Ctrl+Tab held down starts one of these per tab. After every await, a newer selection wins,
        // so the panels (and the note a capture lands on) always follow the visible tab.
        await FlushPendingEditsAsync(cancellationToken);
        if (!ReferenceEquals(SelectedTab, tab))
        {
            return;
        }

        if (tab == null)
        {
            await Attachments.LoadAsync(null, cancellationToken);
            await QuickNotes.LoadAsync(null, cancellationToken);
            return;
        }

        await _appMeta.SetAsync(
            AppConstants.META_KEY_ACTIVE_NOTE_ID,
            tab.Id.ToString("D", CultureInfo.InvariantCulture),
            cancellationToken);
        if (!ReferenceEquals(SelectedTab, tab))
        {
            return;
        }

        await Attachments.LoadAsync(tab.Id, cancellationToken);
        if (ReferenceEquals(SelectedTab, tab))
        {
            await QuickNotes.LoadAsync(tab.Id, cancellationToken);
        }
    }

    private async Task RefreshNotesAsync(CancellationToken cancellationToken)
    {
        // A slower query for an older search term must not overwrite a newer one's rows.
        var generation = ++_notesRefreshGeneration;
        var scope = Folders.Scope;
        var summaries = await _notes.SearchPageAsync(SearchTerm, scope, 0, cancellationToken);
        var total = await _notes.CountNotesAsync(SearchTerm, scope, cancellationToken);
        if (generation != _notesRefreshGeneration)
        {
            return;
        }

        // Rebuilding the rows makes the list control momentarily move its selection, which writes
        // back through SelectedNoteItem. Suppress the open-on-select for the duration so a data
        // refresh — a note created by another process, say — never yanks the user onto another tab.
        // The single click that opens a note happens outside this window and is unaffected.
        _refreshingNotes = true;
        try
        {
            Notes.Clear();
            foreach (var summary in summaries)
            {
                Notes.Add(CreateRow(summary));
            }

            TotalNoteCount = total;
            OnPropertyChanged(nameof(HasMoreNotes));
            OnPropertyChanged(nameof(NoteCountText));
            SyncSelectedNoteToActiveTab();   // the rows were rebuilt; re-point the selection at the active note
        }
        finally
        {
            _refreshingNotes = false;
        }
    }

    /// <summary>A board row for a summary, titled from the note's open tab when it has one.</summary>
    /// <remarks>
    /// <b>The tab's title is newer than any row read.</b> A refresh queries before it renders, and a title typed into a
    /// new note in between (Ctrl+N, then straight into the first line) used to be renamed in place on the old rows and
    /// then lost when the refresh replaced them with rows read before the save: the board said "Untitled" until the next
    /// change, and nothing renamed it again.
    /// </remarks>
    private NoteListItemViewModel CreateRow(NoteSummary summary)
    {
        NoteListItemViewModel row = new(summary, _languages.GetDisplayName(summary.LanguageId), this);
        if (FindTab(summary.Id) is { } tab)
        {
            row.ApplyTitle(tab.Title);
        }

        return row;
    }

    private Task PersistTabOrderAsync(CancellationToken cancellationToken)
    {
        List<Guid> ordered = [];
        foreach (var tab in OpenTabs)
        {
            ordered.Add(tab.Id);
        }

        return _notes.PersistTabOrderAsync(ordered, cancellationToken);
    }

    private async Task RestoreLayoutAsync(CancellationToken cancellationToken)
    {
        var storedFontSize = await _appMeta.GetAsync(AppConstants.META_KEY_EDITOR_FONT_SIZE, cancellationToken);
        if (int.TryParse(storedFontSize, NumberStyles.Integer, CultureInfo.InvariantCulture, out var fontSize))
        {
            EditorFontSize = Math.Clamp(fontSize, AppConstants.MIN_EDITOR_FONT_SIZE, AppConstants.MAX_EDITOR_FONT_SIZE);
        }

        ShowLineNumbers = string.Equals(await _appMeta.GetAsync(AppConstants.META_KEY_EDITOR_LINE_NUMBERS, cancellationToken), "1", StringComparison.Ordinal);
        ShowFunctionColumn = !string.Equals(await _appMeta.GetAsync(AppConstants.META_KEY_EDITOR_FUNCTION_COLUMN, cancellationToken), "0", StringComparison.Ordinal);
        UseMonospaceFont = string.Equals(await _appMeta.GetAsync(AppConstants.META_KEY_EDITOR_MONOSPACE, cancellationToken), "1", StringComparison.Ordinal);
        AlwaysOnTop = string.Equals(await _appMeta.GetAsync(AppConstants.META_KEY_ALWAYS_ON_TOP, cancellationToken), "1", StringComparison.Ordinal);

        var storedWidth = await _appMeta.GetAsync(AppConstants.META_KEY_SIDE_PANEL_WIDTH, cancellationToken);
        if (double.TryParse(storedWidth, NumberStyles.Float, CultureInfo.InvariantCulture, out var width)
            && width >= AppConstants.MIN_SIDE_PANEL_WIDTH)
        {
            SidePanelWidth = width;
        }

        var storedVisible = await _appMeta.GetAsync(AppConstants.META_KEY_SIDE_PANEL_VISIBLE, cancellationToken);
        if (bool.TryParse(storedVisible, out var visible))
        {
            IsSidePanelVisible = visible;
        }

        var storedQuickNotes = await _appMeta.GetAsync(AppConstants.META_KEY_QUICK_NOTES_VISIBLE, cancellationToken);
        if (bool.TryParse(storedQuickNotes, out var quickNotesVisible))
        {
            IsQuickNotesVisible = quickNotesVisible;
        }

        await RightPanel.LoadAsync(cancellationToken);
        await RunSyncStepAsync(() => RefreshTemplatesAsync(cancellationToken), nameof(RefreshTemplatesAsync));
        await RunSyncStepAsync(RestoreScopeAsync, nameof(RestoreScopeAsync));

        // Applied after both, because the column width depends on the visibility as well as the
        // width, and the change handler above only fires when the value actually changes.
        SidePanelColumnWidth = IsSidePanelVisible ? SidePanelWidth : 0d;
        OnPropertyChanged(nameof(SidePanelMinWidth));

        var bounds = await _appMeta.GetJsonAsync<WindowBounds>(AppConstants.META_KEY_MAIN_WINDOW_BOUNDS, cancellationToken);
        if (bounds != null)
        {
            View?.ApplyBounds(bounds);
        }

        var viewerBounds = await _appMeta.GetJsonAsync<WindowBounds>(
            AppConstants.META_KEY_VIEWER_WINDOW_BOUNDS, cancellationToken);

        if (viewerBounds != null && viewerBounds.IsUsable)
        {
            View?.ApplyViewerBounds(viewerBounds);
        }
    }

    /// <summary>The folder the board showed last time; one deleted since falls back to All notes.</summary>
    private async Task RestoreScopeAsync()
    {
        var stored = await _appMeta.GetJsonAsync<StoredNoteListScope>(AppConstants.META_KEY_NOTE_LIST_SCOPE, CancellationToken.None);
        await Folders.LoadAsync(stored?.ToScope() ?? NoteListScope.All);
    }

    private async Task PersistLayoutAsync(CancellationToken cancellationToken)
    {
        await _appMeta.SetAsync(
            AppConstants.META_KEY_SIDE_PANEL_WIDTH,
            SidePanelWidth.ToString(CultureInfo.InvariantCulture),
            cancellationToken);

        await _appMeta.SetAsync(
            AppConstants.META_KEY_SIDE_PANEL_VISIBLE,
            IsSidePanelVisible ? bool.TrueString : bool.FalseString,
            cancellationToken);

        var bounds = View?.ReadBounds();
        if (bounds != null && bounds.IsUsable)
        {
            await _appMeta.SetJsonAsync(AppConstants.META_KEY_MAIN_WINDOW_BOUNDS, bounds, cancellationToken);
        }

        var viewerBounds = View?.ReadViewerBounds();
        if (viewerBounds != null && viewerBounds.IsUsable)
        {
            await _appMeta.SetJsonAsync(AppConstants.META_KEY_VIEWER_WINDOW_BOUNDS, viewerBounds, cancellationToken);
        }

        if (SelectedTab != null)
        {
            await _appMeta.SetAsync(
                AppConstants.META_KEY_ACTIVE_NOTE_ID,
                SelectedTab.Id.ToString("D", CultureInfo.InvariantCulture),
                cancellationToken);
        }
    }

    /// <summary>A fresh viewer ViewModel. The window disposes whichever one it is showing.</summary>
    /// <remarks>
    /// One instance per open rather than one for the lifetime of the app: a viewer holds a
    /// recording reader, a decode task and a cache of decoded frames, and keeping that resident
    /// after the window is closed would be tens of megabytes held for nothing.
    /// </remarks>
    private ViewerWindowViewModel CreateViewer() =>
        new(_fileStore, _codec, _attachmentService, _thumbnails, Attachments.RefreshItemAsync, Dialogs, Log);

    private NoteTabViewModel? FindTab(Guid noteId)
    {
        foreach (var tab in OpenTabs)
        {
            if (tab.Id == noteId)
            {
                return tab;
            }
        }

        return null;
    }

    /// <summary>Whether the dropdown's current folder shows <paramref name="tab"/>.</summary>
    private bool IsShown(NoteTabViewModel tab) => Folders.Shows(Folders.Scope, tab.FolderId);

    /// <summary>Makes <paramref name="tab"/> active; when the selected folder hides it, the dropdown first switches to the tab's folder.</summary>
    /// <remarks>Every "open this note" path comes here, so a note is never opened invisibly behind another folder.</remarks>
    private NoteTabViewModel ActivateTab(NoteTabViewModel tab)
    {
        if (!IsShown(tab))
        {
            _activating = tab;
            try
            {
                // Raises ScopeChanged synchronously; its handler shows the new folder's tabs with this one active.
                Folders.SelectScope(Folders.ScopeOf(tab.FolderId));
            }
            finally
            {
                _activating = null;
            }
        }

        if (!ReferenceEquals(SelectedTab, tab))
        {
            ShowTabs(tab);
        }

        return tab;
    }

    /// <summary>
    /// Brings the strip in line with the selected folder and activates <paramref name="select"/> (null: none). Adds the newly shown tabs first,
    /// selects, and only then removes the hidden ones, so the strip never loses its selected item mid-switch.
    /// </summary>
    /// <remarks>
    /// Removing the selected item from the strip's items makes it write <c>SelectedTab = null</c> back, which would flash the
    /// welcome view and record a null activation between the two folders. <see cref="VisibleTabs"/> is always an in-order
    /// subsequence of <see cref="OpenTabs"/>, so one forward pass places every insert.
    /// </remarks>
    private void ShowTabs(NoteTabViewModel? select)
    {
        var scope = Folders.Scope;
        HashSet<NoteTabViewModel> shown = [.. OpenTabs.Where(tab => Folders.Shows(scope, tab.FolderId))];
        if (select != null)
        {
            shown.Add(select);
        }

        var visibleIndex = 0;
        foreach (var tab in OpenTabs)
        {
            if (visibleIndex < VisibleTabs.Count && ReferenceEquals(VisibleTabs[visibleIndex], tab))
            {
                visibleIndex++;
            }
            else if (shown.Contains(tab))
            {
                VisibleTabs.Insert(visibleIndex, tab);
                visibleIndex++;
            }
        }

        SelectedTab = select;

        for (var i = VisibleTabs.Count - 1; i >= 0; i--)
        {
            if (!shown.Contains(VisibleTabs[i]))
            {
                VisibleTabs.RemoveAt(i);
            }
        }
    }

    /// <summary>The tab to show when the dropdown changes: the folder's last active one, else the current one if it stays, else the first.</summary>
    private NoteTabViewModel? PickTabForScope()
    {
        if (_activeTabByScope.TryGetValue(Folders.Scope, out var lastId) && FindTab(lastId) is { } last && IsShown(last))
        {
            return last;
        }

        if (SelectedTab is { } current && IsShown(current))
        {
            return current;
        }

        return OpenTabs.FirstOrDefault(IsShown);
    }

    /// <summary>
    /// After tab folders changed: keeps the active tab if its folder is still shown. When it is not, a note this window moved
    /// itself leaves and its nearest shown neighbour (right first) takes over; one moved by anyone else is followed.
    /// </summary>
    /// <remarks>
    /// Following switches the dropdown to the note's folder. A move made by another copy or the MCP server, or a folder
    /// that only now became listed, has no gesture of the user's behind it, and swapping the document under the caret
    /// would send the rest of the sentence into another note.
    /// </remarks>
    private void ReconcileVisibleTabs()
    {
        var current = SelectedTab;
        if (current == null || IsShown(current))
        {
            // A tab that arrives in a folder with no active tab does not take focus.
            ShowTabs(current);
            return;
        }

        if (!_movedHere.Contains(current.Id))
        {
            ActivateTab(current);
            return;
        }

        var index = VisibleTabs.IndexOf(current);
        var candidate = VisibleTabs.Skip(index + 1).FirstOrDefault(IsShown)
            ?? VisibleTabs.Take(Math.Max(index, 0)).LastOrDefault(IsShown)
            ?? OpenTabs.FirstOrDefault(IsShown);
        ShowTabs(candidate);
    }

    /// <summary>Re-reads the folder of every open tab's note and moves tabs in or out of the strip. A newer read wins.</summary>
    /// <remarks>
    /// Only the tabs open when the read started are updated: a note created meanwhile is written in two steps (created,
    /// then filed), and a read between them would otherwise take its new tab out of the folder the user is typing in.
    /// </remarks>
    private async Task RefreshTabFoldersAsync(CancellationToken cancellationToken)
    {
        var generation = ++_tabFoldersGeneration;
        List<NoteTabViewModel> tabs = [.. OpenTabs];
        if (tabs.Count == 0)
        {
            return;
        }

        var folders = await _noteRows.ListFoldersAsync([.. tabs.Select(tab => tab.Id)], cancellationToken);
        if (generation != _tabFoldersGeneration || _disposed)
        {
            return;
        }

        foreach (var tab in tabs)
        {
            if (_openTabsById.TryGetValue(tab.Id, out var open) && ReferenceEquals(open, tab) && folders.TryGetValue(tab.Id, out var folderId))
            {
                tab.FolderId = folderId;
            }
        }

        ReconcileVisibleTabs();

        // Every move this window made before the read started is in it now, and has been handled.
        _movedHere.Clear();
    }

    /// <summary>
    /// Files a note the shell just created (a template, a file) in the folder being looked at, so opening it
    /// does not switch the dropdown away. Best effort: a failure leaves it unfiled, and the dropdown then follows it.
    /// </summary>
    /// <returns>The folder it was filed in, or null when it stays where it was.</returns>
    private async Task<Guid?> FileInScopeAsync(Guid noteId, CancellationToken cancellationToken)
    {
        if (Folders.Scope is not { Kind: NoteListScopeKind.Folder, FolderId: { } folderId })
        {
            return null;
        }

        try
        {
            return await _noteFolders.MoveNoteAsync(noteId, folderId, cancellationToken) ? folderId : null;
        }
        catch (DataStoreException exception)
        {
            // The row is already open: throwing here would leave it without a tab until the next start.
            Log.Warn($"MainWindow - new note left unfiled - NoteId={noteId} FolderId={folderId} Failure={exception.Failure}");
            return null;
        }
    }

    /// <summary>A note the shell creates for the user's own gesture, filed in the folder being looked at.</summary>
    private Task<Note> CreateNoteInScopeAsync(CancellationToken cancellationToken) =>
        Folders.Scope is { Kind: NoteListScopeKind.Folder, FolderId: { } folderId }
            ? _notes.CreateInFolderAsync(folderId, cancellationToken)
            : _notes.CreateAsync(cancellationToken: cancellationToken);

    private NoteListItemViewModel? FindRow(Guid noteId)
    {
        foreach (var row in Notes)
        {
            if (row.Id == noteId)
            {
                return row;
            }
        }

        return null;
    }

    private void OnTabCloseRequested(object? sender, EventArgs e)
    {
        if (sender is NoteTabViewModel tab)
        {
            _ = ExecuteGuardedAsync(() => CloseAndPersistAsync(tab, CancellationToken.None), nameof(OnTabCloseRequested));
        }
    }

    /// <summary>A tab's title changed (its first line, a rename, another writer): only its row follows, in place.</summary>
    private void OnTabPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is not NoteTabViewModel tab)
        {
            return;
        }

        if (e.PropertyName == nameof(NoteTabViewModel.Title))
        {
            FindRow(tab.Id)?.ApplyTitle(tab.Title);
        }
        else if (ReferenceEquals(tab, SelectedTab)
                 && e.PropertyName is nameof(NoteTabViewModel.LanguageId)
                     or nameof(NoteTabViewModel.LinkedFilePath)
                     or nameof(NoteTabViewModel.IsStreaming)
                     or nameof(NoteTabViewModel.IsFileBacked))
        {
            // Adopting a large file makes the tab file-backed (no history); a code language has no spelling.
            NotifySelectedTabCapabilities();
        }
    }

    private void OnTabCommandRequested(object? sender, TabCommand command)
    {
        if (sender is NoteTabViewModel tab)
        {
            _ = ExecuteGuardedAsync(() => RunTabCommandAsync(tab, command), nameof(OnTabCommandRequested));
        }
    }

    /// <summary>When the selection is gone or hidden: <paramref name="keep"/> if the strip still shows it, else the last visible tab.</summary>
    private void SelectKeepOrLastVisible(NoteTabViewModel keep)
    {
        if (SelectedTab == null || !VisibleTabs.Contains(SelectedTab))
        {
            SelectedTab = VisibleTabs.Contains(keep) ? keep : VisibleTabs.LastOrDefault();
        }
    }

    /// <summary>Closes <paramref name="targets"/> with <paramref name="keep"/> active throughout; a Cancel on any prompt stops the batch.</summary>
    private async Task CloseTabsAsync(NoteTabViewModel keep, IReadOnlyList<NoteTabViewModel> targets)
    {
        SelectedTab = keep;
        foreach (var target in targets)
        {
            if (!OpenTabs.Contains(target))
            {
                continue;
            }

            var closed = await CloseTabCoreAsync(target, CancellationToken.None);
            SelectKeepOrLastVisible(keep);

            if (!closed && OpenTabs.Contains(target))
            {
                break;   // the user cancelled this tab's save prompt
            }
        }

        SelectKeepOrLastVisible(keep);
        await PersistTabOrderAsync(CancellationToken.None);
        await RefreshNotesAsync(CancellationToken.None);
    }

    private async Task RunTabCommandAsync(NoteTabViewModel tab, TabCommand command)
    {
        switch (command)
        {
            case TabCommand.CloseOthers:
                await CloseTabsAsync(tab, VisibleTabs.Where(other => other != tab).ToList());
                break;

            case TabCommand.CloseToTheRight:
                await CloseTabsAsync(tab, VisibleTabs.Skip(VisibleTabs.IndexOf(tab) + 1).ToList());
                break;

            case TabCommand.CopyFilePath when tab.LinkedFilePath != null:
                await _clipboard.SetTextAsync(tab.LinkedFilePath);
                StatusBar.ShowTransientMessage("File path copied.");
                break;

            case TabCommand.RevealInFolder when tab.LinkedFilePath != null:
                if (!_shell.TryRevealFileInFolder(tab.LinkedFilePath))
                {
                    StatusBar.ShowTransientMessage("Could not show the file in its folder.");
                }

                break;

            case TabCommand.ShowHistory:
                SelectedTab = tab;
                await ShowHistoryForAsync(tab);
                break;

            default:
                break;   // a guarded case whose condition did not hold (no linked file)
        }
    }

    /// <summary>Surfaces a lost autosave without interrupting the typing that produced it.</summary>
    private void OnAutosaveBlocked(object? sender, string message) => StatusBar.ShowStickyMessage(message);

    private void OnSearchTick(object? sender, EventArgs e)
    {
        _searchTimer.Stop();
        _ = ExecuteGuardedAsync(() => RefreshNotesAsync(CancellationToken.None), nameof(OnSearchTick));
    }
}
