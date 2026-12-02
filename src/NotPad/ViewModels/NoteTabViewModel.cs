using System.Globalization;
using System.Text;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using NotPad.Core;
using NotPad.Converters;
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
/// <b>A note is never unsaved.</b> It is a database row from the moment it is created, and the
/// timer below only decides <i>when</i> the latest keystrokes reach that row, never whether they
/// do. <see cref="IsFileDirty"/> is a different thing entirely: it tracks the copy of the buffer
/// that lives outside the application, in the file this tab is linked to, and it is the only
/// state in the app that can produce a "save your changes?" prompt.
/// </para>
/// <para>
/// <b>Autosave failure re-arms rather than throwing.</b> If the database is momentarily locked —
/// which the plan expects when a second copy of the app is open — the content flag is put back
/// and the timer restarted, so the next tick tries again. Turning a transient lock into a modal
/// error while the user is typing would be worse than the lock.
/// </para>
/// <para>
/// <b>Every autosave states the timestamp it expects the row to carry.</b> Two copies of the
/// application restore the same open tabs and therefore hold two live 500 ms timers over one row.
/// An unconditional write meant the second one replaced the first one's paragraph wholesale, both
/// succeeded, neither knew, and the losing tab went on displaying text that existed nowhere. The
/// losing buffer is now written to a file under <c>conflicts/</c> and the user is told where.
/// </para>
/// </remarks>
internal sealed partial class NoteTabViewModel : ViewModelBase, IDisposable
{
    /// <summary>Document length that adds one millisecond to the autosave debounce.</summary>
    /// <remarks>
    /// Flattening the rope into a string is O(n) and runs on the UI thread, so a fixed 500 ms
    /// debounce that is right for a 5 KB note re-serialises a 40 MB one twice a second. Scaling
    /// the interval with the document keeps small notes as responsive as they were and stops a
    /// large one from spending the session copying itself.
    /// </remarks>
    private const int AUTOSAVE_DEBOUNCE_CHARS_PER_MS = 20_000;

    /// <summary>Longest the debounce may stretch to, however large the document is.</summary>
    private const int MAX_AUTOSAVE_DEBOUNCE_MS = 5_000;
    private const int WORD_COUNT_DEBOUNCE_MS = 400;

    /// <summary>Old plus new lines past which rebuilding line functions by diff runs off the UI thread.</summary>
    private const int BACKGROUND_REMAP_LINES = 5_000;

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

    /// <summary>Volatile: written on the UI thread, read by the folder sync's "is this note being edited" check.</summary>
    private volatile bool _hasPendingContent;

    /// <summary>
    /// The buffer's text may differ from the row's: an edit touched text since the last applied save or load, or a save
    /// lost to another writer. False means only functions are pending, which save without touching the text.
    /// </summary>
    private bool _pendingTouchedText;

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

    /// <summary>
    /// Adds <paramref name="text"/> as the last line(s) of the note, as one undoable edit that autosaves like typing,
    /// and returns exactly what was inserted, line break before it included.
    /// </summary>
    /// <remarks>
    /// Going through the buffer rather than the store is what keeps an open note safe: the tab's own
    /// save carries the appended text together with whatever the user typed and has not saved yet.
    /// The returned text is what <see cref="TryRemoveAppended"/> takes back out.
    /// </remarks>
    /// <exception cref="InvalidOperationException"><see cref="CanAppend"/> is false.</exception>
    public string AppendText(string text)
    {
        if (!CanAppend)
        {
            throw new InvalidOperationException("This tab cannot take appended text.");
        }

        var last = _inMemory.LineCount - 1;
        var length = _inMemory.GetLineLength(last);
        var separator = _inMemory.CharCount == 0 || length == 0 ? string.Empty : "\n";
        var inserted = separator + text.TrimEnd('\r', '\n') + "\n";
        _inMemory.InsertText(last, length, inserted);
        return inserted;
    }

    /// <summary>Takes <paramref name="appended"/> back off the end of the buffer as one undo step, only if the buffer still ends with exactly it.</summary>
    /// <remarks>Compared line by line, so a note whose newline is CRLF is matched the same as LF. False when <see cref="CanAppend"/> is false or the end differs.</remarks>
    public bool TryRemoveAppended(string appended)
    {
        if (!CanAppend || appended.Length == 0)
        {
            return false;
        }

        var normalised = appended.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        if (!normalised.EndsWith('\n'))
        {
            return false;
        }

        // k line breaks give k + 1 segments; the last is always empty because the text ends with a line break.
        var segments = normalised.Split('\n');
        var breaks = segments.Length - 1;
        var lastLine = _inMemory.LineCount - 1;
        var startLine = lastLine - breaks;
        if (startLine < 0 || _inMemory.GetLine(lastLine).Length != 0)
        {
            return false;
        }

        for (var i = 1; i < breaks; i++)
        {
            if (!string.Equals(segments[i], _inMemory.GetLine(startLine + i), StringComparison.Ordinal))
            {
                return false;
            }
        }

        var first = _inMemory.GetLine(startLine);
        if (!first.EndsWith(segments[0], StringComparison.Ordinal))
        {
            return false;
        }

        _inMemory.DeleteRange(startLine, first.Length - segments[0].Length, lastLine, 0);
        CaretOffset = Math.Clamp(CaretOffset, 0, (int)_inMemory.CharCount);
        return true;
    }

    /// <summary>Replaces the whole text with <paramref name="content"/>, as one undo step that autosaves like typing.</summary>
    /// <remarks>
    /// Used for a restore into an open file-linked tab: as an edit, it leaves the tab out of step with its file
    /// (<see cref="IsFileDirty"/>), so the file is saved or the close prompts, and Undo brings the previous text back.
    /// </remarks>
    /// <exception cref="InvalidOperationException"><see cref="CanAppend"/> is false.</exception>
    public void ReplaceAllText(string content) => ReplaceAllText(content, null);

    /// <summary>As <see cref="ReplaceAllText(string)"/>, with the line functions stored for <paramref name="content"/> (null for none).</summary>
    /// <exception cref="InvalidOperationException"><see cref="CanAppend"/> is false.</exception>
    public void ReplaceAllText(string content, string? encodedFunctions)
    {
        if (!CanAppend)
        {
            throw new InvalidOperationException("This tab cannot take replaced text.");
        }

        var lines = LineFunctionCodec.SplitLines(content);
        var functions = LineFunctionCodec.Decode(encodedFunctions, lines, out _) ?? new LineFunction[lines.Length];
        _inMemory.ReplaceLines(0, _inMemory.LineCount, lines, functions);
        CaretOffset = Math.Clamp(CaretOffset, 0, (int)_inMemory.CharCount);
    }

    /// <summary>
    /// Adds <paramref name="line"/> as the note's last text line with <paramref name="function"/>, as one undo step, leaving
    /// an empty line after it. False for a tab without functions, a streaming, closing or disposed tab, or a line that
    /// contains a line break.
    /// </summary>
    /// <remarks>The line goes onto the last line when that one is empty, else after it.</remarks>
    public bool TryAppendLine(string line, LineFunction function)
    {
        if (!SupportsLineFunctions || IsStreaming || IsClosing || _disposed || line.AsSpan().IndexOfAny('\r', '\n') >= 0)
        {
            return false;
        }

        var last = _inMemory.LineCount - 1;
        var lastText = _inMemory.GetLine(last);
        var lastFunction = _inMemory.GetFunction(last);
        if (lastText.Length == 0)
        {
            _inMemory.ReplaceLines(last, 1, [line, string.Empty], [function, lastFunction]);
        }
        else
        {
            _inMemory.ReplaceLines(last, 1, [lastText, line, string.Empty], [lastFunction, function, LineFunction.None]);
        }

        return true;
    }

    private static bool IsLargeFile(string path)
    {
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

    /// <summary>
    /// Reads the linked file into the editor in chunks, letting the window paint between them.
    /// Nothing about the file's size is checked first: a gigabyte simply takes a while and the
    /// banner says how far along it is. What arrives is not an edit: no autosave, no undo.
    /// </summary>
    public async Task StreamFromFileAsync(CancellationToken cancellationToken = default)
    {
        var path = LinkedFilePath;
        if (path == null || IsStreaming || _disposed)
        {
            return;
        }

        IsStreaming = true;
        _loading = true;
        var name = Path.GetFileName(path);
        StreamingText = $"Loading {name}\u2026";

        try
        {
            await using FileStream stream = new(
                path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, AppConstants.FILE_STREAM_BUFFER_BYTES, FileOptions.Asynchronous);
            using StreamReader reader = new(stream, ResolveEncoding(), detectEncodingFromByteOrderMarks: true, AppConstants.FILE_STREAM_BUFFER_BYTES);

            var total = Math.Max(1L, stream.Length);
            var buffer = new char[AppConstants.STREAM_CHUNK_CHARS];

            // Read the whole file into one buffer, then load it in a single pass. Loading in a single
            // pass is what lets the newline be detected correctly and keeps a `\r\n` that lands across a
            // read-chunk boundary from being split into two line breaks.
            var accumulated = new StringBuilder();
            while (!_disposed)
            {
                var read = await reader.ReadAsync(buffer.AsMemory(), cancellationToken);
                if (read <= 0)
                {
                    break;
                }

                accumulated.Append(buffer, 0, read);
                StreamingText = string.Create(
                    CultureInfo.InvariantCulture,
                    $"Loading {name}\u2026 {Math.Min(100, stream.Position * 100 / total)}% of {ByteSizeConverter.Format(total)}");

                // Let the window paint and the caret blink between chunks; a cached file reads
                // synchronously and would otherwise freeze the UI until the end.
                await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.Background, cancellationToken);
            }

            if (_disposed)
            {
                return;
            }

            _inMemory.Reset(accumulated.ToString());
            Log.Info($"NoteTab - streamed file - NoteId={Id} Chars={_inMemory.CharCount.ToString(CultureInfo.InvariantCulture)}");
        }
        finally
        {
            _loading = false;
            IsStreaming = false;
            StreamingText = string.Empty;
            _hasPendingContent = false;
            IsFileDirty = false;
            _savedContentHash = _inMemory.ComputeContentHash();
            HasBeenTyped = _inMemory.CharCount > 0;
            OnPropertyChanged(nameof(LengthText));
            _wordCountTimer.Stop();
            _wordCountTimer.Start();

            if (!_disposed)
            {
                ContentChanged?.Invoke(this, EventArgs.Empty);
            }
        }
    }

    /// <summary>
    /// The empty note takes over a file: title, link, encoding and text. A small file's text is
    /// swapped in whole; a large one is streamed. The drop zone retires either way.
    /// </summary>
    public async Task AdoptFileAsync(Note note, CancellationToken cancellationToken = default)
    {
        Title = note.Title;
        LinkedFilePath = note.LinkedFilePath;
        EncodingName = note.EncodingName;
        _lastKnownUpdatedUtc = note.UpdatedUtc;
        IsFileBacked = note.LinkedFilePath != null && note.Content.Length == 0 && IsLargeFile(note.LinkedFilePath);

        if (IsFileBacked)
        {
            await StreamFromFileAsync(cancellationToken);
        }
        else
        {
            ReplaceContent(note.Content, note.LineFunctions);
        }

        HasBeenTyped = true;
        LastSavedUtc = DateTime.UtcNow;
    }

    /// <summary>Puts text in as the note's starting point, not as an edit: no autosave, no undo, not dirty.</summary>
    public void ReplaceContent(string content) => ReplaceContent(content, null);

    /// <summary>As <see cref="ReplaceContent(string)"/>, with the line functions stored for <paramref name="content"/> (null for none).</summary>
    public void ReplaceContent(string content, string? encodedFunctions) =>
        LoadContent(content, LineFunctionCodec.Decode(encodedFunctions, LineFunctionCodec.SplitLines(content), out _));

    /// <summary>The load behind <see cref="ReplaceContent(string, string?)"/>, with functions already aligned to the lines.</summary>
    private void LoadContent(string content, IReadOnlyList<LineFunction>? functions)
    {
        _loading = true;
        try
        {
            // Fonts are not in the row: they stay on the lines whose text is unchanged.
            var formats = _inMemory.EncodeFormats();
            _inMemory.Reset(content, functions);
            if (formats != null)
            {
                _inMemory.LoadFormats(formats);
            }
        }
        finally
        {
            _loading = false;
        }

        _hasPendingContent = false;
        _pendingTouchedText = false;
        _savedLineFunctions = _inMemory.EncodeFunctions();
        IsFileDirty = false;
        _savedContentHash = _inMemory.ComputeContentHash();
        WordCount = CountWords(content);
        OnPropertyChanged(nameof(LengthText));
        ContentChanged?.Invoke(this, EventArgs.Empty);
    }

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

    /// <summary>Writes any pending buffer changes to the database immediately.</summary>
    /// <remarks>
    /// <para>
    /// Called on tab switch, tab close, before a capture, on window close and on shutdown, as well
    /// as by the debounce timer. It is safe and cheap to call when nothing is pending.
    /// </para>
    /// <para>
    /// <b>The write states the timestamp it expects the row to carry, and zero rows affected is a
    /// normal outcome.</b> It means another copy of the application wrote this note first. The
    /// service has already put this buffer in a file under <c>conflicts/</c>, so nothing the user
    /// typed is lost; the expectation is advanced to the winner's timestamp so the next save
    /// applies rather than conflicting for ever, and the user is told where their text went.
    /// </para>
    /// <para>
    /// <b>A flush also waits for a save already in flight.</b> The pending flag is cleared as a save starts, so without
    /// the wait a flush racing a tab switch or a timer tick returned while that save was still writing, and shutdown
    /// or a read right after it could see the old row.
    /// </para>
    /// </remarks>
    public async Task FlushAsync(CancellationToken cancellationToken = default)
    {
        _autosaveTimer.Stop();

        // WhenAny only waits: a failed save is reported to the caller that started it, and re-arms the pending flag.
        while (!_saveInFlight.IsCompleted)
        {
            await Task.WhenAny(_saveInFlight);
        }

        if (_disposed || !_hasPendingContent)
        {
            return;
        }

        var save = FlushContentAsync(cancellationToken);
        _saveInFlight = save;
        await save;
    }

    private async Task FlushContentAsync(CancellationToken cancellationToken)
    {
        if (IsFileBacked)
        {
            // The text belongs to the file, and it may be huge; the database never holds a copy.
            _hasPendingContent = false;
            return;
        }

        // Text and functions are read at the same instant, so the write stores a matching pair.
        var content = GetContentForSave();
        var lineFunctions = _inMemory.EncodeFunctions();
        var formats = _inMemory.EncodeFormats();
        var caretOffset = CaretOffset;
        var textChanged = _pendingTouchedText || _lastKnownUpdatedUtc == default;
        _hasPendingContent = false;
        _pendingTouchedText = false;

        // If the buffer has been reverted to exactly what the linked file holds, there is nothing to
        // save to that file: drop the dirty mark so no "save your changes?" prompt fires (report #2).
        var contentHash = _inMemory.ComputeContentHash();
        if (LinkedFilePath != null && contentHash == _savedContentHash)
        {
            IsFileDirty = false;
        }

        try
        {
            if (_formatsLoaded && !string.Equals(formats, _savedFormats, StringComparison.Ordinal))
            {
                await NoteFormatStore.SaveAsync(Id, formats, cancellationToken);
                _savedFormats = formats;
            }

            if (!textChanged)
            {
                await SaveLineFunctionsOnlyAsync(content, lineFunctions, cancellationToken);
                return;
            }

            var result = await _notes.SaveContentAsync(Id, content, caretOffset, _lastKnownUpdatedUtc, lineFunctions, cancellationToken);
            _lastKnownUpdatedUtc = result.UpdatedUtc;

            // The store derived (or kept) the title in the same write; showing it is all that is left. A note bound to a
            // file while this save was in flight keeps the file's name.
            if (result.Title != null && LinkedFilePath == null && !_disposed)
            {
                Title = result.Title;
            }

            if (result.Applied)
            {
                _savedLineFunctions = lineFunctions;
                LastSavedUtc = DateTime.UtcNow;
                return;
            }

            // The row now holds the winner's text; this buffer's next save writes text again, over theirs.
            _pendingTouchedText = true;
            ReportBlockedAutosave(result);
        }
        catch (DataStoreException exception)
        {
            // The store is momentarily unavailable — a lock from a second instance, most likely.
            // The content is still in the buffer, so the honest thing is to keep the flag and let
            // the next tick carry it, rather than claim a save that did not happen.
            _hasPendingContent = true;
            _pendingTouchedText |= textChanged;
            Log.Warn($"NoteTab - Autosave deferred. NoteId={Id} Failure={exception.Failure} Reason={exception.Message}");

            if (!_disposed)
            {
                _autosaveTimer.Start();
            }
        }
    }

    /// <summary>
    /// Saves a change to functions alone, conditional on the row still holding this text at the known timestamp. Losing
    /// that race is not a text conflict: no conflict file is written; the row is reloaded and this tab's own function
    /// changes are applied on top of it.
    /// </summary>
    private async Task SaveLineFunctionsOnlyAsync(string content, string? lineFunctions, CancellationToken cancellationToken)
    {
        var baseFunctions = _savedLineFunctions;
        var stamp = await _notes.TrySaveLineFunctionsAsync(Id, content, lineFunctions, _lastKnownUpdatedUtc, cancellationToken);
        if (stamp is { } updated)
        {
            _lastKnownUpdatedUtc = updated;
            _savedLineFunctions = lineFunctions;
            LastSavedUtc = DateTime.UtcNow;
            return;
        }

        await MergeAfterLostFunctionSaveAsync(baseFunctions, cancellationToken);
    }

    /// <summary>
    /// After another writer changed the row under a function-only save: takes the row (its text, and its functions
    /// rebuilt as on a reload), re-applies the lines whose function this tab changed since <paramref name="baseFunctions"/>,
    /// and leaves the result pending when it differs from the row.
    /// </summary>
    private async Task MergeAfterLostFunctionSaveAsync(string? baseFunctions, CancellationToken cancellationToken)
    {
        var note = await _noteRows.GetAsync(Id, cancellationToken);
        if (_disposed)
        {
            return;
        }

        if (note == null)
        {
            ReportBlockedAutosave(new SaveContentResult(false, _lastKnownUpdatedUtc, null, NoteWasDeleted: true));
            return;
        }

        if (_pendingTouchedText)
        {
            // Text was typed while the save was in flight: the text save takes over, with the usual conflict handling.
            return;
        }

        // Until now only functions changed, so the base still lines up with the buffer by index.
        var lines = _inMemory.Lines;
        var functions = _inMemory.Functions;
        var bases = LineFunctionCodec.Decode(baseFunctions, lines, out _);
        var changed = new bool[lines.Count];
        var anyChanged = false;
        for (var i = 0; i < changed.Length; i++)
        {
            changed[i] = functions[i] != (bases == null ? LineFunction.None : bases[i]);
            anyChanged |= changed[i];
        }

        var newLines = LineFunctionCodec.SplitLines(note.Content);
        var stored = LineFunctionCodec.Decode(note.LineFunctions, newLines, out var exact);
        var merged = exact ? (LineFunction[]?)stored?.Clone() : await RebuildFunctionsAsync(note.LineFunctions, newLines, cancellationToken);
        if (_disposed || _pendingTouchedText)
        {
            return;
        }

        if (anyChanged)
        {
            merged ??= new LineFunction[newLines.Length];
            var lineMap = LineFunctionRemap.MapLines(lines, newLines, changed);
            for (var i = 0; i < changed.Length; i++)
            {
                if (changed[i] && lineMap[i] >= 0)
                {
                    merged[lineMap[i]] = functions[i];
                }
            }
        }

        var pending = _hasPendingContent;
        ApplyRow(note, merged);
        _savedLineFunctions = stored == null ? null : LineFunctionCodec.Encode(newLines, stored);
        Log.Info($"NoteTab - line functions merged after another writer changed the note - NoteId={Id}");

        if (pending || !exact || !SameFunctions(merged, stored))
        {
            _hasPendingContent = true;
            _autosaveTimer.Stop();
            _autosaveTimer.Start();
        }
    }

    public async Task ApplyLanguageAsync(string languageId, CancellationToken cancellationToken = default)
    {
        if (string.Equals(LanguageId, languageId, StringComparison.Ordinal))
        {
            return;
        }

        LanguageId = languageId;
        await _notes.SetLanguageAsync(Id, languageId, cancellationToken);
        await AdoptStoredTimestampAsync(cancellationToken);
    }

    public async Task ApplyWordWrapAsync(bool wordWrap, CancellationToken cancellationToken = default)
    {
        if (WordWrap == wordWrap)
        {
            return;
        }

        WordWrap = wordWrap;
        await _notes.SetWordWrapAsync(Id, wordWrap, cancellationToken);
        await AdoptStoredTimestampAsync(cancellationToken);
    }

    public async Task ApplySpellCheckAsync(bool enabled, CancellationToken cancellationToken = default)
    {
        if (SpellCheck == enabled)
        {
            return;
        }

        SpellCheck = enabled;
        await _notes.SetSpellCheckAsync(Id, enabled, cancellationToken);
        await AdoptStoredTimestampAsync(cancellationToken);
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

    /// <summary>Records that the buffer, the linked file and the stored row now agree.</summary>
    /// <remarks>
    /// <para>
    /// <b>The title is set here because <c>SaveToFileAsync</c> renames the note.</b> It writes
    /// <c>Path.GetFileName(path)</c> into the row, and a tab that did not follow kept reading
    /// "Untitled" while the database — and therefore the next launch — said <c>bug-123.txt</c>. The
    /// title never changed again, so nothing ever refreshed the header.
    /// </para>
    /// <para>
    /// It is asynchronous because that same write advances <c>updated_utc</c>, and an autosave that
    /// went on expecting the old value would report the user's own Save As as a conflict with
    /// another copy of the application.
    /// </para>
    /// </remarks>
    /// <summary>
    /// After a final flush the database refused (locked longer than its timeout), writes the buffer to
    /// <c>conflicts/</c> so closing the application loses nothing. Returns the path, or null when there was
    /// nothing pending or the copy failed too.
    /// </summary>
    public async Task<string?> SaveUnsavedCopyIfPendingAsync(CancellationToken cancellationToken = default)
    {
        if (!_hasPendingContent || _disposed)
        {
            return null;
        }

        return await _notes.SaveUnsavedCopyAsync(Id, GetContentForSave(), cancellationToken);
    }

    /// <summary>A signature of the buffer as it is now; taken with the snapshot that is written to a file.</summary>
    public ulong ComputeContentHash() => _inMemory.ComputeContentHash();

    /// <param name="writtenContentHash">
    /// The signature of the text actually written, taken before the write began: anything typed while
    /// a slow save ran is not in the file, so it must still read as unsaved.
    /// </param>
    public async Task MarkFileSavedAsync(
        string path, Encoding encoding, ulong writtenContentHash, CancellationToken cancellationToken = default)
    {
        LinkedFilePath = path;
        EncodingName = encoding.WebName;
        Title = Path.GetFileName(path);
        _savedContentHash = writtenContentHash;
        IsFileDirty = _inMemory.ComputeContentHash() != writtenContentHash;
        LastSavedUtc = DateTime.UtcNow;

        await AdoptStoredTimestampAsync(cancellationToken);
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

    /// <summary>Says what happened when an autosave wrote nothing, and where the text went.</summary>
    private void ReportBlockedAutosave(SaveContentResult result)
    {
        if (result.NoteWasDeleted)
        {
            // Nothing to conflict with and nothing to retry against. The buffer is still on screen,
            // so the user can copy it out; silently dropping the save would leave them believing it
            // was written.
            Log.Warn($"NoteTab - Autosave found the note deleted. NoteId={Id}");
            AutosaveBlocked?.Invoke(
                this,
                $"\"{Title}\" was deleted by another copy of {AppConstants.APP_NAME}. Nothing further is being saved for this tab.");
            return;
        }

        if (result.ConflictFilePath == null)
        {
            Log.Warn($"NoteTab - Autosave lost the row to another writer and no conflict file was written. NoteId={Id}");
            AutosaveBlocked?.Invoke(
                this,
                $"\"{Title}\" was changed by another copy of {AppConstants.APP_NAME}, and the conflicts folder could not be written. "
                + "This tab still holds your version; your next edit saves it over theirs.");
            return;
        }

        var folder = Path.GetDirectoryName(result.ConflictFilePath) ?? result.ConflictFilePath;
        Log.Warn($"NoteTab - Autosave lost the row to another writer. NoteId={Id} ConflictFile={result.ConflictFilePath}");

        AutosaveBlocked?.Invoke(
            this,
            $"\"{Title}\" was changed by another copy of {AppConstants.APP_NAME}. Your version and theirs were both saved to {folder}.");
    }

    /// <summary>Re-reads the stored timestamp after a write this tab made by another route.</summary>
    /// <remarks>
    /// Renaming, switching language, toggling word wrap and saving to a file all advance
    /// <c>updated_utc</c> without going through <see cref="FlushAsync"/>. Without this the tab's
    /// expectation is stale the moment the user does any of them, and the very next autosave
    /// reports their own action as somebody else's edit.
    /// </remarks>
    private async Task AdoptStoredTimestampAsync(CancellationToken cancellationToken)
    {
        var storedUpdatedUtc = await _noteRows.GetUpdatedUtcAsync(Id, cancellationToken);
        if (storedUpdatedUtc.HasValue)
        {
            _lastKnownUpdatedUtc = storedUpdatedUtc.Value;
        }
    }

    /// <summary>
    /// Reloads this note's text and title from the database when another writer — another process, such as a
    /// second copy of the app — has advanced it since this tab last saw it. Does nothing when the tab has
    /// unsaved local edits: those stay in the buffer and are protected by the autosave conflict path
    /// (which writes a conflict file) rather than being overwritten here.
    /// </summary>
    /// <remarks>
    /// <para>
    /// File-backed and huge notes keep their text on disk, never in the row, so there is nothing to
    /// reload for them. The <c>updated_utc</c> gate makes this cheap to call after every database
    /// change: an unchanged row, including one this tab itself just autosaved, returns immediately.
    /// </para>
    /// <para>
    /// Line functions reload with the text, and alone when only they changed (another copy of the app set one). A
    /// stored value that no longer matches the stored text (a writer that knows nothing about functions changed it) is
    /// rebuilt: the stored entries that still find their line are kept, and lines they leave without a function take
    /// this buffer's, carried over by diff. The result is written back at once, functions only and conditional on the
    /// row still holding that text; if another writer got there first the row is read again, with no conflict file.
    /// </para>
    /// </remarks>
    public Task ReloadFromDatabaseIfChangedAsync(CancellationToken cancellationToken = default) =>
        ReloadCoreAsync(retryRepair: true, cancellationToken);

    /// <param name="retryRepair">Whether a rebuilt value that lost its write may reload once more.</param>
    private async Task ReloadCoreAsync(bool retryRepair, CancellationToken cancellationToken)
    {
        if (IsHugeFile || IsFileBacked || _hasPendingContent)
        {
            return;
        }

        // What this tab knew when it decided to look. A flush that lands during the reads below (a conflict, say)
        // changes it and leaves the tab clean; the row read before that flush must not replace the buffer it kept.
        var knownUpdatedUtc = _lastKnownUpdatedUtc;
        var storedUpdatedUtc = await _noteRows.GetUpdatedUtcAsync(Id, cancellationToken);
        // Any difference, not only a later one: the timestamp is a version, and a writer whose clock stepped back
        // stamps an earlier value that must still be shown.
        if (storedUpdatedUtc is not { } updated || updated == knownUpdatedUtc)
        {
            return;   // nothing newer than what this tab already shows
        }

        var note = await _noteRows.GetAsync(Id, cancellationToken);

        // Re-check the dirty flag: the user may have started typing during the await, in which case
        // their edits win and the conflict path takes over on the next autosave.
        if (note == null || _hasPendingContent || _disposed || _lastKnownUpdatedUtc != knownUpdatedUtc)
        {
            return;
        }

        var newLines = LineFunctionCodec.SplitLines(note.Content);
        var decoded = LineFunctionCodec.Decode(note.LineFunctions, newLines, out var exact);
        var functions = decoded;
        if (!exact)
        {
            functions = await RebuildFunctionsAsync(note.LineFunctions, newLines, cancellationToken);
            if (_hasPendingContent || _disposed || _lastKnownUpdatedUtc != knownUpdatedUtc)
            {
                return;
            }
        }

        ApplyRow(note, functions);

        // What the row holds, read against its own text: the base this tab's later function changes are told apart from.
        _savedLineFunctions = decoded == null ? null : LineFunctionCodec.Encode(newLines, decoded);

        if (!exact)
        {
            await RepairStoredFunctionsAsync(note, retryRepair, cancellationToken);
        }
    }

    /// <summary>
    /// The functions for a row whose stored value no longer matches its text: the stored entries that still found their
    /// line, and on lines left without one, this buffer's functions carried over by diff
    /// (<see cref="LineFunctionRemap.MergeRebuilt"/>). The diff runs off the UI thread for a large note. Null when no line
    /// has a function.
    /// </summary>
    private async Task<LineFunction[]?> RebuildFunctionsAsync(string? storedEncoded, string[] newLines, CancellationToken cancellationToken)
    {
        var stored = LineFunctionCodec.Decode(storedEncoded, newLines, out _, out var relocated);
        string[] oldLines = [.. _inMemory.Lines];
        LineFunction[] oldFunctions = [.. _inMemory.Functions];
        var mapped = oldLines.Length + newLines.Length > BACKGROUND_REMAP_LINES
            ? await Task.Run(() => LineFunctionRemap.Map(oldLines, oldFunctions, newLines), cancellationToken)
            : LineFunctionRemap.Map(oldLines, oldFunctions, newLines);

        return LineFunctionRemap.MergeRebuilt(stored, relocated, mapped, newLines);
    }

    /// <summary>
    /// Writes the rebuilt functions now in the buffer back to the row, functions only and only while the row still holds
    /// <paramref name="note"/>'s text and timestamp. Waits for a save in flight, and leaves the work to a pending edit's
    /// own save. A lost race reloads once more (when <paramref name="retry"/>), never writing a conflict file.
    /// </summary>
    private async Task RepairStoredFunctionsAsync(Note note, bool retry, CancellationToken cancellationToken)
    {
        while (!_saveInFlight.IsCompleted)
        {
            await Task.WhenAny(_saveInFlight);
        }

        if (_hasPendingContent || _disposed || _lastKnownUpdatedUtc != note.UpdatedUtc)
        {
            return;
        }

        var encoded = _inMemory.EncodeFunctions();
        Log.Info($"NoteTab - line functions rebuilt after an outside write - NoteId={Id}");
        var repair = _notes.TrySaveLineFunctionsAsync(Id, note.Content, encoded, note.UpdatedUtc, cancellationToken);
        _saveInFlight = repair;
        var stamp = await repair;

        if (stamp is { } updated)
        {
            if (_lastKnownUpdatedUtc == note.UpdatedUtc)
            {
                _lastKnownUpdatedUtc = updated;
                _savedLineFunctions = encoded;
            }

            return;
        }

        if (retry && !_disposed)
        {
            await ReloadCoreAsync(retryRepair: false, cancellationToken);
        }
    }

    /// <summary>
    /// Shows the row: its text and <paramref name="functions"/> (reloaded only when either differs, since that clears
    /// undo), its title and its timestamp.
    /// </summary>
    private void ApplyRow(Note note, IReadOnlyList<LineFunction>? functions)
    {
        // Only a body or functions that actually changed are reloaded: Reset clears undo, and a rename or language
        // change by another writer moves updated_utc without touching either.
        if (!string.Equals(_inMemory.GetFullText(), note.Content, StringComparison.Ordinal) || !_inMemory.HasSameFunctions(functions))
        {
            // A linked tab's baseline is its file, not the row: a text that came from the store has not been
            // written to the file, so the "unsaved vs file" marker must survive the reload.
            var fileContentHash = _savedContentHash;
            LoadContent(note.Content, functions);
            if (LinkedFilePath != null)
            {
                _savedContentHash = fileContentHash;
                IsFileDirty = _inMemory.ComputeContentHash() != fileContentHash;
            }

            CaretOffset = Math.Clamp(CaretOffset, 0, (int)_inMemory.CharCount);
            HasBeenTyped = _inMemory.CharCount > 0;
        }

        // Another writer may have renamed the note; the header follows the row.
        Title = note.Title;
        _lastKnownUpdatedUtc = note.UpdatedUtc;
    }

    private static bool SameFunctions(IReadOnlyList<LineFunction>? left, IReadOnlyList<LineFunction>? right)
    {
        if (left == null || right == null)
        {
            return left == right;
        }

        return left.SequenceEqual(right);
    }

    /// <summary>The debounce interval for the current document size.</summary>
    /// <remarks>
    /// <see cref="InMemoryDocument.CharCount"/> is O(1), so asking this on every keystroke costs nothing.
    /// </remarks>
    private TimeSpan ResolveAutosaveInterval()
    {
        var milliseconds = Math.Clamp(
            AppConstants.AUTOSAVE_DEBOUNCE_MS + (_inMemory.CharCount / AUTOSAVE_DEBOUNCE_CHARS_PER_MS),
            AppConstants.AUTOSAVE_DEBOUNCE_MS,
            MAX_AUTOSAVE_DEBOUNCE_MS);

        return TimeSpan.FromMilliseconds(milliseconds);
    }

    private void OnDocumentChanged(object? sender, EventArgs e)
    {
        if (_loading)
        {
            return;
        }

        if (!HasBeenTyped && _inMemory.CharCount > 0)
        {
            HasBeenTyped = true;
        }

        _hasPendingContent = true;

        // A function-only change is saved like typing, but the linked file holds text only, so it is not dirtied,
        // and the word count has nothing new to count.
        var touchedText = _inMemory.LastChangeTouchedText;
        _pendingTouchedText |= touchedText;
        if (LinkedFilePath != null && touchedText)
        {
            IsFileDirty = true;
        }

        _autosaveTimer.Stop();
        _autosaveTimer.Interval = ResolveAutosaveInterval();
        _autosaveTimer.Start();

        if (touchedText)
        {
            _wordCountTimer.Stop();
            _wordCountTimer.Start();
            OnPropertyChanged(nameof(LengthText));
        }

        ContentChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// The debounce tick. <c>async void</c> because a timer handler has no caller to await it;
    /// the body is therefore a single guarded call, which is the one shape the conventions allow.
    /// </summary>
    private async void OnAutosaveTickAsync(object? sender, EventArgs e)
    {
        try
        {
            await FlushAsync();
        }
        catch (Exception exception)
        {
            // Nothing above this can catch it — an unhandled exception on a timer tick takes the
            // process down. The buffer is untouched, so the cost of absorbing it here is that this
            // one save is lost and the next keystroke schedules another.
            Log.Error($"NoteTab - Autosave tick failed. NoteId={Id}", exception);
        }
    }
}
