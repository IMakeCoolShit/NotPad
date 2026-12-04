using Avalonia.Threading;
using CommunityToolkit.Mvvm.Input;
using NotPad.Core;
using NotPad.Core.Data;
using NotPad.Core.Imaging;
using NotPad.Core.Services;
using NotPad.Core.Storage;
using NotPad.Services;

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

    /// <summary>Completes when <see cref="InitializeAsync"/> has finished, whether or not it succeeded.</summary>
    /// <remarks>The hotkeys are taken before the tabs are restored, so a jot can arrive before the Inbox tab could be open.</remarks>
    private readonly TaskCompletionSource _initialized = new(TaskCreationOptions.RunContinuationsAsynchronously);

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

    public AttachmentsPanelViewModel Attachments { get; }

    public QuickNotesPanelViewModel QuickNotes { get; }

    public StatusBarViewModel StatusBar { get; }

    /// <summary>The right-hand column's tab container.</summary>
    public RightPanelViewModel RightPanel { get; }

    public CaptureOptionsViewModel CaptureOptions { get; }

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

    [RelayCommand]
    private void Exit() => View?.RequestClose();

    private readonly IAppPaths _paths;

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
}
