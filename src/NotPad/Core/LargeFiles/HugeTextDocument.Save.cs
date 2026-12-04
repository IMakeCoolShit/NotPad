using System.Buffers;

namespace NotPad.Core.LargeFiles;

internal sealed partial class HugeTextDocument
{
    /// <summary>Most bytes an in-place save will lift into memory to resolve overlapping moves.</summary>
    private const long IN_PLACE_BUFFER_CAP = 256L * 1024 * 1024;

    private static readonly AsyncLocal<Func<ValueTask>?> _commitHookForTest = new();

    /// <summary>Test seam: awaited after each durable commit, so a test can simulate a crash mid-save.</summary>
    /// <remarks>Async-local, so saves running side by side in one test each see only their own hook.</remarks>
    internal static Func<ValueTask>? CommitHookForTest
    {
        get => _commitHookForTest.Value;
        set => _commitHookForTest.Value = value;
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
        catch (Exception exception) when (ExceptionFilters.IsFileAccessFailure(exception))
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
            if (CommitHookForTest is { } commitHook)
            {
                await commitHook();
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
        catch (Exception exception) when (ExceptionFilters.IsFileAccessFailure(exception))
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
}
