using Avalonia.Threading;
using CommunityToolkit.Mvvm.Input;
using NotPad.Core;
using NotPad.Core.Data;
using NotPad.Core.Imaging;
using NotPad.Core.Recording.Editing;
using NotPad.Core.Services;
using NotPad.Core.Storage;
using NotPad.Services;

namespace NotPad.ViewModels;

/// <summary>The shell: tabs, the notes board, the menus and everything shutdown has to finish.</summary>
/// <remarks>
/// Closing a tab only sets <c>is_open = 0</c>; the note stays on the board. The one path that removes a note is
/// <see cref="DeleteNoteAsync"/>, behind a confirmation. Every command body runs inside <c>ExecuteGuardedAsync</c>,
/// so a failure is logged and shown, and the app keeps running. The class is split into partial files by concern
/// (<c>MainWindowViewModel.Tabs.cs</c>, <c>.Folders.cs</c>, <c>.NoteList.cs</c>, ...).
/// </remarks>
internal sealed partial class MainWindowViewModel : ViewModelBase, IShellHost, INoteListCommands, INoteNavigator, INoteWriter, IDisposable
{
    private readonly IAppPaths _paths;
    private readonly IShellService _shell;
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
    private readonly IRecordingEditService _recordingEdits;
    private readonly IClipboardService _clipboard;

    /// <summary>Completes when <see cref="InitializeAsync"/> has finished, whether or not it succeeded.</summary>
    /// <remarks>The hotkeys are taken before the tabs are restored, so a jot can arrive before the Inbox tab could be open.</remarks>
    private readonly TaskCompletionSource _initialized = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>True once the stored layout has been read; before that the defaults on screen are not the user's.</summary>
    private bool _layoutRestored;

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
        IRecordingEditService recordingEdits,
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
        _recordingEdits = recordingEdits;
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

    /// <summary>Assigned by the window's code-behind. Null before the window is constructed, and again after it closes.</summary>
    /// <remarks>
    /// Nulled on close because <c>ReadBounds</c> on a closed window returns the origin with the last size, a rectangle
    /// that looks valid enough to persist and would reopen the shell in the top-left corner.
    /// </remarks>
    public IMainWindowView? View { get; set; }

    /// <summary>The window's code-behind reports a failure here so that it reaches the log.</summary>
    /// <remarks>The code-behind holds no services by design.</remarks>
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
    /// An untitled note is created only when the database holds no notes at all; a user who closed every tab
    /// gets an empty editor area, not a tab reopened for them.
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
        _layoutRestored = true;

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

        // Started after the first load, so writes from another process show up without a manual reload.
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
            UnsubscribeTab(tab);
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

            // Before the move is armed: a Cancel at the quit prompt would otherwise leave it pending for the next quit.
            if (!await ConfirmUnsavedFileChangesAsync())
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
