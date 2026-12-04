using System.Text;
using NotPad.Core;
using NotPad.Core.Data;
using NotPad.Core.LargeFiles;
using NotPad.Core.Notes;
using NotPad.Core.Services;
using NotPad.Services;

namespace NotPad.ViewModels;

internal sealed partial class NoteTabViewModel
{
    /// <summary>Document length that adds one millisecond to the autosave debounce.</summary>
    /// <remarks>
    /// Flattening the document for a save is O(n) on the UI thread, so a large document saves less often than a
    /// small one.
    /// </remarks>
    private const int AUTOSAVE_DEBOUNCE_CHARS_PER_MS = 20_000;

    /// <summary>Longest the debounce may stretch to, however large the document is.</summary>
    private const int MAX_AUTOSAVE_DEBOUNCE_MS = 5_000;

    /// <summary>Writes any pending buffer changes to the database immediately.</summary>
    /// <remarks>
    /// <para>Cheap to call when nothing is pending; called on tab switch, close, capture and shutdown as well as by the timer.</para>
    /// <para>
    /// The write is conditional on the row's timestamp. Zero rows affected means another copy of the app wrote first:
    /// the service has saved this buffer under <c>conflicts/</c>, the expectation moves to the winner's timestamp so
    /// the next save applies, and the user is told.
    /// </para>
    /// <para>
    /// A flush also waits for a save already in flight: the pending flag is cleared as a save starts, so otherwise a
    /// flush could return while that save was still writing.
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
                _textOnlyInBuffer = false;
                _savedLineFunctions = lineFunctions;
                LastSavedUtc = DateTime.UtcNow;
                return;
            }

            // The row now holds the winner's text; this buffer's next save writes text again, over theirs.
            _pendingTouchedText = true;
            _textOnlyInBuffer = result.ConflictFilePath == null && !result.NoteWasDeleted;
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

    /// <summary>Records that the buffer, the linked file and the stored row now agree.</summary>
    /// <remarks>
    /// The title is set here because <c>SaveToFileAsync</c> renames the note to the file name. Async because that write
    /// also advances <c>updated_utc</c>, which the next autosave must expect or it would report a false conflict.
    /// </remarks>
    /// <summary>
    /// After a final flush the database refused (locked longer than its timeout), writes the buffer to
    /// <c>conflicts/</c> so closing the application loses nothing. Returns the path, or null when there was
    /// nothing pending or the copy failed too.
    /// </summary>
    public async Task<string?> SaveUnsavedCopyIfPendingAsync(CancellationToken cancellationToken = default)
    {
        if (!HoldsUnsavedText || _disposed)
        {
            return null;
        }

        return await _notes.SaveUnsavedCopyAsync(Id, GetContentForSave(), cancellationToken);
    }

    /// <summary>A signature of the buffer as it is now; taken with the snapshot that is written to a file.</summary>
    public ulong ComputeContentHash() => _inMemory.ComputeContentHash();

    /// <summary>
    /// Whether the file at <paramref name="path"/> holds text this tab neither last loaded or saved nor holds now:
    /// someone else wrote it, and saving over it would lose that.
    /// </summary>
    /// <remarks>
    /// The baseline is the text this tab last took from or wrote to the file; a tab reopened from the store starts from
    /// the stored copy, the nearest record there is. A missing or unreadable file reads as unchanged: the write that
    /// follows recreates it or reports the failure.
    /// </remarks>
    public async Task<bool> IsFileChangedOnDiskAsync(string path, CancellationToken cancellationToken = default)
    {
        string text;
        try
        {
            if (!File.Exists(path))
            {
                return false;
            }

            await using FileStream stream = new(
                path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, AppConstants.FILE_STREAM_BUFFER_BYTES, FileOptions.Asynchronous);
            using StreamReader reader = new(stream, ResolveEncoding(), detectEncodingFromByteOrderMarks: true, AppConstants.FILE_STREAM_BUFFER_BYTES);
            text = await reader.ReadToEndAsync(cancellationToken);
        }
        catch (Exception exception) when (ExceptionFilters.IsFileAccessFailure(exception))
        {
            Log.Warn($"NoteTab - Linked file could not be read before saving. NoteId={Id} Reason={exception.Message}");
            return false;
        }

        // Hashed the way the buffer is, so a file that matches either baseline compares equal.
        var diskHash = new InMemoryDocument(text).ComputeContentHash();
        return diskHash != _savedContentHash && diskHash != _inMemory.ComputeContentHash();
    }

    /// <summary>Whether the file baseline <see cref="IsFileChangedOnDiskAsync"/> compares with was read from or written to the file.</summary>
    public bool IsFileBaselineKnown => _fileBaselineKnown;

    /// <summary>The tab's text was just read from its linked file: that is the file's baseline.</summary>
    public void MarkFileBaselineKnown() => _fileBaselineKnown = true;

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
        _fileBaselineKnown = true;
        IsFileDirty = _inMemory.ComputeContentHash() != writtenContentHash;
        LastSavedUtc = DateTime.UtcNow;

        await AdoptStoredTimestampAsync(cancellationToken);
    }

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
