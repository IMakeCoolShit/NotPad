using System.Globalization;
using System.Text.RegularExpressions;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using NotPad.Core.LargeFiles;

namespace NotPad.Views;

public partial class NoteEditorView
{
    private const string WHOLE_WORD_TIP = "Match whole words only";
    private const string REGEX_TIP = "Regular expression; $1 in Replace inserts group 1";
    private const string PATTERNS_OFF_TIP = "Regex and whole word are off for very large files: they are searched as a byte stream.";
    private const string TOO_SLOW_MESSAGE = "Pattern too slow: stopped.";
    private const string INVALID_PATTERN_PREFIX = "Invalid pattern: ";
    private const string REPLACE_FAILED_PREFIX = "Replace failed: ";
    private const string FIND_ERROR_CLASS = "findError";

    private CancellationTokenSource? _searchCts;

    /// <summary>The search a Replace All is rewriting, so a find or count cannot run against it meanwhile.</summary>
    private IEditorSearch? _replacingSearch;

    private void OpenFindBar(bool replace)
    {
        if (_tab == null || !_documentReady)
        {
            return;
        }

        FindBar.IsVisible = true;
        ReplaceBox.IsVisible = replace;
        ReplaceButton.IsVisible = replace;
        ReplaceAllButton.IsVisible = replace;
        ApplyPatternAvailability();

        var selected = Editor.GetSelectedText(4096);
        if (!string.IsNullOrEmpty(selected) && !selected.Contains('\n'))
        {
            FindBox.Text = selected;
        }

        Editor.SetSearchHighlight(TryGetPattern(out var pattern) ? pattern : null);   // find all: highlight matches
        _ = UpdateCountAsync();
        var focusTarget = replace ? ReplaceBox : FindBox;
        Dispatcher.UIThread.Post(() => focusTarget.Focus(), DispatcherPriority.Loaded);
    }

    private void CloseFindBar()
    {
        FindBar.IsVisible = false;
        Editor.SetSearchHighlight(null);
    }

    /// <summary>The find options from the three checkboxes.</summary>
    private FindOptions CurrentOptions() =>
        new(MatchCaseCheck.IsChecked == true, WholeWordCheck.IsChecked == true, RegexCheck.IsChecked == true);

    /// <summary>
    /// Whole word and Regex need the in-memory search; a huge file is searched as a byte stream, so its tab
    /// unticks and disables both, and says why on hover.
    /// </summary>
    private void ApplyPatternAvailability()
    {
        var supported = _tab?.Search.SupportsPatterns ?? true;
        if (!supported)
        {
            WholeWordCheck.IsChecked = false;
            RegexCheck.IsChecked = false;
        }

        WholeWordCheck.IsEnabled = supported;
        RegexCheck.IsEnabled = supported;
        ToolTip.SetTip(WholeWordCheck, supported ? WHOLE_WORD_TIP : PATTERNS_OFF_TIP);
        ToolTip.SetTip(RegexCheck, supported ? REGEX_TIP : PATTERNS_OFF_TIP);
    }

    /// <summary>
    /// Validates the query against the current options. True with a pattern to search with, or true with null
    /// for an empty query (nothing to do). False for an invalid pattern, after showing why in the bar.
    /// </summary>
    private bool TryGetPattern(out FindPattern? pattern)
    {
        if (FindPattern.TryCreate(FindBox.Text ?? string.Empty, CurrentOptions(), out pattern, out var error) || error == null)
        {
            return true;
        }

        ShowFindInfo(INVALID_PATTERN_PREFIX + error, isError: true);
        return false;
    }

    private void ShowFindInfo(string text, bool isError = false)
    {
        FindInfo.Text = text;
        FindInfo.Classes.Set(FIND_ERROR_CLASS, isError);
    }

    /// <summary>The current find/replace scope: the explicit From/To line inputs, or the whole document.</summary>
    private SearchScope CurrentScope()
    {
        var doc = _tab?.EditorDocument;
        var lineCount = doc?.LineCount ?? 0;
        if (lineCount == 0)
        {
            return SearchScope.All;
        }

        // "Between line X and Y" — one-based inputs; either may be blank (open-ended).
        var hasFrom = int.TryParse(FromLineBox.Text?.Trim(), out var from);
        var hasTo = int.TryParse(ToLineBox.Text?.Trim(), out var to);
        if (!hasFrom && !hasTo)
        {
            return SearchScope.All;
        }

        long start = hasFrom ? Math.Clamp((long)from, 1L, lineCount) - 1 : 0;
        long end = hasTo ? Math.Clamp((long)to, 1L, lineCount) - 1 : lineCount - 1;
        if (end < start)
        {
            (start, end) = (end, start);
        }

        return SearchScope.Range(start, end);
    }

    private void OnFindBoxKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            _ = FindAsync(forward: e.KeyModifiers != KeyModifiers.Shift);
        }
        else if (e.Key == Key.Escape)
        {
            e.Handled = true;
            CloseFindBar();
            FocusEditor();
        }
        else if (e.Key == Key.H && e.KeyModifiers == KeyModifiers.Control)
        {
            e.Handled = true;
            OpenFindBar(replace: true);
        }
    }

    private async Task FindAsync(bool forward)
    {
        var query = FindBox.Text;
        if (_tab == null || !_documentReady || string.IsNullOrEmpty(query) || !TryGetPattern(out _))
        {
            return;
        }

        var search = _tab.Search;
        if (ReferenceEquals(search, _replacingSearch))
        {
            return;   // its result would describe the file mid-rewrite and overwrite the replace's outcome
        }

        if (search.IsDiskBacked && search.HasUnsavedEdits)
        {
            ShowFindInfo("Save (Ctrl+S) to search this large file.");
            return;
        }

        var scope = CurrentScope();
        var selection = Editor.Selection;
        var (fromLine, fromColumn) = forward
            ? (selection.EndLine, selection.EndColumn)
            : (selection.StartLine, selection.StartColumn);

        _searchCts?.Cancel();
        _searchCts = new CancellationTokenSource();
        var token = _searchCts.Token;

        if (search.IsDiskBacked)
        {
            ShowFindInfo("Searching...");
        }

        try
        {
            var hit = await search.FindAsync(query, fromLine, fromColumn, forward, CurrentOptions(), scope, token);

            // A newer find, or a switch to another tab, superseded this one: its match is not in the editor now showing.
            if (token.IsCancellationRequested)
            {
                return;
            }

            if (hit is { } h)
            {
                Editor.SetSelection(h.Line, h.Column, h.Line, h.Column + h.Length);
            }

            await UpdateCountAsync(token);
        }
        catch (OperationCanceledException)
        {
        }
        catch (RegexMatchTimeoutException)
        {
            ShowFindInfo(TOO_SLOW_MESSAGE, isError: true);
        }
    }

    /// <summary>
    /// Replaces the selection when it is exactly one match (re-checked against the pattern, so a stale
    /// selection is never replaced), then moves to the next match. In regex mode <c>$1</c> inserts group 1.
    /// </summary>
    private async Task ReplaceOneAsync()
    {
        var query = FindBox.Text;
        if (!CanEdit || _tab == null || string.IsNullOrEmpty(query) || !TryGetPattern(out var pattern) || pattern == null)
        {
            return;
        }

        var search = _tab.Search;
        if (search.IsDiskBacked)
        {
            // A huge file replaces on disk in one pass; a single in-place replace of a selection is not
            // offered. Route the button to Replace All (whole document).
            await ReplaceAllAsync();
            return;
        }

        var (startLine, startColumn, endLine, endColumn) = Editor.Selection;
        if (startLine == endLine && endColumn > startColumn && startLine <= int.MaxValue && _tab.EditorDocument is { } document)
        {
            try
            {
                var length = endColumn - startColumn;
                var replacement = pattern.Expand(document.GetLine(startLine), startColumn, length, ReplaceBox.Text ?? string.Empty);
                if (replacement != null)
                {
                    Editor.ReplaceRange((int)startLine, startColumn, length, replacement);   // one undo step
                }
            }
            catch (RegexMatchTimeoutException)
            {
                ShowFindInfo(TOO_SLOW_MESSAGE, isError: true);
                return;
            }
        }

        await FindAsync(forward: true);
    }

    private async Task ReplaceAllAsync()
    {
        var query = FindBox.Text;
        if (!CanEdit || _tab == null || string.IsNullOrEmpty(query) || !TryGetPattern(out _))
        {
            return;
        }

        var search = _tab.Search;
        if (search.IsDiskBacked && search.HasUnsavedEdits)
        {
            ShowFindInfo("Save (Ctrl+S) to replace in this large file.");
            return;
        }

        var scope = CurrentScope();
        if (!scope.WholeDocument && !search.SupportsRangeReplace)
        {
            ShowFindInfo("Replace in range isn't available for large files - use Replace all.");
            return;
        }

        // A running find stops; the replace itself takes no token, because a later find must never cut an
        // in-place rewrite of a huge file off half-way.
        _searchCts?.Cancel();
        if (search.IsDiskBacked)
        {
            ShowFindInfo("Replacing...");
        }

        try
        {
            _replacingSearch = search;
            var count = await search.ReplaceAllAsync(query, ReplaceBox.Text ?? string.Empty, CurrentOptions(), scope, CancellationToken.None);
            if (!ReferenceEquals(_tab?.Search, search))
            {
                return;   // the user switched tabs meanwhile; this bar now belongs to another document
            }

            if (count < 0)
            {
                ShowFindInfo("Replace in range isn't available for large files - use Replace all.");
                return;
            }

            Editor.Refresh();
            ShowFindInfo(string.Create(CultureInfo.InvariantCulture, $"{count} replaced"));
        }
        catch (RegexMatchTimeoutException)
        {
            ShowFindInfo(TOO_SLOW_MESSAGE, isError: true);   // nothing was replaced
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Fire-and-forget from the button, so this is the last boundary: the huge file could not be rewritten.
            ShowFindInfo(REPLACE_FAILED_PREFIX + exception.Message, isError: true);
        }
        finally
        {
            if (ReferenceEquals(_replacingSearch, search))
            {
                _replacingSearch = null;
            }
        }
    }

    private void OnFindQueryChanged()
    {
        var valid = TryGetPattern(out var pattern);
        if (FindBar.IsVisible)
        {
            Editor.SetSearchHighlight(valid ? pattern : null);
        }

        if (valid)
        {
            _ = UpdateCountAsync();
        }
    }

    private Task UpdateCountAsync() => UpdateCountAsync(CancellationToken.None);

    private async Task UpdateCountAsync(CancellationToken cancellationToken)
    {
        var query = FindBox.Text;
        if (_tab == null || !_documentReady || string.IsNullOrEmpty(query))
        {
            ShowFindInfo(string.Empty);
            return;
        }

        if (!TryGetPattern(out _))
        {
            return;   // the invalid-pattern message is showing
        }

        var search = _tab.Search;
        if (ReferenceEquals(search, _replacingSearch))
        {
            return;   // the replace shows its own outcome when it ends
        }

        if (search.IsDiskBacked && search.HasUnsavedEdits)
        {
            return;   // the save-first hint is already shown
        }

        var scope = CurrentScope();
        try
        {
            if (search.IsDiskBacked)
            {
                ShowFindInfo("Counting...");
            }

            var count = await search.CountAsync(query, CurrentOptions(), scope, cancellationToken);
            ShowFindInfo(scope.WholeDocument
                ? string.Create(CultureInfo.InvariantCulture, $"{count:N0} matches")
                : string.Create(CultureInfo.InvariantCulture, $"{count:N0} in selection"));
        }
        catch (OperationCanceledException)
        {
        }
        catch (RegexMatchTimeoutException)
        {
            ShowFindInfo(TOO_SLOW_MESSAGE, isError: true);
        }
    }
}
