using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using NotPad.Core;
using NotPad.Core.LargeFiles;
using NotPad.Core.Services;
using NotPad.Converters;
using TextMateSharp.Registry;

namespace NotPad.ViewModels;

/// <summary>
/// A window onto a huge file: indexes it once, then serves and edits its lines a line at a time,
/// searching and saving straight against the file so a file of any size stays out of memory.
/// </summary>
internal sealed partial class LargeFileViewModel(string path, ILogSink log, LanguageCatalog? languages = null) : ObservableObject, IDisposable, IEditorSearch
{
    private const string BUSY_MESSAGE = "The file is busy with another save or replace; try again when it finishes.";

    /// <summary>A one-line size summary for the shell status bar: line count and byte size.</summary>
    public string SizeSummary => string.Create(
        CultureInfo.InvariantCulture,
        $"{(_document?.LineCount ?? _model?.LineCount ?? 0):N0} lines · {ByteSizeConverter.Format(_sizeBytes)}");

    // --- IEditorSearch: the disk-backed search behind the one find bar ---

    bool IEditorSearch.IsDiskBacked => true;

    bool IEditorSearch.HasUnsavedEdits => !(_document?.IsUnchangedFromOriginal ?? true);

    bool IEditorSearch.SupportsRangeReplace => false;   // no byte-range-limited disk rewrite yet

    bool IEditorSearch.SupportsPatterns => false;   // searched as a byte stream: plain text only (the bar disables the boxes)

    async ValueTask<SearchHit?> IEditorSearch.FindAsync(
        string query, long fromLine, int fromColumn, bool forward, FindOptions options, SearchScope scope, CancellationToken cancellationToken)
    {
        RejectPatterns(options);
        var matchCase = options.MatchCase;
        if (_search == null || _document == null || string.IsNullOrEmpty(query) || query.Contains('\n') || !_document.IsUnchangedFromOriginal)
        {
            return null;
        }

        return scope.WholeDocument
            ? (forward
                ? await _search.FindNextAsync(query, fromLine, fromColumn, matchCase, wrap: true, cancellationToken)
                : await _search.FindPreviousAsync(query, fromLine, fromColumn, matchCase, wrap: true, cancellationToken))
            : (forward
                ? await _search.FindNextInRangeAsync(query, fromLine, fromColumn, scope.StartLine, scope.EndLine, matchCase, cancellationToken)
                : await _search.FindPreviousInRangeAsync(query, fromLine, fromColumn, scope.StartLine, scope.EndLine, matchCase, cancellationToken));
    }

    async ValueTask<long> IEditorSearch.CountAsync(string query, FindOptions options, SearchScope scope, CancellationToken cancellationToken)
    {
        RejectPatterns(options);
        var matchCase = options.MatchCase;
        if (_search == null || string.IsNullOrEmpty(query) || query.Contains('\n'))
        {
            return 0;
        }

        return scope.WholeDocument
            ? await _search.CountMatchesAsync(query, matchCase, cancellationToken)
            : await _search.CountInRangeLinesAsync(query, scope.StartLine, scope.EndLine, matchCase, cancellationToken);
    }

    async ValueTask<int> IEditorSearch.ReplaceAllAsync(
        string query, string replacement, FindOptions options, SearchScope scope, CancellationToken cancellationToken)
    {
        RejectPatterns(options);
        var matchCase = options.MatchCase;
        if (!scope.WholeDocument)
        {
            return -1;   // range replace on a huge file isn't supported; the bar shows a hint
        }

        if (_model == null || _document == null || !_document.IsUnchangedFromOriginal
            || string.IsNullOrEmpty(query) || query.Contains('\n') || replacement.Contains('\n'))
        {
            return 0;
        }

        // Busy like the command path, so a save (or a close) cannot run against the file while it is rewritten.
        if (IsBusy)
        {
            throw new IOException(BUSY_MESSAGE);
        }

        try
        {
            IsBusy = true;
            return (int)await ReplaceAllCoreAsync(query, replacement, matchCase, cancellationToken);
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>Defensive: the find bar never asks a huge file for regex or whole word, because the disk search cannot do them.</summary>
    private static void RejectPatterns(FindOptions options)
    {
        if (options.IsPattern)
        {
            throw new NotSupportedException("Regex and whole word are not available for very large files.");
        }
    }

    /// <summary>The TextMate registry for syntax highlighting, or null when no language catalogue was supplied.</summary>
    public IRegistryOptions? SyntaxRegistry => languages?.Registry;

    /// <summary>The TextMate scope for this file's language, resolved from its extension, or null.</summary>
    public string? ScopeName => languages == null ? null : languages.GetScopeName(languages.ResolveByPath(path));

    private readonly CancellationTokenSource _shutdown = new();
    private LargeFileModel? _model;
    private HugeTextDocument? _document;
    private HugeFileSearch? _search;
    private long _sizeBytes;
    private long _activeLine;
    private string? _countedQuery;
    private bool _countedCase;
    private bool _disposed;

    /// <summary>Raised when a search match or a structural edit should scroll the list to a line.</summary>
    public event Action<long, int>? ScrollToLineRequested;

    /// <summary>Raised when the document instance changes (opened, or replaced after Replace All).</summary>
    public event Action<IEditorDocument?>? DocumentChanged;

    /// <summary>Raised when the current document's content changed under it (after an in-place save).</summary>
    public event Action? ViewInvalidated;

    /// <summary>The editable document, once indexing has finished.</summary>
    public IEditorDocument? Document => _document;

    /// <summary>
    /// Called by the editor after any edit — including an undo. It reflects the document's own modified
    /// state rather than latching true, so undoing every change back to the saved file clears the dirty
    /// flag and no save is needed.
    /// </summary>
    public void MarkModified()
    {
        // Content-aware: reverting the edits — by undo OR by manually deleting them — clears the flag,
        // because the buffer is byte-identical to the file again (checked over the changed lines only).
        IsModified = !(_document?.IsUnchangedFromOriginal ?? true);
        UpdateStatus();
    }

    /// <summary>Shows a one-off message in the status line (e.g. why a whole-file verb is unavailable).</summary>
    public void SetStatus(string message) => StatusText = message;

    public string Path => path;

    public string Title => string.Create(CultureInfo.InvariantCulture, $"{System.IO.Path.GetFileName(path)} - {AppConstants.APP_NAME}");

    public string FileName => System.IO.Path.GetFileName(path);

    [ObservableProperty]
    public partial bool IsIndexing { get; set; } = true;

    [ObservableProperty]
    public partial string StatusText { get; set; } = "Opening...";

    [ObservableProperty]
    public partial string? FailureText { get; set; }

    [ObservableProperty]
    public partial bool IsSearchOpen { get; set; }

    [ObservableProperty]
    public partial string SearchQuery { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string ReplaceQuery { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool MatchCase { get; set; }

    /// <summary>The match count for the current query, shown beside the find box.</summary>
    [ObservableProperty]
    public partial string SearchInfo { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool IsModified { get; set; }

    [ObservableProperty]
    public partial bool IsBusy { get; set; }

    public bool HasFailure => FailureText != null;

    partial void OnFailureTextChanged(string? value) => OnPropertyChanged(nameof(HasFailure));

    /// <summary>Reads the whole file once to count its lines and build the offset index, then shows it.</summary>
    public async Task InitializeAsync()
    {
        try
        {
            try
            {
                _sizeBytes = new FileInfo(path).Length;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
            {
                FailureText = $"This file could not be read. {exception.Message}";
                IsIndexing = false;
                return;
            }

            // Finish any save of this file that a crash left half-applied, before reading it.
            if (SaveJournal.Exists(path))
            {
                StatusText = "Recovering an interrupted save...";
                await Task.Run(() => HugeTextDocument.RecoverAsync(path, _shutdown.Token), _shutdown.Token);
                _sizeBytes = new FileInfo(path).Length;
            }

            var sizeText = ByteSizeConverter.Format(_sizeBytes);
            _model = LargeFileModel.Open(path);

            var progress = new Progress<long>(lines =>
                StatusText = string.Create(CultureInfo.InvariantCulture, $"Indexing {sizeText}... {lines:N0} lines"));

            // The scan is bytes-and-CPU; keeping it off the UI thread lets the window paint and the
            // progress text tick while a very large file is measured.
            await Task.Run(() => _model.BuildIndexAsync(progress, _shutdown.Token), _shutdown.Token);

            if (_disposed)
            {
                return;
            }

            _document = new HugeTextDocument(_model);
            _search = new HugeFileSearch(_model);
            IsIndexing = false;
            UpdateStatus();
            DocumentChanged?.Invoke(_document);
            log.Info($"LargeFile - opened - Path={path} Lines={_model.LineCount} Bytes={_sizeBytes}");
        }
        catch (OperationCanceledException)
        {
            // The tab was closed during the scan; nothing to show and nothing to report.
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or OutOfMemoryException)
        {
            log.Error($"LargeFile - index failed - Path={path}", exception);
            FailureText = $"This file could not be indexed. {exception.Message}";
            IsIndexing = false;
        }
    }

    /// <summary>Reads the current text of a line, from memory if edited or from disk if not.</summary>
    public string ReadLine(long index) => _document?.GetLine(index) ?? string.Empty;

    /// <summary>Records which line the caret is on, so a search starts from where the user is looking.</summary>
    public void SetActiveLine(long index) => _activeLine = index;

    /// <summary>Writes an edited line back into the document. Called when a row loses focus.</summary>
    public void CommitLineEdit(long index, string text)
    {
        if (_document == null || index < 0 || index >= _document.LineCount)
        {
            return;
        }

        if (string.Equals(_document.GetLine(index), text, StringComparison.Ordinal))
        {
            return;   // unchanged: do not mark the file dirty for a focus change
        }

        _document.ReplaceLine(index, text);
        IsModified = true;
        UpdateStatus();
    }

    /// <summary>Splits the line at a caret column into two lines and moves the caret to the new one.</summary>
    public void SplitLine(long index, int column)
    {
        if (_document == null)
        {
            return;
        }

        _document.SplitLine(index, column);
        AfterStructuralEdit(index + 1, 0);
    }

    /// <summary>Joins a line with the one before it, putting the caret where they meet.</summary>
    public void JoinWithPrevious(long index)
    {
        if (_document == null || index <= 0)
        {
            return;
        }

        var joinColumn = _document.GetLine(index - 1).Length;
        _document.JoinWithNext(index - 1);
        AfterStructuralEdit(index - 1, joinColumn);
    }

    /// <summary>Inserts an empty line after the given line and puts the caret on it.</summary>
    public void InsertLineBelow(long index)
    {
        if (_document == null)
        {
            return;
        }

        _document.InsertLine(index + 1, string.Empty);
        AfterStructuralEdit(index + 1, 0);
    }

    /// <summary>Deletes a whole line.</summary>
    public void DeleteLine(long index)
    {
        if (_document == null || _document.LineCount == 0)
        {
            return;
        }

        _document.DeleteLines(index, 1);
        AfterStructuralEdit(Math.Min(index, _document.LineCount - 1), 0);
    }

    private void AfterStructuralEdit(long caretLine, int caretColumn)
    {
        IsModified = true;
        UpdateStatus();
        ScrollToLineRequested?.Invoke(caretLine, caretColumn);
    }

    [RelayCommand]
    private void ToggleSearch() => IsSearchOpen = !IsSearchOpen;

    [RelayCommand]
    private async Task FindNextAsync()
    {
        var hit = await RunSearchAsync(forward: true);
        JumpTo(hit);
    }

    [RelayCommand]
    private async Task FindPreviousAsync()
    {
        var hit = await RunSearchAsync(forward: false);
        JumpTo(hit);
    }

    private async Task<SearchHit?> RunSearchAsync(bool forward)
    {
        if (_search == null || _document == null || string.IsNullOrEmpty(SearchQuery) || IsBusy)
        {
            return null;
        }

        if (SearchQuery.Contains('\n'))
        {
            StatusText = "Search text must be a single line.";
            return null;
        }

        if (!_document.IsUnchangedFromOriginal)
        {
            StatusText = "Save your edits (Ctrl+S) before searching.";
            return null;
        }

        try
        {
            IsBusy = true;
            StatusText = "Searching...";
            var line = _activeLine;
            var hit = forward
                ? await _search.FindNextAsync(SearchQuery, line, 0, MatchCase, wrap: true, _shutdown.Token)
                : await _search.FindPreviousAsync(SearchQuery, line, 0, MatchCase, wrap: true, _shutdown.Token);

            if (hit == null)
            {
                StatusText = $"'{SearchQuery}' not found";
                SearchInfo = "no matches";
                return null;
            }

            StatusText = string.Create(CultureInfo.InvariantCulture, $"Match on line {hit.Value.Line + 1:N0}");

            // Count every occurrence once per query, in the background, so a big file's count does not
            // hold up the jump to the match. The count scan is parallel and byte-level.
            if (!string.Equals(SearchQuery, _countedQuery, StringComparison.Ordinal) || MatchCase != _countedCase)
            {
                _countedQuery = SearchQuery;
                _countedCase = MatchCase;
                SearchInfo = "counting...";
                var query = SearchQuery;
                var matchCase = MatchCase;
                _ = CountInBackgroundAsync(query, matchCase);
            }

            return hit;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task CountInBackgroundAsync(string query, bool matchCase)
    {
        if (_search == null)
        {
            return;
        }

        try
        {
            var count = await Task.Run(() => _search.CountMatchesAsync(query, matchCase, _shutdown.Token), _shutdown.Token);
            if (string.Equals(query, _countedQuery, StringComparison.Ordinal) && matchCase == _countedCase)
            {
                SearchInfo = string.Create(CultureInfo.InvariantCulture, $"{count:N0} match{(count == 1 ? string.Empty : "es")}");
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            SearchInfo = string.Empty;
        }
    }

    private void JumpTo(SearchHit? hit)
    {
        if (hit == null)
        {
            return;
        }

        _activeLine = hit.Value.Line;
        ScrollToLineRequested?.Invoke(hit.Value.Line, hit.Value.Column);
    }

    [RelayCommand]
    private async Task ReplaceAllAsync()
    {
        if (_model == null || _document == null || string.IsNullOrEmpty(SearchQuery) || IsBusy)
        {
            return;
        }

        if (SearchQuery.Contains('\n') || ReplaceQuery.Contains('\n'))
        {
            StatusText = "Replace works on single-line text.";
            return;
        }

        if (!_document.IsUnchangedFromOriginal)
        {
            StatusText = "Save your edits (Ctrl+S) before Replace All.";
            return;
        }

        try
        {
            IsBusy = true;
            StatusText = "Replacing...";
            var count = await ReplaceAllCoreAsync(SearchQuery, ReplaceQuery, MatchCase, _shutdown.Token);
            UpdateStatus();
            StatusText = string.Create(CultureInfo.InvariantCulture, $"Replaced {count:N0} occurrence{(count == 1 ? string.Empty : "s")}");
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            log.Error($"LargeFile - replace failed - Path={path}", exception);
            StatusText = $"Replace failed. {exception.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>
    /// The disk replace-all shared by the command and <see cref="IEditorSearch"/>: rewrites the file,
    /// and when anything changed rebuilds the index and the document over the new content.
    /// </summary>
    private async Task<long> ReplaceAllCoreAsync(string query, string replacement, bool matchCase, CancellationToken cancellationToken)
    {
        if (_model == null)
        {
            return 0;
        }

        var replacer = new HugeFileReplace(_model);
        var count = await Task.Run(() => replacer.ReplaceAllAsync(query, replacement, matchCase, cancellationToken), cancellationToken);

        if (count > 0)
        {
            // The file changed on disk; rebuild the index and the view over the new content.
            await Task.Run(() => _model.BuildIndexAsync(null, cancellationToken), cancellationToken);
            _document = new HugeTextDocument(_model);
            _sizeBytes = new FileInfo(path).Length;
            DocumentChanged?.Invoke(_document);
        }

        IsModified = false;
        return count;
    }

    /// <summary>
    /// Writes the edits back to the same file, then rebuilds the view over the saved content. False when the
    /// edits are still unsaved: another save or replace was running, or the write failed.
    /// </summary>
    public async Task<bool> SaveAsync()
    {
        if (_document == null || _document.IsUnchangedFromOriginal)
        {
            return true;   // nothing to write when the buffer already matches the file
        }

        if (IsBusy)
        {
            return false;
        }

        try
        {
            IsBusy = true;
            StatusText = "Saving...";
            var progress = new Progress<double>(fraction =>
                StatusText = fraction >= 1.0
                    ? "Saving..."
                    : string.Create(CultureInfo.InvariantCulture, $"Saving... {fraction:P0}"));
            await Task.Run(() => _document.SaveInPlaceAsync(progress, _shutdown.Token), _shutdown.Token);
            _sizeBytes = new FileInfo(path).Length;
            IsModified = false;
                ViewInvalidated?.Invoke();
            UpdateStatus();
            StatusText = "Saved";
            log.Info($"LargeFile - saved - Path={path} Bytes={_sizeBytes}");
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            log.Error($"LargeFile - save failed - Path={path}", exception);
            StatusText = $"Save failed. {exception.Message}";
            return false;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void UpdateStatus()
    {
        if (_model == null)
        {
            return;
        }

        var count = _document?.LineCount ?? _model.LineCount;
        var sizeText = ByteSizeConverter.Format(_sizeBytes);
        var state = IsModified ? "edited — Ctrl+S to save" : "editable";
        StatusText = string.Create(CultureInfo.InvariantCulture, $"{count:N0} lines · {sizeText} · {state}");
    }

    partial void OnIsModifiedChanged(bool value) => UpdateStatus();

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _shutdown.Cancel();
        _model?.Dispose();
        _model = null;
        _document = null;
        _search = null;
        _shutdown.Dispose();
    }
}
