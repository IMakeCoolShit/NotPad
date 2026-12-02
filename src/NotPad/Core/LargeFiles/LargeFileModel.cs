using System.Buffers;
using System.Text;

namespace NotPad.Core.LargeFiles;

/// <summary>
/// A text file too large to hold in memory, read one line at a time straight from disk.
/// </summary>
/// <remarks>
/// <para>
/// The whole point is that the file never lives in RAM. A single pass counts the lines and drops
/// a byte offset every <see cref="INDEX_STRIDE"/> lines into a sparse index; that index is a few
/// hundred kilobytes even for a file of tens of gigabytes. Reading line <c>N</c> then means seeking
/// to the nearest checkpoint at or before it and scanning forward a few thousand lines — a few
/// kilobytes of disk, over in well under a millisecond — so the view can jump to the end of a
/// twenty-gigabyte file as fast as to the top.
/// </para>
/// <para>
/// Newlines are found by scanning bytes for <c>\n</c>, which is correct for UTF-8, ASCII and the
/// other single-byte encodings that virtually every large log or data file uses. Each line's bytes
/// are decoded with the file's detected encoding; a trailing <c>\r</c> is dropped so CRLF files
/// read cleanly. A recently-read window of lines is cached so scrolling by a line does not re-seek.
/// </para>
/// </remarks>
internal sealed class LargeFileModel : IDisposable
{
    /// <summary>One checkpoint per this many lines. Small enough to seek near any line, sparse enough to stay tiny.</summary>
    internal const int INDEX_STRIDE = 2048;

    private const int SCAN_BUFFER_BYTES = 1 << 22;   // 4 MiB
    private const int LINE_READ_BUFFER_BYTES = 1 << 16;
    private const int LINE_CACHE_CAPACITY = 4096;
    private const byte NEWLINE = (byte)'\n';
    private const byte CARRIAGE_RETURN = (byte)'\r';

    /// <summary>Longest single line, in bytes, read whole into a string; a longer line is truncated to fit.</summary>
    private const int MAX_LINE_BYTES = int.MaxValue - 64;

    private readonly string _path;
    private readonly Encoding _encoding;
    private readonly int _bomLength;
    private readonly int _unit;
    private readonly byte[] _newlineUnit;
    private readonly byte[] _crUnit;
    private readonly List<long> _checkpoints = [];
    private readonly Dictionary<long, string> _lineCache = new();
    private readonly Queue<long> _cacheOrder = new();
    private readonly Lock _readLock = new();

    private FileStream? _reader;
    private long _lineCount;
    private bool _endsWithNewline = true;
    private bool _disposed;

    private LargeFileModel(string path, Encoding encoding, int bomLength)
    {
        _path = path;
        _encoding = encoding;
        _bomLength = bomLength;

        // Newlines are matched at the encoding's code-unit size, so UTF-16 (two bytes per unit) is
        // scanned correctly instead of treating every 0x0A byte as a line break.
        if (encoding.CodePage == 1200)   // UTF-16LE
        {
            _unit = 2;
            _newlineUnit = [0x0A, 0x00];
            _crUnit = [0x0D, 0x00];
        }
        else if (encoding.CodePage == 1201)   // UTF-16BE
        {
            _unit = 2;
            _newlineUnit = [0x00, 0x0A];
            _crUnit = [0x00, 0x0D];
        }
        else
        {
            _unit = 1;
            _newlineUnit = [NEWLINE];
            _crUnit = [CARRIAGE_RETURN];
        }
    }

    /// <summary>How many lines the file has. Final once the scan reported by <see cref="BuildIndexAsync"/> completes.</summary>
    public long LineCount => Interlocked.Read(ref _lineCount);

    public Encoding Encoding => _encoding;

    /// <summary>The file this model reads. Search and save open their own handles to it.</summary>
    public string Path => _path;

    /// <summary>Bytes of byte-order mark at the head of the file; text begins after them.</summary>
    public int BomLength => _bomLength;

    /// <summary>Whether the file's last line is terminated by a newline. Meaningful after indexing.</summary>
    public bool EndsWithNewline => _endsWithNewline;

    /// <summary>
    /// The byte offset in the file at which the given zero-based line starts, after the BOM. Used by
    /// search and save to begin reading at a line without loading anything before it.
    /// </summary>
    public long GetLineStartOffset(long line)
    {
        if (line <= 0)
        {
            return _bomLength;
        }

        var count = LineCount;
        if (line > count)
        {
            line = count;
        }

        var checkpoint = (int)Math.Min(line / INDEX_STRIDE, _checkpoints.Count - 1);
        var linesToSkip = line - (long)checkpoint * INDEX_STRIDE;
        var position = _checkpoints[checkpoint];
        if (linesToSkip == 0)
        {
            return position;
        }

        using FileStream stream = new(_path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, LINE_READ_BUFFER_BYTES, FileOptions.SequentialScan);
        stream.Seek(position, SeekOrigin.Begin);

        var buffer = ArrayPool<byte>.Shared.Rent(LINE_READ_BUFFER_BYTES);
        try
        {
            while (linesToSkip > 0)
            {
                var read = stream.Read(buffer, 0, LINE_READ_BUFFER_BYTES);
                if (read <= 0)
                {
                    break;
                }

                var span = buffer.AsSpan(0, read);
                var consumed = 0;
                while (linesToSkip > 0)
                {
                    var nl = FindNewline(span, consumed, position);
                    if (nl < 0)
                    {
                        consumed = read;
                        break;
                    }

                    consumed = nl + _unit;
                    linesToSkip--;
                }

                position += consumed;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        return position;
    }

    /// <summary>
    /// Index of the next newline code unit in <paramref name="span"/> at or after <paramref name="from"/>,
    /// or -1. For a two-byte encoding a candidate is accepted only when it sits on a code-unit boundary,
    /// so a 0x0A byte that is merely part of another character is not mistaken for a line break.
    /// </summary>
    private int FindNewline(ReadOnlySpan<byte> span, int from, long spanStartOffset)
    {
        if (_unit == 1)
        {
            var at = span[from..].IndexOf(NEWLINE);
            return at < 0 ? -1 : from + at;
        }

        var i = from;
        while (i <= span.Length - _unit)
        {
            var at = span[i..].IndexOf(_newlineUnit);
            if (at < 0)
            {
                return -1;
            }

            var index = i + at;
            if (((spanStartOffset + index) & 1) == 0)
            {
                return index;
            }

            i = index + 1;
        }

        return -1;
    }

    /// <summary>Opens the file and sniffs its encoding from a byte-order mark. Does not read the body.</summary>
    public static LargeFileModel Open(string path)
    {
        var (encoding, bomLength) = DetectEncoding(path);
        return new LargeFileModel(path, encoding, bomLength);
    }

    /// <summary>
    /// The one pass over the file: counts every line and records a sparse offset index. Reports the
    /// running line count so a progress bar can move, and honours cancellation for a file closed
    /// mid-scan.
    /// </summary>
    public async Task BuildIndexAsync(IProgress<long>? progress, CancellationToken cancellationToken)
    {
        // Re-indexing after a save starts from a clean slate: old checkpoints and cached lines describe
        // the file as it was before it was rewritten.
        lock (_readLock)
        {
            _lineCache.Clear();
            _cacheOrder.Clear();
        }

        _checkpoints.Clear();
        _checkpoints.Add(_bomLength);   // line 0 starts after the byte-order mark

        var buffer = ArrayPool<byte>.Shared.Rent(SCAN_BUFFER_BYTES);
        try
        {
            await using FileStream stream = new(
                _path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, SCAN_BUFFER_BYTES, FileOptions.Asynchronous | FileOptions.SequentialScan);
            stream.Seek(_bomLength, SeekOrigin.Begin);

            long position = _bomLength;
            long lines = 0;
            var endsWithNewline = true;
            var linesSinceCheckpoint = 0;
            var reported = 0L;

            while (true)
            {
                var read = await stream.ReadAsync(buffer.AsMemory(0, SCAN_BUFFER_BYTES), cancellationToken);
                if (read <= 0)
                {
                    break;
                }

                var span = buffer.AsSpan(0, read);
                var searchStart = 0;
                while (true)
                {
                    var newlineAt = FindNewline(span, searchStart, position);
                    if (newlineAt < 0)
                    {
                        break;
                    }

                    var absolute = position + newlineAt;
                    lines++;
                    linesSinceCheckpoint++;

                    if (linesSinceCheckpoint == INDEX_STRIDE)
                    {
                        linesSinceCheckpoint = 0;
                        _checkpoints.Add(absolute + _unit);   // next line starts past the newline unit
                    }

                    searchStart = newlineAt + _unit;
                    if (searchStart >= read)
                    {
                        break;
                    }
                }

                if (read >= _unit)
                {
                    endsWithNewline = span.Slice(read - _unit, _unit).SequenceEqual(_newlineUnit);
                }

                position += read;

                if (lines - reported >= INDEX_STRIDE)
                {
                    reported = lines;
                    Interlocked.Exchange(ref _lineCount, lines + 1);
                    progress?.Report(lines + 1);
                }
            }

            // A file that does not end in a newline still has a final line; an empty file has none.
            var hasBody = position > _bomLength;
            _endsWithNewline = !hasBody || endsWithNewline;
            var total = hasBody
                ? lines + (endsWithNewline ? 0 : 1)
                : 0;
            Interlocked.Exchange(ref _lineCount, total);
            progress?.Report(total);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>The text of one line, read from disk. Empty string for an out-of-range index.</summary>
    public string GetLine(long index)
    {
        if (index < 0 || index >= LineCount || _disposed)
        {
            return string.Empty;
        }

        lock (_readLock)
        {
            if (_lineCache.TryGetValue(index, out var cached))
            {
                return cached;
            }

            var text = ReadLine(index);
            Cache(index, text);
            return text;
        }
    }

    private string ReadLine(long index)
    {
        // FileShare.Delete lets the file be renamed/replaced while this handle is open, so an in-place save
        // or a streaming Replace-All can swap the file even if a repaint has just reopened the reader.
        _reader ??= new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, LINE_READ_BUFFER_BYTES, FileOptions.RandomAccess);

        var checkpoint = (int)Math.Min(index / INDEX_STRIDE, _checkpoints.Count - 1);
        var lineAtCheckpoint = (long)checkpoint * INDEX_STRIDE;
        _reader.Seek(_checkpoints[checkpoint], SeekOrigin.Begin);

        var buffer = ArrayPool<byte>.Shared.Rent(LINE_READ_BUFFER_BYTES);
        using MemoryStream line = new();
        try
        {
            var toSkip = index - lineAtCheckpoint;   // newlines to pass before line 'index' begins
            var carry = 0;
            var fileOffset = _checkpoints[checkpoint];

            while (true)
            {
                var read = _reader.Read(buffer, 0, LINE_READ_BUFFER_BYTES);
                if (read <= 0)
                {
                    break;
                }

                var bufferStart = fileOffset;
                fileOffset += read;
                var span = buffer.AsSpan(0, read);

                var offset = 0;
                while (toSkip > 0)
                {
                    var nl = FindNewline(span, offset, bufferStart);
                    if (nl < 0)
                    {
                        offset = read;
                        break;
                    }

                    offset = nl + _unit;
                    toSkip--;
                }

                if (toSkip > 0)
                {
                    continue;
                }

                var end = FindNewline(span, offset, bufferStart);
                if (end < 0)
                {
                    line.Write(buffer, offset, read - offset);
                    carry += read - offset;
                    if (carry > MAX_LINE_BYTES)
                    {
                        break;   // a line too long to hold in a single string; stop before it hurts
                    }

                    continue;
                }

                line.Write(buffer, offset, end - offset);
                break;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        var bytes = line.GetBuffer().AsSpan(0, (int)line.Length);
        if (bytes.Length >= _crUnit.Length && bytes[^_crUnit.Length..].SequenceEqual(_crUnit))
        {
            bytes = bytes[..^_crUnit.Length];
        }

        return _encoding.GetString(bytes);
    }

    /// <summary>
    /// Line-aligned byte boundaries that split the file into roughly <paramref name="chunks"/> parts,
    /// for a parallel scan. Each boundary is the start of a line, so a single-line match never straddles
    /// two chunks.
    /// </summary>
    public long[] ChunkBoundaries(int chunks, long fileLength)
    {
        var count = Math.Max(1, chunks);
        if (_checkpoints.Count <= 1)
        {
            return [_bomLength, fileLength];
        }

        var result = new long[count + 1];
        for (var i = 0; i < count; i++)
        {
            var checkpointIndex = (int)Math.Min((long)i * _checkpoints.Count / count, _checkpoints.Count - 1);
            result[i] = _checkpoints[checkpointIndex];
        }

        result[count] = fileLength;
        return result;
    }

    /// <summary>The zero-based line that contains the given byte offset. Used to place a byte-level match.</summary>
    public long LineAtOffset(long offset)
    {
        if (offset <= _bomLength || _checkpoints.Count == 0)
        {
            return 0;
        }

        var low = 0;
        var high = _checkpoints.Count - 1;
        while (low < high)
        {
            var mid = (low + high + 1) >> 1;
            if (_checkpoints[mid] <= offset)
            {
                low = mid;
            }
            else
            {
                high = mid - 1;
            }
        }

        var baseLine = (long)low * INDEX_STRIDE;
        var position = _checkpoints[low];
        var remaining = offset - position;

        using FileStream stream = new(_path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, LINE_READ_BUFFER_BYTES, FileOptions.SequentialScan);
        stream.Seek(position, SeekOrigin.Begin);

        var buffer = ArrayPool<byte>.Shared.Rent(LINE_READ_BUFFER_BYTES);
        long newlines = 0;
        var scanBase = position;
        try
        {
            while (remaining > 0)
            {
                var want = (int)Math.Min(remaining, LINE_READ_BUFFER_BYTES);
                var read = stream.Read(buffer, 0, want);
                if (read <= 0)
                {
                    break;
                }

                var span = buffer.AsSpan(0, read);
                var at = 0;
                while (true)
                {
                    var nl = FindNewline(span, at, scanBase);
                    if (nl < 0)
                    {
                        break;
                    }

                    newlines++;
                    at = nl + _unit;
                }

                scanBase += read;
                remaining -= read;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        return baseLine + newlines;
    }

    /// <summary>The character column of a byte offset within its line (decodes the line's prefix once).</summary>
    public int ColumnAtOffset(long lineStartOffset, long offset)
    {
        var length = (int)Math.Min(offset - lineStartOffset, int.MaxValue);
        if (length <= 0)
        {
            return 0;
        }

        var buffer = ArrayPool<byte>.Shared.Rent(length);
        try
        {
            using FileStream stream = new(_path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, LINE_READ_BUFFER_BYTES, FileOptions.SequentialScan);
            stream.Seek(lineStartOffset, SeekOrigin.Begin);

            var got = 0;
            while (got < length)
            {
                var read = stream.Read(buffer, got, length - got);
                if (read <= 0)
                {
                    break;
                }

                got += read;
            }

            return _encoding.GetCharCount(buffer, 0, got);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>
    /// Releases the persistent read handle on the file. A save must call this before it renames a new
    /// version over the original, because the file cannot be replaced while this handle is open. The
    /// reader reopens itself on the next line read.
    /// </summary>
    public void CloseReader()
    {
        lock (_readLock)
        {
            _reader?.Dispose();
            _reader = null;
        }
    }

    private void Cache(long index, string text)
    {
        _lineCache[index] = text;
        _cacheOrder.Enqueue(index);
        while (_cacheOrder.Count > LINE_CACHE_CAPACITY)
        {
            var evict = _cacheOrder.Dequeue();
            if (evict != index)
            {
                _lineCache.Remove(evict);
            }
        }
    }

    private static (Encoding Encoding, int BomLength) DetectEncoding(string path)
    {
        Span<byte> head = stackalloc byte[4];
        using (FileStream probe = new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            var read = probe.Read(head);
            head = head[..read];
        }

        if (head.Length >= 3 && head[0] == 0xEF && head[1] == 0xBB && head[2] == 0xBF)
        {
            return (new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), 3);
        }

        if (head.Length >= 2 && head[0] == 0xFF && head[1] == 0xFE)
        {
            return (Encoding.Unicode, 2);
        }

        if (head.Length >= 2 && head[0] == 0xFE && head[1] == 0xFF)
        {
            return (Encoding.BigEndianUnicode, 2);
        }

        return (new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), 0);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        lock (_readLock)
        {
            _reader?.Dispose();
            _reader = null;
            _lineCache.Clear();
            _cacheOrder.Clear();
        }

        _checkpoints.Clear();
    }
}
