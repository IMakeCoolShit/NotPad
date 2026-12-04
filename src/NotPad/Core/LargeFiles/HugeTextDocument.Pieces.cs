namespace NotPad.Core.LargeFiles;

internal sealed partial class HugeTextDocument
{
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
