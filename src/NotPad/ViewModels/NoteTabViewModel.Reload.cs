using NotPad.Core.Models;
using NotPad.Core.Notes;

namespace NotPad.ViewModels;

internal sealed partial class NoteTabViewModel
{
    /// <summary>Old plus new lines past which rebuilding line functions by diff runs off the UI thread.</summary>
    private const int BACKGROUND_REMAP_LINES = 5_000;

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
}
