using System.Globalization;
using System.Text;
using Avalonia.Threading;
using NotPad.Converters;
using NotPad.Core;
using NotPad.Core.Models;
using NotPad.Core.Notes;

namespace NotPad.ViewModels;

internal sealed partial class NoteTabViewModel
{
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
            _fileBaselineKnown = true;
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
            _fileBaselineKnown = true;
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
        _textOnlyInBuffer = false;
        _savedLineFunctions = _inMemory.EncodeFunctions();
        IsFileDirty = false;
        _savedContentHash = _inMemory.ComputeContentHash();
        WordCount = CountWords(content);
        OnPropertyChanged(nameof(LengthText));
        ContentChanged?.Invoke(this, EventArgs.Empty);
    }
}
