using System.Buffers;

namespace NotPad.Core.LargeFiles;

/// <summary>
/// An editable view of a huge file that keeps only the edited lines in memory. Everything unchanged
/// is still read a line at a time from disk; a save writes the file back in place.
/// </summary>
/// <remarks>
/// <para>
/// The document is a list of <i>pieces</i>, each either a run of original lines (a start line and a
/// count, read straight from the file) or a run of added lines (strings held in memory). A brand-new
/// document is a single original run spanning the whole file, so opening a twenty-gigabyte file costs
/// nothing. Editing a line splits the original run around it and drops in a one-line added run, so the
/// memory the document holds is exactly the text the user has typed — never the file.
/// </para>
/// <para>
/// Saving is done in place in the same file, with no temporary copy: only the spans that move are
/// shifted within the file, and unedited runs are left byte-for-byte where they are, so line endings
/// and encoding are preserved. Before writing, the whole intent is recorded in a small journal
/// (<see cref="SaveJournal"/>) holding only the changed bytes and a durable frontier; a save that a
/// crash interrupts is completed on next open by replaying the journal against the side of the file
/// that was not yet finalised — the part still holding the original bytes.
/// </para>
/// </remarks>
internal sealed class HugeTextDocument : IEditorDocument
{

    /// <summary>Most bytes an in-place save will lift into memory to resolve overlapping moves.</summary>
    private const long IN_PLACE_BUFFER_CAP = 256L * 1024 * 1024;

    /// <summary>Test seam: awaited after each durable commit, so a test can simulate a crash mid-save.</summary>
    internal static Func<ValueTask>? CommitHookForTest;

    private readonly LargeFileModel _model;
    private readonly List<Piece> _pieces = [];
    private readonly List<long> _starts = [];   // first virtual line of each piece; rebuilt on edit
    private readonly Stack<SpliceOp> _undo = new();
    private readonly Stack<SpliceOp> _redo = new();
    private readonly byte[] _newline;
    private readonly string _newlineText;

    private long _lineCount;
    private readonly bool _finalNewline;

    public HugeTextDocument(LargeFileModel model)
    {
        _model = model;
        _finalNewline = model.EndsWithNewline;
        _newlineText = DetectNewline(model);
        _newline = model.Encoding.GetBytes(_newlineText);

        if (model.LineCount > 0)
        {
            _pieces.Add(new OriginalPiece(0, model.LineCount));
        }

        Reindex();
    }

    /// <summary>Number of lines in the edited document.</summary>
    public long LineCount => _lineCount;

    /// <summary>True once anything has been edited; a clean document needs no save.</summary>
    public bool IsModified { get; private set; }

    /// <summary>
    /// The most changed lines <see cref="MatchesOriginal"/> will read from disk to compare before it
    /// gives up and assumes the document differs. Keeps the check bounded by edit activity, not file size.
    /// </summary>
    private const int MATCH_ORIGINAL_LINE_CAP = 8192;

    /// <summary>
    /// True when the document is byte-identical to the file it was opened from — either because there
    /// were never any edits, or because the edits (by undo OR by hand) reproduce the original text.
    /// This is how a manual revert clears the modified state; the check reads only the changed lines
    /// from disk (bounded by <see cref="MATCH_ORIGINAL_LINE_CAP"/>), never the whole file.
    /// </summary>
    public bool IsUnchangedFromOriginal => !IsModified || MatchesOriginal();

    /// <summary>
    /// Compares the current content against the original file, reading only the lines that could have
    /// changed (Added pieces and out-of-place Original pieces). Returns false as soon as a difference is
    /// found, the line count differs, or the comparison would exceed the cap.
    /// </summary>
    private bool MatchesOriginal()
    {
        if (_lineCount != _model.LineCount)
        {
            return false;
        }

        long virtualPos = 0;
        var compared = 0;
        foreach (var piece in _pieces)
        {
            switch (piece)
            {
                case OriginalPiece original when original.Start == virtualPos:
                    // Original text sitting where it started: identical to the file, no read needed.
                    virtualPos += original.Count;
                    break;

                case OriginalPiece original:
                    // Original text moved to a new position: compare each line to the file at this spot.
                    for (long k = 0; k < original.Count; k++)
                    {
                        if (++compared > MATCH_ORIGINAL_LINE_CAP)
                        {
                            return false;
                        }

                        if (!string.Equals(_model.GetLine(original.Start + k), _model.GetLine(virtualPos + k), StringComparison.Ordinal))
                        {
                            return false;
                        }
                    }

                    virtualPos += original.Count;
                    break;

                case AddedPiece added:
                    foreach (var line in added.Lines)
                    {
                        if (++compared > MATCH_ORIGINAL_LINE_CAP)
                        {
                            return false;
                        }

                        if (!string.Equals(line, _model.GetLine(virtualPos), StringComparison.Ordinal))
                        {
                            return false;
                        }

                        virtualPos++;
                    }

                    break;
            }
        }

        return true;
    }

    public bool CanUndo => _undo.Count > 0;

    public bool CanRedo => _redo.Count > 0;

    /// <summary>The text of one line, read from memory if edited or from disk if not.</summary>
    public string GetLine(long index)
    {
        if (index < 0 || index >= _lineCount)
        {
            return string.Empty;
        }

        var piece = FindPiece(index);
        var local = index - _starts[piece];
        return _pieces[piece] switch
        {
            OriginalPiece original => _model.GetLine(original.Start + local),
            AddedPiece added => added.Lines[(int)local],
            _ => string.Empty,
        };
    }

    /// <summary>Replaces the text of one line.</summary>
    public void ReplaceLine(long index, string text) => Apply(index, 1, [text]);

    /// <summary>Replaces a run of whole lines with new ones, as one undoable step.</summary>
    public void ReplaceLines(long startLine, long count, IReadOnlyList<string> newLines) => Apply(startLine, count, newLines);

    /// <summary>Inserts a new line before <paramref name="index"/> (or appends when index == LineCount).</summary>
    public void InsertLine(long index, string text) => Apply(index, 0, [text]);

    /// <summary>Deletes a run of whole lines.</summary>
    public void DeleteLines(long index, long count) => Apply(index, count, []);

    /// <summary>Splits one line at a column into two lines.</summary>
    public void SplitLine(long index, int column)
    {
        var text = GetLine(index);
        column = Math.Clamp(column, 0, text.Length);
        Apply(index, 1, [text[..column], text[column..]]);
    }

    /// <summary>Joins a line with the one after it into a single line.</summary>
    public void JoinWithNext(long index)
    {
        if (index < 0 || index + 1 >= _lineCount)
        {
            return;
        }

        Apply(index, 2, [GetLine(index) + GetLine(index + 1)]);
    }

    /// <summary>The number of characters on a line.</summary>
    public int GetLineLength(long index) => GetLine(index).Length;

    /// <summary>Adds an indent to the start of every line in a range, as one undoable step.</summary>
    public void IndentLines(long startLine, long endLine, string indent)
    {
        startLine = Math.Clamp(startLine, 0, Math.Max(0, _lineCount - 1));
        endLine = Math.Clamp(endLine, startLine, Math.Max(0, _lineCount - 1));
        var count = endLine - startLine + 1;
        var lines = new string[count];
        for (long i = 0; i < count; i++)
        {
            lines[i] = indent + GetLine(startLine + i);
        }

        Apply(startLine, count, lines);
    }

    /// <summary>Removes up to <paramref name="spaces"/> leading spaces (or one tab) from a range of lines.</summary>
    public void OutdentLines(long startLine, long endLine, int spaces)
    {
        startLine = Math.Clamp(startLine, 0, Math.Max(0, _lineCount - 1));
        endLine = Math.Clamp(endLine, startLine, Math.Max(0, _lineCount - 1));
        var count = endLine - startLine + 1;
        var lines = new string[count];
        for (long i = 0; i < count; i++)
        {
            var line = GetLine(startLine + i);
            var remove = 0;
            while (remove < spaces && remove < line.Length && line[remove] == ' ')
            {
                remove++;
            }

            if (remove == 0 && line.Length > 0 && line[0] == '\t')
            {
                remove = 1;
            }

            lines[i] = line[remove..];
        }

        Apply(startLine, count, lines);
    }

    /// <summary>
    /// Inserts text at a caret, splitting into lines on newlines, and returns the caret position after
    /// the inserted text. One undoable step.
    /// </summary>
    public (long Line, int Column) InsertText(long line, int column, string text)
    {
        if (_lineCount == 0)
        {
            line = 0;
            _pieces.Clear();
            Reindex();
        }

        line = Math.Clamp(line, 0, Math.Max(0, _lineCount - 1));
        var current = _lineCount == 0 ? string.Empty : GetLine(line);
        column = Math.Clamp(column, 0, current.Length);

        var normalised = text.Replace("\r\n", "\n").Replace('\r', '\n');
        var segments = normalised.Split('\n');
        var prefix = current[..column];
        var suffix = current[column..];

        if (segments.Length == 1)
        {
            Apply(line, _lineCount == 0 ? 0 : 1, [prefix + segments[0] + suffix]);
            return (line, column + segments[0].Length);
        }

        var lines = new string[segments.Length];
        lines[0] = prefix + segments[0];
        for (var i = 1; i < segments.Length - 1; i++)
        {
            lines[i] = segments[i];
        }

        lines[^1] = segments[^1] + suffix;
        Apply(line, _lineCount == 0 ? 0 : 1, lines);
        return (line + segments.Length - 1, segments[^1].Length);
    }

    /// <summary>Deletes the text between two caret positions and returns the caret at the start. One step.</summary>
    public (long Line, int Column) DeleteRange(long startLine, int startColumn, long endLine, int endColumn)
    {
        if (_lineCount == 0)
        {
            return (0, 0);
        }

        startLine = Math.Clamp(startLine, 0, _lineCount - 1);
        endLine = Math.Clamp(endLine, 0, _lineCount - 1);

        if (startLine == endLine)
        {
            var text = GetLine(startLine);
            startColumn = Math.Clamp(startColumn, 0, text.Length);
            endColumn = Math.Clamp(endColumn, startColumn, text.Length);
            if (startColumn == endColumn)
            {
                return (startLine, startColumn);
            }

            Apply(startLine, 1, [text[..startColumn] + text[endColumn..]]);
            return (startLine, startColumn);
        }

        var first = GetLine(startLine);
        var last = GetLine(endLine);
        startColumn = Math.Clamp(startColumn, 0, first.Length);
        endColumn = Math.Clamp(endColumn, 0, last.Length);
        Apply(startLine, endLine - startLine + 1, [first[..startColumn] + last[endColumn..]]);
        return (startLine, startColumn);
    }

    /// <summary>The text between two caret positions, or null if it would exceed <paramref name="maxChars"/>.</summary>
    public string? GetTextRange(long startLine, int startColumn, long endLine, int endColumn, int maxChars)
    {
        if (_lineCount == 0 || startLine > endLine || (startLine == endLine && startColumn >= endColumn))
        {
            return string.Empty;
        }

        if (startLine == endLine)
        {
            var text = GetLine(startLine);
            startColumn = Math.Clamp(startColumn, 0, text.Length);
            endColumn = Math.Clamp(endColumn, startColumn, text.Length);
            return text[startColumn..endColumn];
        }

        var builder = new System.Text.StringBuilder();
        var head = GetLine(startLine);
        builder.Append(head.AsSpan(Math.Clamp(startColumn, 0, head.Length)));
        builder.Append('\n');

        for (var i = startLine + 1; i < endLine; i++)
        {
            if (builder.Length > maxChars)
            {
                return null;
            }

            builder.Append(GetLine(i)).Append('\n');
        }

        var tail = GetLine(endLine);
        builder.Append(tail.AsSpan(0, Math.Clamp(endColumn, 0, tail.Length)));
        return builder.Length > maxChars ? null : builder.ToString();
    }

    /// <summary>Replaces a run of lines with new text. The primitive the other edits are built on.</summary>
    public void Apply(long index, long deleteCount, IReadOnlyList<string> insert)
    {
        var splice = Splice(index, deleteCount, insert);
        _undo.Push(splice);
        _redo.Clear();
        IsModified = true;
    }

    public void Undo()
    {
        if (_undo.Count == 0)
        {
            return;
        }

        var last = _undo.Pop();
        var inverse = Splice(last.Start, last.InsertedCount, last.Removed);
        _redo.Push(inverse);
        IsModified = _undo.Count > 0;
    }

    public void Redo()
    {
        if (_redo.Count == 0)
        {
            return;
        }

        var last = _redo.Pop();
        var inverse = Splice(last.Start, last.InsertedCount, last.Removed);
        _undo.Push(inverse);
        IsModified = true;
    }

    /// <summary>Saves back to the same file, in place, with no temporary copy. See the overload for detail.</summary>
    public Task SaveInPlaceAsync(CancellationToken cancellationToken) => SaveInPlaceAsync(null, cancellationToken);

    /// <summary>
    /// Writes the edits back over the original file, in place, without a temporary copy. The saved file
    /// is a sequence of spans - untouched ranges of the original, and runs of new bytes - and only the
    /// spans that actually move are shifted within the file itself. Nothing larger than a copy buffer
    /// (and, in rare overlapping cases, the moved bytes) is held in memory, so a file of any size is
    /// saved without eating disk or RAM. A same-length edit moves nothing and is instant; only a length
    /// change near the front of a very large file shifts its tail, and <paramref name="progress"/>
    /// reports that so the UI can show it advancing — the one case that no editor can make instant.
    /// </summary>
    public async Task SaveInPlaceAsync(IProgress<double>? progress, CancellationToken cancellationToken)
    {
        var plan = BuildPlan();

        long dest = _model.BomLength;   // the byte-order mark is already correct at the head of the file
        foreach (var op in plan)
        {
            op.Dest = dest;
            dest += op.Length;
        }

        var finalLength = dest;
        long originalLength;
        try
        {
            originalLength = new FileInfo(_model.Path).Length;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            originalLength = finalLength;
        }

        _model.CloseReader();

        // Complete any earlier save of this file that a crash interrupted, before writing again.
        await RecoverAsync(_model.Path, cancellationToken);

        // Order the writes so a byte is always read before it is overwritten: when the file grows,
        // write the highest offsets first (so the tail shifts up before its old space is filled); when
        // it shrinks, write the lowest first. This alone makes a front-of-file insert stream the tail
        // instead of buffering it.
        var grow = finalLength >= originalLength;
        List<EmitOp> order = [.. plan];
        if (grow)
        {
            order.Reverse();
        }

        // The only runs that must be lifted into memory are those whose source is overwritten by an op
        // written earlier in this order — genuinely tangled edits. For an ordinary edit this set is
        // empty; the lifted bytes go into the journal as plain writes so a recovery has them.
        List<JournalOp> journalOps = new(order.Count);
        long bufferedBytes = 0;
        await using (FileStream reader = new(_model.Path, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.Asynchronous))
        {
            for (var i = 0; i < order.Count; i++)
            {
                var op = order[i];
                if (!op.IsOriginal)
                {
                    journalOps.Add(JournalOp.Write(op.Dest, op.Bytes));
                }
                else if (op.Src == op.Dest)
                {
                    // Bytes already in place: nothing to write.
                }
                else if (ClobberedByEarlier(order, i))
                {
                    bufferedBytes += op.Length;
                    if (bufferedBytes > IN_PLACE_BUFFER_CAP)
                    {
                        throw new IOException("These edits move too much of the file at once to apply in place. Save fewer changes at a time.");
                    }

                    var bytes = new byte[op.Length];
                    await ReadExactAsync(reader.SafeFileHandle, op.Src, bytes, cancellationToken);
                    journalOps.Add(JournalOp.Write(op.Dest, bytes));
                }
                else
                {
                    journalOps.Add(JournalOp.Move(op.Src, op.Dest, op.Length));
                }
            }
        }

        JournalPlan journalPlan = new()
        {
            Grow = grow,
            BomLength = _model.BomLength,
            OriginalLength = originalLength,
            FinalLength = finalLength,
            Frontier = grow ? finalLength : _model.BomLength,
            Ops = journalOps,
        };

        // Total bytes that actually get written, so progress reflects real work.
        long moveTotal = 0;
        foreach (var op in journalOps)
        {
            moveTotal += op.Length;
        }

        long moved = 0;
        var lastReported = -1.0;
        void Advance(long n)
        {
            moved += n;
            var fraction = moveTotal == 0 ? 1.0 : (double)moved / moveTotal;
            if (fraction - lastReported >= 0.005 || fraction >= 1.0)
            {
                lastReported = fraction;
                progress?.Report(fraction);
            }
        }

        // Record the intent, apply it (resumable from a durable frontier), then discard the journal.
        {
            await using var journal = await SaveJournal.BeginAsync(_model.Path, journalPlan, cancellationToken);
            await using FileStream file = new(_model.Path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read, 1, FileOptions.Asynchronous);
            await RunPlanAsync(file, journalPlan, journal, Advance, cancellationToken);
        }

        SaveJournal.Delete(_model.Path);
        progress?.Report(1.0);

        // The file on disk is now the edited version, so the old index and pieces are stale. Rebuild
        // the index over the new content and collapse back to a single clean original run.
        await _model.BuildIndexAsync(null, cancellationToken);
        _pieces.Clear();
        if (_model.LineCount > 0)
        {
            _pieces.Add(new OriginalPiece(0, _model.LineCount));
        }

        _undo.Clear();
        _redo.Clear();
        Reindex();
        IsModified = false;
    }

    /// <summary>Lays out the saved file as spans: raw ranges of the original plus runs of new bytes.</summary>
    private List<EmitOp> BuildPlan()
    {
        List<EmitOp> ops = [];
        var endedWithNewline = true;   // the head of the file is a clean line boundary

        for (var p = 0; p < _pieces.Count; p++)
        {
            var isLastPiece = p == _pieces.Count - 1;
            switch (_pieces[p])
            {
                case OriginalPiece original:
                    if (!endedWithNewline)
                    {
                        ops.Add(EmitOp.NewBytes(_newline));
                    }

                    var from = _model.GetLineStartOffset(original.Start);
                    var to = _model.GetLineStartOffset(original.Start + original.Count);
                    if (to > from)
                    {
                        ops.Add(EmitOp.Original(from, to - from));
                    }

                    endedWithNewline = !(original.Start + original.Count >= _model.LineCount && !_model.EndsWithNewline);
                    break;

                case AddedPiece added:
                    for (var k = 0; k < added.Lines.Count; k++)
                    {
                        if (!endedWithNewline)
                        {
                            ops.Add(EmitOp.NewBytes(_newline));
                        }

                        var lineBytes = _model.Encoding.GetBytes(added.Lines[k]);
                        if (lineBytes.Length > 0)
                        {
                            ops.Add(EmitOp.NewBytes(lineBytes));
                        }

                        var isLastLineOfDocument = isLastPiece && k == added.Lines.Count - 1;
                        if (!isLastLineOfDocument || _finalNewline)
                        {
                            ops.Add(EmitOp.NewBytes(_newline));
                            endedWithNewline = true;
                        }
                        else
                        {
                            endedWithNewline = false;
                        }
                    }

                    break;
            }
        }

        // A file that must not end in a newline can still have a trailing one when its last line is an
        // original run that was not the file's true tail (its raw bytes carry the newline). Trim it.
        if (!_finalNewline && endedWithNewline)
        {
            TrimTrailingNewline(ops);
        }

        return ops;
    }

    /// <summary>Removes the final line separator from the planned output.</summary>
    private void TrimTrailingNewline(List<EmitOp> ops)
    {
        var remaining = _newline.Length;
        while (remaining > 0 && ops.Count > 0)
        {
            var last = ops[^1];
            if (last.Length <= remaining)
            {
                remaining -= (int)last.Length;
                ops.RemoveAt(ops.Count - 1);
            }
            else
            {
                ops[^1] = last.IsOriginal
                    ? EmitOp.Original(last.Src, last.Length - remaining)
                    : EmitOp.NewBytes(last.Bytes[..(last.Bytes.Length - remaining)]);
                remaining = 0;
            }
        }
    }

    /// <summary>
    /// True when the source bytes of the op at <paramref name="index"/> are overwritten by an op that
    /// is written earlier in the processing order, so the op must be read into memory first.
    /// </summary>
    private static bool ClobberedByEarlier(List<EmitOp> order, int index)
    {
        var op = order[index];
        var sourceEnd = op.Src + op.Length;
        for (var j = 0; j < index; j++)
        {
            var earlier = order[j];
            if (op.Src < earlier.Dest + earlier.Length && earlier.Dest < sourceEnd)
            {
                return true;
            }
        }

        return false;
    }

    private static async Task ReadExactAsync(Microsoft.Win32.SafeHandles.SafeFileHandle handle, long offset, byte[] buffer, CancellationToken cancellationToken)
    {
        var read = 0;
        while (read < buffer.Length)
        {
            var n = await RandomAccess.ReadAsync(handle, buffer.AsMemory(read), offset + read, cancellationToken);
            if (n <= 0)
            {
                break;
            }

            read += n;
        }
    }

    /// <summary>Moves a run of bytes from one place in the file to another, overlap-safe, no temp copy.</summary>
    /// <summary>
    /// Applies a journal plan to the file, resumable from its durable frontier. Writes (added or lifted
    /// bytes) are idempotent and replayed whole. A move is done in chunks: each chunk's bytes are read
    /// from the still-original source, written to the journal, then to the file, then the frontier is
    /// advanced — so a crash mid-chunk is completed from the journal, and one already past it is skipped.
    /// </summary>
    private static async Task RunPlanAsync(FileStream file, JournalPlan plan, FileStream journal, Action<long> advance, CancellationToken cancellationToken)
    {
        var handle = file.SafeFileHandle;
        var frontier = plan.Frontier;

        if (plan.FinalLength > plan.OriginalLength && file.Length < plan.FinalLength)
        {
            file.SetLength(plan.FinalLength);   // grow before writing the high offsets
        }

        // Finish a move chunk that was in the journal but had not reached the file when a crash hit.
        if (plan.Pending is { } pending)
        {
            await RandomAccess.WriteAsync(handle, pending.Bytes, pending.Dest, cancellationToken);
            file.Flush(flushToDisk: true);
            frontier = pending.FrontierAfter;
            await SaveJournal.CommitAsync(journal, frontier, cancellationToken);
        }

        async Task Commit(long newFrontier)
        {
            file.Flush(flushToDisk: true);
            frontier = newFrontier;
            await SaveJournal.CommitAsync(journal, frontier, cancellationToken);
            if (CommitHookForTest != null)
            {
                await CommitHookForTest();
            }
        }

        var buffer = ArrayPool<byte>.Shared.Rent(SaveJournal.ChunkBytes);
        try
        {
            foreach (var op in plan.Ops)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var opEnd = op.Dest + op.Length;

                long subStart;
                long subEnd;
                if (plan.Grow)
                {
                    if (op.Dest >= frontier)
                    {
                        continue;   // already finalised
                    }

                    subStart = op.Dest;
                    subEnd = Math.Min(opEnd, frontier);
                }
                else
                {
                    if (opEnd <= frontier)
                    {
                        continue;
                    }

                    subStart = Math.Max(op.Dest, frontier);
                    subEnd = opEnd;
                }

                if (op.Kind == JournalOp.WRITE_KIND)
                {
                    var from = (int)(subStart - op.Dest);
                    var count = (int)(subEnd - subStart);
                    await RandomAccess.WriteAsync(handle, op.Bytes.AsMemory(from, count), subStart, cancellationToken);
                    advance(count);
                    await Commit(plan.Grow ? op.Dest : opEnd);
                }
                else
                {
                    var subSrc = op.Src + (subStart - op.Dest);
                    var length = subEnd - subStart;
                    var backToFront = subStart > subSrc;   // grow shifts up, so write the top chunk first

                    long done = 0;
                    while (done < length)
                    {
                        var chunk = (int)Math.Min(SaveJournal.ChunkBytes, length - done);
                        var at = backToFront ? length - done - chunk : done;
                        var chunkDest = subStart + at;

                        // Source is still original (below the top for grow, above the bottom for shrink).
                        await ReadExactAtAsync(handle, subSrc + at, buffer, chunk, cancellationToken);

                        var frontierAfter = plan.Grow ? chunkDest : chunkDest + chunk;
                        await SaveJournal.SetPendingAsync(journal, chunkDest, frontierAfter, buffer.AsMemory(0, chunk), cancellationToken);
                        await RandomAccess.WriteAsync(handle, buffer.AsMemory(0, chunk), chunkDest, cancellationToken);
                        await Commit(frontierAfter);

                        done += chunk;
                        advance(chunk);
                    }
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        if (plan.FinalLength < plan.OriginalLength)
        {
            file.SetLength(plan.FinalLength);   // shrink only once the bytes have moved down
        }

        file.Flush(flushToDisk: true);
    }

    /// <summary>
    /// Completes a save that a crash interrupted: replays the journal against the not-yet-finalised side
    /// of its frontier, then removes it. Safe to call when there is no journal (does nothing).
    /// </summary>
    public static async Task RecoverAsync(string path, CancellationToken cancellationToken)
    {
        var plan = SaveJournal.Read(path);
        if (plan == null)
        {
            return;
        }

        try
        {
            {
                await using var journal = new FileStream(SaveJournal.PathFor(path), FileMode.Open, FileAccess.ReadWrite, FileShare.None, 1 << 16, FileOptions.Asynchronous);
                await using FileStream file = new(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read, 1, FileOptions.Asynchronous);
                await RunPlanAsync(file, plan, journal, static _ => { }, cancellationToken);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Leave the journal in place so the next attempt can retry rather than lose the intent.
            return;
        }

        SaveJournal.Delete(path);
    }

    private static async Task ReadExactAtAsync(Microsoft.Win32.SafeHandles.SafeFileHandle handle, long offset, byte[] buffer, int count, CancellationToken cancellationToken)
    {
        var read = 0;
        while (read < count)
        {
            var n = await RandomAccess.ReadAsync(handle, buffer.AsMemory(read, count - read), offset + read, cancellationToken);
            if (n <= 0)
            {
                break;
            }

            read += n;
        }
    }

    // --- piece maths -------------------------------------------------------

    private SpliceOp Splice(long start, long deleteCount, IReadOnlyList<string> insert)
    {
        start = Math.Clamp(start, 0, _lineCount);
        deleteCount = Math.Clamp(deleteCount, 0, _lineCount - start);

        // Capture the text being removed so the edit can be undone.
        var removed = new string[deleteCount];
        for (long i = 0; i < deleteCount; i++)
        {
            removed[i] = GetLine(start + i);
        }

        var first = SplitAt(start);
        var last = SplitAt(start + deleteCount);
        _pieces.RemoveRange(first, last - first);

        var insertedCount = 0;
        if (insert.Count > 0)
        {
            _pieces.Insert(first, new AddedPiece([.. insert]));
            insertedCount = insert.Count;
        }

        Reindex();
        return new SpliceOp(start, insertedCount, removed);
    }

    /// <summary>Ensures a piece boundary at the given virtual line, splitting a piece if needed. Returns its index.</summary>
    private int SplitAt(long virtualLine)
    {
        if (virtualLine <= 0)
        {
            return 0;
        }

        if (virtualLine >= _lineCount)
        {
            return _pieces.Count;
        }

        var p = FindPiece(virtualLine);
        var local = virtualLine - _starts[p];
        if (local == 0)
        {
            return p;
        }

        switch (_pieces[p])
        {
            case OriginalPiece original:
                _pieces[p] = new OriginalPiece(original.Start, local);
                _pieces.Insert(p + 1, new OriginalPiece(original.Start + local, original.Count - local));
                break;

            case AddedPiece added:
                var head = added.Lines.GetRange(0, (int)local);
                var tail = added.Lines.GetRange((int)local, added.Lines.Count - (int)local);
                _pieces[p] = new AddedPiece(head);
                _pieces.Insert(p + 1, new AddedPiece(tail));
                break;
        }

        Reindex();
        return p + 1;
    }

    private int FindPiece(long virtualLine)
    {
        // Binary search for the piece whose range contains the line.
        var low = 0;
        var high = _pieces.Count - 1;
        while (low < high)
        {
            var mid = (low + high + 1) >> 1;
            if (_starts[mid] <= virtualLine)
            {
                low = mid;
            }
            else
            {
                high = mid - 1;
            }
        }

        return low;
    }

    private void Reindex()
    {
        _starts.Clear();
        long running = 0;
        foreach (var piece in _pieces)
        {
            _starts.Add(running);
            running += piece.LineCount;
        }

        _lineCount = running;
    }

    private static string DetectNewline(LargeFileModel model)
    {
        try
        {
            // Decode with the file's encoding, then look at characters, so a UTF-16 file's newline is
            // found correctly rather than by scanning raw bytes for 0x0A.
            using FileStream stream = new(model.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using StreamReader reader = new(stream, model.Encoding, detectEncodingFromByteOrderMarks: true, 4096);
            var head = new char[4096];
            var read = reader.Read(head, 0, head.Length);
            for (var i = 0; i < read; i++)
            {
                if (head[i] == '\n')
                {
                    return i > 0 && head[i - 1] == '\r' ? "\r\n" : "\n";
                }
            }
        }
        catch (IOException)
        {
        }

        return "\n";
    }

    /// <summary>One span of the saved file: a raw range of the original, or a run of new bytes.</summary>
    private sealed class EmitOp
    {
        public bool IsOriginal { get; private init; }

        public long Src { get; private init; }

        public byte[] Bytes { get; private init; } = [];

        public long Length { get; private init; }

        public long Dest { get; set; }

        public static EmitOp Original(long src, long length) => new() { IsOriginal = true, Src = src, Length = length };

        public static EmitOp NewBytes(byte[] bytes) => new() { Bytes = bytes, Length = bytes.Length };
    }

    private abstract class Piece
    {
        public abstract long LineCount { get; }
    }

    private sealed class OriginalPiece(long start, long count) : Piece
    {
        public long Start { get; } = start;

        public long Count { get; } = count;

        public override long LineCount => Count;
    }

    private sealed class AddedPiece(List<string> lines) : Piece
    {
        public List<string> Lines { get; } = lines;

        public override long LineCount => Lines.Count;
    }

    /// <summary>A recorded edit: what was inserted and the text that was removed, for undo.</summary>
    private readonly record struct SpliceOp(long Start, int InsertedCount, IReadOnlyList<string> Removed);
}
