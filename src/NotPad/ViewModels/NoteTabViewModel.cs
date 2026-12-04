using System.Globalization;
using System.Text;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using NotPad.Core;
using NotPad.Core.Data;
using NotPad.Core.LargeFiles;
using NotPad.Core.Models;
using NotPad.Core.Notes;
using NotPad.Core.Services;
using NotPad.Core.Spelling;
using NotPad.Services;
using NotPad.Views.Controls;

namespace NotPad.ViewModels;

/// <summary>One open tab: its document, its autosave timer and its link to a file on disk.</summary>
/// <remarks>
/// <para>
/// A note is a database row from the moment it is created; the autosave timer only decides when keystrokes reach
/// it. <see cref="IsFileDirty"/> tracks the linked file on disk and is the only state that can prompt to save.
/// </para>
/// <para>
/// A failed autosave (say, the database locked by a second copy of the app) re-arms the timer instead of
/// throwing. Every autosave states the timestamp it expects the row to carry; if another copy wrote first, this
/// buffer goes to a file under <c>conflicts/</c> and the user is told where.
/// </para>
/// </remarks>
internal sealed partial class NoteTabViewModel : ViewModelBase, IDisposable
{
    private const int WORD_COUNT_DEBOUNCE_MS = 400;

    private readonly INoteService _notes;
    private readonly INoteRepository _noteRows;
    private readonly LanguageCatalog _languages;
    private readonly InMemoryDocument _inMemory;
    private readonly InMemorySearch _inMemorySearch;
    private readonly DispatcherTimer _autosaveTimer;
    private readonly DispatcherTimer _wordCountTimer;
    private DateTime _lastKnownUpdatedUtc;

    /// <summary>The content signature the linked file / DB row is known to hold, for "no changes = no save".</summary>
    private ulong _savedContentHash;

    /// <summary>
    /// True once <see cref="_savedContentHash"/> is text this tab really read from or wrote to the linked file. A tab built
    /// from the stored row only has the row's text, which autosave may have moved past the file.
    /// </summary>
    private bool _fileBaselineKnown;

    /// <summary>Volatile: written on the UI thread, read by the folder sync's "is this note being edited" check.</summary>
    private volatile bool _hasPendingContent;

    /// <summary>
    /// The buffer's text may differ from the row's: an edit touched text since the last applied save or load, or a save
    /// lost to another writer. False means only functions are pending, which save without touching the text.
    /// </summary>
    private bool _pendingTouchedText;

    /// <summary>
    /// A save lost to another writer and its conflict file could not be written: this buffer holds the only copy of its
    /// text, so no reload may replace it and closing the tab writes it out.
    /// </summary>
    private bool _textOnlyInBuffer;

    /// <summary>The functions the row is known to hold for the buffer's text (encoded), to tell this tab's changes from another writer's.</summary>
    private string? _savedLineFunctions;
    private bool _loading;

    /// <summary>The fonts as last stored (see <see cref="NoteFormatStore"/>), to skip writing them when unchanged.</summary>
    private string? _savedFormats;

    /// <summary>False until the stored fonts were read: saving before then would wipe them.</summary>
    private bool _formatsLoaded;

    /// <summary>The newest database save, so a flush can wait for one another caller started.</summary>
    private Task _saveInFlight = Task.CompletedTask;

    /// <summary>The document held this many characters or more when it closed: worth reclaiming the memory.</summary>
    internal const int LARGE_DOCUMENT_CHARS = 4 * 1024 * 1024;
    private bool _disposed;

    public NoteTabViewModel(
        Note note,
        INoteService notes,
        INoteRepository noteRows,
        LanguageCatalog languages,
        IDialogService dialogs,
        ILogSink log)
        : base(dialogs, log)
    {
        _notes = notes;
        _noteRows = noteRows;
        _languages = languages;

        Id = note.Id;
        _inMemory = new InMemoryDocument(note.Content, note.LineFunctions);
        _savedLineFunctions = _inMemory.EncodeFunctions();
        _inMemorySearch = new InMemorySearch(_inMemory);
        _savedContentHash = _inMemory.ComputeContentHash();
        CaretOffset = Math.Clamp(note.CaretOffset, 0, (int)_inMemory.CharCount);
        _lastKnownUpdatedUtc = note.UpdatedUtc;

        Title = note.Title;
        FolderId = note.FolderId;
        LanguageId = note.LanguageId;
        LinkedFilePath = note.LinkedFilePath;
        EncodingName = note.EncodingName;
        WordWrap = note.WordWrap;
        SpellCheck = note.SpellCheck;
        IsFileBacked = note.LinkedFilePath != null && note.Content.Length == 0 && IsLargeFile(note.LinkedFilePath);
        HasBeenTyped = note.Content.Length > 0;

        _autosaveTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(AppConstants.AUTOSAVE_DEBOUNCE_MS)
        };

        _autosaveTimer.Tick += OnAutosaveTickAsync;
        _wordCountTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(WORD_COUNT_DEBOUNCE_MS) };
        _wordCountTimer.Tick += OnWordCountTick;
        WordCount = CountWords(note.Content);
        _inMemory.Changed += OnDocumentChanged;
        _ = LoadFormatsAsync();
    }

    /// <summary>Reads the note's stored fonts into the document. Fonts set before they arrived win.</summary>
    private async Task LoadFormatsAsync()
    {
        try
        {
            var encoded = await NoteFormatStore.LoadAsync(Id);
            if (!_disposed && encoded != null && !_inMemory.HasFormats)
            {
                _inMemory.LoadFormats(encoded);
            }

            _savedFormats = _inMemory.HasFormats ? encoded : null;
        }
        catch (Exception exception)
        {
            // The text is unaffected; this session shows the note without its fonts and keeps the stored ones.
            Log.Error($"NoteTab - Fonts could not be read. NoteId={Id}", exception);
            return;
        }

        _formatsLoaded = true;
    }

    private void OnWordCountTick(object? sender, EventArgs e)
    {
        _wordCountTimer.Stop();
        if (_disposed)
        {
            return;
        }

        if (_inMemory.CharCount > AppConstants.WORD_COUNT_MAX_CHARS)
        {
            // Walking a huge text on every pause is what a notepad must not do; the status bar
            // shows the character count alone.
            OnPropertyChanged(nameof(LengthText));
            return;
        }

        WordCount = CountWords(_inMemory.GetFullText());
    }

    /// <summary>
    /// Set when this tab shows a file too large to load into a note. The document stays empty; the
    /// file is read line by line straight from disk by this view model, so the tab renders in the
    /// ordinary editor area at almost no memory cost. Null on every normal tab.
    /// </summary>
    public LargeFileViewModel? HugeFile { get; private set; }

    /// <summary>True when this tab is a streamed, read-only view of a huge file rather than a note.</summary>
    public bool IsHugeFile => HugeFile != null;

    /// <summary>
    /// A tab that shows a file too big to hold in memory. It is bound to a real database note (its text
    /// stays empty; the file on disk is the content), so screenshots, quick notes and formatting attach
    /// to it like any other note. It never autosaves the document — the huge-file view owns the file.
    /// </summary>
    public static NoteTabViewModel CreateHugeFile(
        Note note,
        LargeFileViewModel hugeFile,
        INoteService notes,
        INoteRepository noteRows,
        LanguageCatalog languages,
        IDialogService dialogs,
        ILogSink log)
    {
        var tab = new NoteTabViewModel(note, notes, noteRows, languages, dialogs, log)
        {
            HugeFile = hugeFile,
            IsFileBacked = false,   // nothing is ever read into the document; the model owns the file
            HasBeenTyped = true,    // never offer the fresh-note drop zone over a huge file
        };

        // Keep the tab's "edited" dot in step with the file's modified state.
        hugeFile.PropertyChanged += tab.OnHugeFileStateChanged;
        return tab;
    }

    /// <summary>Raised by the tab's close glyph. The shell decides what closing means.</summary>
    public event EventHandler? CloseRequested;

    /// <summary>
    /// Raised when an autosave wrote nothing and the user has to be told why. The argument is the
    /// sentence to show.
    /// </summary>
    /// <remarks>
    /// An event rather than an injected status bar, matching <see cref="CloseRequested"/>: the tab
    /// has no business knowing which strip its message lands on, and the shell already subscribes
    /// and unsubscribes on exactly the same schedule.
    /// </remarks>
    public event EventHandler<string>? AutosaveBlocked;

    /// <summary>
    /// Raised after the buffer's text or line functions change: an edit, undo/redo, ReplaceContent, or a finished
    /// stream load. Not raised while a load is in progress.
    /// </summary>
    public event EventHandler? ContentChanged;

    public Guid Id { get; }

    /// <summary>
    /// The document the one editor draws and edits. A normal note owns an in-memory document; a
    /// huge-file tab resolves to the disk-backed document once indexing finishes (and to the empty
    /// in-memory one before then, which is never shown — the huge-file host renders that tab).
    /// </summary>
    public IEditorDocument EditorDocument => IsHugeFile ? (HugeFile?.Document ?? _inMemory) : _inMemory;

    /// <summary>The note's text as it should be written to the database.</summary>
    public string GetContentForSave()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _inMemory.GetFullText();
    }

    /// <summary>Streams the note's text to a writer, for saving to a linked file without a giant string.</summary>
    public void WriteContentTo(TextWriter writer) => _inMemory.WriteTextTo(writer);

    /// <summary>The note's length in saved characters. O(1).</summary>
    public long ContentLength => _inMemory.CharCount;

    /// <summary>The find/replace backend for this tab: in-memory for a note, disk-backed for a huge file.</summary>
    public IEditorSearch Search => IsHugeFile ? (HugeFile as IEditorSearch ?? _inMemorySearch) : _inMemorySearch;

    /// <summary>
    /// True when a file-linked note's buffer no longer matches the file on disk. Compares a content
    /// signature, so a manual revert back to the saved text reads as "no changes" (report #2). A note
    /// with no linked file autosaves to the database and never prompts, so it is never "unsaved" here.
    /// </summary>
    /// <remarks>A disposed tab's buffer has been cleared, so it is never "unsaved": answering Save for
    /// it would write an empty file.</remarks>
    public bool HasUnsavedFileChanges =>
        !_disposed && LinkedFilePath != null && _inMemory.ComputeContentHash() != _savedContentHash;

    /// <summary>Set while a close is prompting or writing, so a second close of the same tab is ignored.</summary>
    public bool IsClosing { get; set; }

    /// <summary>
    /// The editor state shown in the shell status bar: a huge file's own status (lines/size, "Saving…",
    /// "Saved"), or a normal note's last-saved time.
    /// </summary>
    public string EditorStatusText => IsHugeFile ? (HugeFile?.StatusText ?? string.Empty) : SavedText;

    /// <summary>Re-raises <see cref="EditorStatusText"/> when the huge file's status changes.</summary>
    public void NotifyEditorStatusChanged() => OnPropertyChanged(nameof(EditorStatusText));

    [ObservableProperty]
    public partial string Title { get; set; }

    /// <summary>The note's folder, null when unfiled. Mirrors <c>notes.folder_id</c>; the shell updates it after moves and external changes.</summary>
    [ObservableProperty]
    public partial Guid? FolderId { get; set; }

    [ObservableProperty]
    public partial string LanguageId { get; set; }

    [ObservableProperty]
    public partial string? LinkedFilePath { get; set; }

    [ObservableProperty]
    public partial string EncodingName { get; set; }

    [ObservableProperty]
    public partial bool WordWrap { get; set; }

    /// <summary>True when the linked file on disk no longer matches this buffer.</summary>
    [ObservableProperty]
    public partial bool IsFileDirty { get; set; }

    [ObservableProperty]
    public partial int CaretOffset { get; set; }

    /// <summary>One-based caret line, pushed in by the editor control.</summary>
    [ObservableProperty]
    public partial int CaretLine { get; set; } = 1;

    /// <summary>One-based caret column, pushed in by the editor control.</summary>
    [ObservableProperty]
    public partial int CaretColumn { get; set; } = 1;

    [ObservableProperty]
    public partial DateTime? LastSavedUtc { get; set; }

    /// <summary>The scope name the editor needs to colour this document, or null for plain text.</summary>
    public string? ScopeName => _languages.GetScopeName(LanguageId);

    public string PositionText => string.Create(CultureInfo.InvariantCulture, $"Ln {CaretLine}, Col {CaretColumn}");

    public string LengthText => IsHugeFile
        ? (HugeFile?.SizeSummary ?? string.Empty)
        : _inMemory.CharCount > AppConstants.WORD_COUNT_MAX_CHARS
            ? string.Create(CultureInfo.InvariantCulture, $"{_inMemory.CharCount:N0} chars")
            : string.Create(CultureInfo.InvariantCulture, $"{WordCount:N0} words \u00b7 {_inMemory.CharCount:N0} chars");

    /// <summary>
    /// The note's text lives in the linked file, not the database: the file was too large to
    /// copy in, so it is streamed into the editor and saved back with Ctrl+S. Autosave to the
    /// database is off for such a note.
    /// </summary>
    [ObservableProperty]
    public partial bool IsFileBacked { get; private set; }

    /// <summary>The large file is still arriving; the editor is read-only until it has.</summary>
    [ObservableProperty]
    public partial bool IsStreaming { get; set; }

    /// <summary>Set at close when the document was large, so the shell can hand the memory back to the OS.</summary>
    public bool HadLargeDocument { get; private set; }

    [ObservableProperty]
    public partial string StreamingText { get; set; } = string.Empty;

    /// <summary>
    /// Whether this note has ever held text in this session. A fresh, empty, unlinked note
    /// shows the file drop zone; the first character typed retires it for good.
    /// </summary>
    [ObservableProperty]
    public partial bool HasBeenTyped { get; set; }

    /// <summary>Whether text from outside the editor (a quick capture) may be appended to this buffer.</summary>
    /// <remarks>Never while the tab is closing: its buffer is about to be saved or dropped, and text added now could be lost.</remarks>
    public bool CanAppend => !IsHugeFile && !IsFileBacked && !IsStreaming && !IsClosing && !_disposed;

    /// <summary>The <c>updated_utc</c> this tab expects the row to carry: the expectation for a conditional write.</summary>
    internal DateTime LastKnownUpdatedUtc => _lastKnownUpdatedUtc;

    /// <summary>Version history applies to notes whose text lives in the database, not to huge or file-backed tabs.</summary>
    public bool CanShowHistory => !IsHugeFile && !IsFileBacked;

    /// <summary>True while there are edits not yet written to the database. Safe to read from any thread.</summary>
    public bool HasPendingEdits => _hasPendingContent;

    /// <summary>True while the buffer holds text the database does not: pending edits, or a lost save with no conflict file.</summary>
    public bool HoldsUnsavedText => _hasPendingContent || _textOnlyInBuffer;

    /// <summary>This note's own "Check spelling" setting (the global toggle is applied on top by the view).</summary>
    [ObservableProperty]
    public partial bool SpellCheck { get; set; }

    partial void OnSpellCheckChanged(bool value) => OnPropertyChanged(nameof(SpellCheckEffective));

    partial void OnIsFileBackedChanged(bool value)
    {
        OnPropertyChanged(nameof(CanShowHistory));
        OnPropertyChanged(nameof(CanAppend));
        OnPropertyChanged(nameof(SupportsLineFunctions));
    }

    /// <summary>
    /// Whether lines in this tab can carry functions: a note whose text lives in the database. Huge and streamed
    /// (file-backed) tabs have no stored text to attach them to.
    /// </summary>
    public bool SupportsLineFunctions => !IsHugeFile && !IsFileBacked;

    /// <summary>The function of zero-based <paramref name="line"/>; None for a tab without functions or a line outside the note.</summary>
    public LineFunction GetLineFunction(long line) =>
        SupportsLineFunctions ? _inMemory.GetFunction(line) : LineFunction.None;

    /// <summary>The line functions the next save would store, or null for none.</summary>
    public string? EncodeLineFunctions() => SupportsLineFunctions ? _inMemory.EncodeFunctions() : null;

    /// <summary>True when <paramref name="encoded"/>, read against the buffer, gives exactly the buffer's functions.</summary>
    public bool HasEquivalentLineFunctions(string? encoded) =>
        _inMemory.HasSameFunctions(LineFunctionCodec.Decode(encoded, _inMemory.Lines, out _));

    /// <summary>
    /// Sets the function of <paramref name="lineIndex"/>, only if that line still reads exactly <paramref name="expectedLine"/>
    /// with <paramref name="expectedFunction"/>. One undo step; the text is untouched.
    /// </summary>
    /// <returns>
    /// True when the line now has <paramref name="function"/> (already having it writes nothing); false when the line moved,
    /// changed or got another function since the caller read it, or the tab cannot be edited, and nothing is written then.
    /// </returns>
    public bool TrySetLineFunction(int lineIndex, string expectedLine, LineFunction expectedFunction, LineFunction function)
    {
        if (!SupportsLineFunctions || IsStreaming || IsClosing || _disposed || lineIndex < 0 || lineIndex >= _inMemory.LineCount)
        {
            return false;
        }

        var current = _inMemory.GetFunction(lineIndex);
        if (!string.Equals(_inMemory.GetLine(lineIndex), expectedLine, StringComparison.Ordinal) || current != expectedFunction)
        {
            return false;
        }

        if (current != function)
        {
            _inMemory.SetFunctions(lineIndex, [function]);
        }

        return true;
    }

    /// <summary>Spell check applies: the note's setting is on, it is prose, and it is not a huge file.</summary>
    public bool SpellCheckEffective => SpellCheck && !IsHugeFile && ProseLanguages.IsProse(LanguageId);

    /// <summary>How many words the note holds. Counted on a short delay after typing stops.</summary>
    [ObservableProperty]
    public partial int WordCount { get; set; }

    partial void OnWordCountChanged(int value) => OnPropertyChanged(nameof(LengthText));

    /// <summary>Runs of non-whitespace; the same count a word processor's status bar shows.</summary>
    internal static int CountWords(string text)
    {
        var count = 0;
        var inWord = false;
        foreach (var c in text)
        {
            if (char.IsWhiteSpace(c))
            {
                inWord = false;
            }
            else if (!inWord)
            {
                inWord = true;
                count++;
            }
        }

        return count;
    }

    public string SavedText => LastSavedUtc.HasValue
        ? $"Saved {LastSavedUtc.Value.ToLocalTime().ToString(AppConstants.DISPLAY_TIME_FORMAT, CultureInfo.InvariantCulture)}"
        : string.Empty;

    /// <summary>
    /// True when the tab has edits not yet written to its file: a huge file with real changes, or a
    /// linked note whose buffer differs from the file. Drives the "edited" dot in the tab title, like
    /// other editors. An unlinked note autosaves to the database and is never "edited" in this sense.
    /// </summary>
    public bool IsEdited => IsHugeFile ? (HugeFile?.IsModified ?? false) : IsFileDirty;

    /// <summary>What the tab strip shows: the title, with a dot when it has unsaved edits.</summary>
    public string HeaderText => IsEdited ? $"{Title} ●" : Title;

    /// <summary>Re-raises the header/edited state when the huge file's modified flag changes.</summary>
    internal void OnHugeFileStateChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(LargeFileViewModel.IsModified))
        {
            OnPropertyChanged(nameof(IsEdited));
            OnPropertyChanged(nameof(HeaderText));
        }
    }

    public string LanguageDisplayName => _languages.GetDisplayName(LanguageId);

    /// <summary>The tab's hover text: the linked file's path when there is one, else the title.</summary>
    public string TabTooltip => LinkedFilePath ?? Title;

    public bool HasLinkedFile => LinkedFilePath != null;

    /// <summary>The encoding to write the linked file with, falling back when the name is unknown.</summary>
    /// <remarks>
    /// <para>
    /// <c>InvariantGlobalization</c> is on, so <c>Encoding.GetEncoding</c> resolves only the UTF
    /// family, ASCII and Latin-1. A note whose stored encoding name came from a build with a
    /// different globalisation posture would otherwise throw here — during a save, which is the
    /// worst possible moment — so an unresolvable name degrades to UTF-8 without a BOM.
    /// </para>
    /// </remarks>
    public Encoding ResolveEncoding()
    {
        try
        {
            return Encoding.GetEncoding(EncodingName);
        }
        catch (ArgumentException exception)
        {
            Log.Warn($"NoteTab - Encoding could not be resolved and UTF-8 was used. NoteId={Id} Encoding={EncodingName} Reason={exception.Message}");
            return new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        }
    }

    public async Task ApplyLanguageAsync(string languageId, CancellationToken cancellationToken = default)
    {
        if (string.Equals(LanguageId, languageId, StringComparison.Ordinal))
        {
            return;
        }

        LanguageId = languageId;
        await WriteSettingAsync(token => _notes.SetLanguageAsync(Id, languageId, token), cancellationToken);
    }

    public async Task ApplyWordWrapAsync(bool wordWrap, CancellationToken cancellationToken = default)
    {
        if (WordWrap == wordWrap)
        {
            return;
        }

        WordWrap = wordWrap;
        await WriteSettingAsync(token => _notes.SetWordWrapAsync(Id, wordWrap, token), cancellationToken);
    }

    public async Task ApplySpellCheckAsync(bool enabled, CancellationToken cancellationToken = default)
    {
        if (SpellCheck == enabled)
        {
            return;
        }

        SpellCheck = enabled;
        await WriteSettingAsync(token => _notes.SetSpellCheckAsync(Id, enabled, token), cancellationToken);
    }

    /// <summary>Writes one of this note's settings, then takes the timestamp that write stamped on the row.</summary>
    /// <remarks>
    /// A setting write stamps the row whatever it holds, so the stamp is adopted only when the row was still at this
    /// tab's version just before it. Otherwise another copy wrote in between, perhaps text this tab never saw: the row is
    /// reloaded, or, with edits pending, the next autosave reports the conflict instead of saving over that text.
    /// </remarks>
    private async Task WriteSettingAsync(Func<CancellationToken, Task> write, CancellationToken cancellationToken)
    {
        // A save in flight moves the expectation when it lands; it must not read as another writer.
        while (!_saveInFlight.IsCompleted)
        {
            await Task.WhenAny(_saveInFlight);
        }

        var before = await _noteRows.GetUpdatedUtcAsync(Id, cancellationToken);
        await write(cancellationToken);

        // Huge and file-backed tabs keep their text in the file, so the row has none to miss.
        if (IsHugeFile || IsFileBacked || before == _lastKnownUpdatedUtc)
        {
            await AdoptStoredTimestampAsync(cancellationToken);
            return;
        }

        await ReloadFromDatabaseIfChangedAsync(cancellationToken);
    }

    public async Task ApplyTitleAsync(string title, CancellationToken cancellationToken = default)
    {
        // Pending typing is written first, so this tab's own autosave can never race the rename and be reported as
        // another copy's edit.
        await FlushAsync(cancellationToken);

        var result = await _notes.RenameAsync(Id, title, _lastKnownUpdatedUtc, cancellationToken);
        Title = result.Title;

        if (result.ExpectationHeld)
        {
            _lastKnownUpdatedUtc = result.UpdatedUtc;
            return;
        }

        // Somebody else wrote in between: their change is shown now, not after the watcher's next pass, so a
        // keystroke in that gap does not conflict.
        await ReloadFromDatabaseIfChangedAsync(cancellationToken);
    }

    /// <summary>The editor control reports a highlighting failure here so that it reaches the log.</summary>
    /// <remarks>
    /// The code-behind holds no services by design, so it hands the failure to the tab it is
    /// showing rather than swallowing it or reaching for a static logger.
    /// </remarks>
    public void ReportEditorFailure(string message, Exception exception) =>
        Log.Error($"NoteEditor - {message} NoteId={Id}", exception);

    /// <summary>A one-line description of the tab for a confirmation prompt.</summary>
    public string DescribeForPrompt() => LinkedFilePath == null
        ? Title
        : string.Create(CultureInfo.InvariantCulture, $"{Title} ({LinkedFilePath})");

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _autosaveTimer.Stop();
        _autosaveTimer.Tick -= OnAutosaveTickAsync;
        _inMemory.Changed -= OnDocumentChanged;
        ContentChanged = null;
        _wordCountTimer.Stop();

        // A streamed note leaves its text in memory. Nothing else references the tab once it is
        // removed, but clearing the lines and the undo history here is what turns "closed the note"
        // into "gave the memory back", which the shell then returns to the OS.
        // A huge-file tab holds the disk reader and its small cache; drop them and ask the shell to
        // trim the working set, the same as a closed streamed note.
        var hadHugeFile = HugeFile != null;
        if (HugeFile != null)
        {
            HugeFile.PropertyChanged -= OnHugeFileStateChanged;
        }

        HugeFile?.Dispose();
        HugeFile = null;

        HadLargeDocument = hadHugeFile || _inMemory.CharCount >= LARGE_DOCUMENT_CHARS;
        _inMemory.Clear();
    }

    partial void OnTitleChanged(string value)
    {
        OnPropertyChanged(nameof(HeaderText));
        OnPropertyChanged(nameof(TabTooltip));
    }

    partial void OnIsFileDirtyChanged(bool value)
    {
        OnPropertyChanged(nameof(IsEdited));
        OnPropertyChanged(nameof(HeaderText));
    }

    partial void OnLanguageIdChanged(string value)
    {
        OnPropertyChanged(nameof(LanguageDisplayName));
        OnPropertyChanged(nameof(ScopeName));
        OnPropertyChanged(nameof(SpellCheckEffective));
    }

    partial void OnLinkedFilePathChanged(string? value)
    {
        OnPropertyChanged(nameof(HasLinkedFile));
        OnPropertyChanged(nameof(TabTooltip));
    }

    partial void OnCaretLineChanged(int value) => OnPropertyChanged(nameof(PositionText));

    partial void OnCaretColumnChanged(int value) => OnPropertyChanged(nameof(PositionText));

    partial void OnLastSavedUtcChanged(DateTime? value)
    {
        OnPropertyChanged(nameof(SavedText));
        OnPropertyChanged(nameof(EditorStatusText));
    }

    [RelayCommand]
    private void Close() => CloseRequested?.Invoke(this, EventArgs.Empty);

    /// <summary>Raised by the tab's context menu. The shell owns the other tabs and the clipboard.</summary>
    public event EventHandler<TabCommand>? TabCommandRequested;

    [RelayCommand]
    private void RequestTabCommand(TabCommand command) => TabCommandRequested?.Invoke(this, command);
}
