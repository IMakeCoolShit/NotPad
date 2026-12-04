namespace NotPad.Core.LargeFiles;

/// <summary>A found occurrence: the zero-based line and character column where it starts, and its length.</summary>
internal readonly record struct SearchHit(long Line, int Column, int Length);

/// <summary>
/// Finds text in a huge file by streaming it from disk, never holding more than a buffer in memory.
/// </summary>
/// <remarks>
/// The scan decodes the file with its detected encoding and runs Knuth–Morris–Pratt over the char
/// stream, so a match is found in a single forward pass with no backtracking on disk. Queries are a
/// single line (a newline in the query is rejected by the caller); a match therefore always lies
/// within one line, which is what lets the column be derived from the end position. The whole file
/// can be swept for the next or previous hit at a few megabytes of memory, however large it is.
/// </remarks>
internal sealed class HugeFileSearch(LargeFileModel model)
{
    private const int READ_BUFFER_CHARS = 1 << 16;

    /// <summary>The first occurrence at or after (startLine, startColumn); wraps to the top when asked.</summary>
    public async Task<SearchHit?> FindNextAsync(
        string query, long startLine, int startColumn, bool matchCase, bool wrap, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(query))
        {
            return null;
        }

        // Fast path: a plain ASCII, case-sensitive query on a byte-compatible file is found with a
        // vectorized byte scan (SIMD IndexOf) instead of decoding every character, which is many
        // times faster on a big file. Only forward from a line start, which is how find-next calls it.
        if (startColumn == 0 && CanByteScan(query, matchCase))
        {
            var fast = await ByteFindForwardAsync(query, startLine, cancellationToken);
            if (fast != null || !wrap)
            {
                return fast;
            }

            // Nothing ahead: the wrapped-around next match is the first one from the top.
            return await ByteFindForwardAsync(query, 0, cancellationToken);
        }

        var hit = await ScanAsync(query, startLine, startColumn, long.MaxValue, int.MaxValue, matchCase, first: true, cancellationToken);
        if (hit != null || !wrap)
        {
            return hit;
        }

        // Nothing ahead: the next match, wrapping round, is the first one from the very top up to the
        // cursor. The cursor's own line is included so a hit before the caret on that line is found.
        return await ScanAsync(query, 0, 0, startLine, startColumn, matchCase, first: true, cancellationToken);
    }

    /// <summary>The last occurrence strictly before (startLine, startColumn); wraps to the bottom when asked.</summary>
    public async Task<SearchHit?> FindPreviousAsync(
        string query, long startLine, int startColumn, bool matchCase, bool wrap, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(query))
        {
            return null;
        }

        var hit = await ScanAsync(query, 0, 0, startLine, startColumn, matchCase, first: false, cancellationToken);
        if (hit != null || !wrap)
        {
            return hit;
        }

        // Nothing behind: the previous match, wrapping round, is the last one in the whole file.
        return await ScanAsync(query, startLine, startColumn, long.MaxValue, int.MaxValue, matchCase, first: false, cancellationToken);
    }

    /// <summary>
    /// Counts every occurrence in the whole file. For a plain ASCII, case-sensitive query it splits the
    /// file into line-aligned chunks and scans them in parallel with vectorized byte search, so even a
    /// huge file is counted in a fraction of a single-threaded pass.
    /// </summary>
    public async Task<long> CountMatchesAsync(string query, bool matchCase, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(query) || query.Contains('\n'))
        {
            return 0;
        }

        if (!CanByteScan(query, matchCase))
        {
            // Non-ASCII or case-insensitive: fall back to a single sequential char scan, advancing past
            // each match (by its length) so multiple occurrences on one line are all counted.
            long count = 0;
            long line = 0;
            var column = 0;
            SearchHit? hit;
            while ((hit = await ScanAsync(query, line, column, long.MaxValue, int.MaxValue, matchCase, first: true, cancellationToken)) != null)
            {
                count++;
                line = hit.Value.Line;
                column = hit.Value.Column + query.Length;
            }

            return count;
        }

        var pattern = new byte[query.Length];
        for (var i = 0; i < query.Length; i++)
        {
            pattern[i] = (byte)query[i];
        }

        var fileLength = new FileInfo(model.Path).Length;
        var boundaries = model.ChunkBoundaries(Environment.ProcessorCount * 2, fileLength);

        long total = 0;
        var ranges = new List<(long Start, long End)>();
        for (var i = 0; i < boundaries.Length - 1; i++)
        {
            if (boundaries[i + 1] > boundaries[i])
            {
                ranges.Add((boundaries[i], boundaries[i + 1]));
            }
        }

        await Parallel.ForEachAsync(ranges, cancellationToken, async (range, token) =>
        {
            var count = await CountInRangeAsync(pattern, range.Start, range.End, token);
            Interlocked.Add(ref total, count);
        });

        return total;
    }

    /// <summary>The first occurrence at or after the caret, restricted to lines [startLine, endLine], wrapping within the range.</summary>
    public async Task<SearchHit?> FindNextInRangeAsync(
        string query, long fromLine, int fromColumn, long startLine, long endLine, bool matchCase, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(query) || startLine > endLine)
        {
            return null;
        }

        var low = fromLine;
        var lowColumn = fromColumn;
        if (low < startLine)
        {
            low = startLine;
            lowColumn = 0;
        }

        if (low <= endLine)
        {
            var ahead = await ScanAsync(query, low, lowColumn, endLine, int.MaxValue, matchCase, first: true, cancellationToken);
            if (ahead != null)
            {
                return ahead;
            }
        }

        // Wrap within the range: the first match from the range start up to the caret.
        return await ScanAsync(query, startLine, 0, Math.Min(fromLine, endLine), Math.Max(0, fromColumn), matchCase, first: true, cancellationToken);
    }

    /// <summary>The last occurrence before the caret, restricted to lines [startLine, endLine], wrapping within the range.</summary>
    public async Task<SearchHit?> FindPreviousInRangeAsync(
        string query, long fromLine, int fromColumn, long startLine, long endLine, bool matchCase, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(query) || startLine > endLine)
        {
            return null;
        }

        var high = fromLine;
        var highColumn = fromColumn;
        if (high > endLine)
        {
            high = endLine;
            highColumn = int.MaxValue;
        }

        if (high >= startLine)
        {
            var behind = await ScanAsync(query, startLine, 0, high, highColumn, matchCase, first: false, cancellationToken);
            if (behind != null)
            {
                return behind;
            }
        }

        // Wrap within the range: the last match from the caret down to the range end.
        return await ScanAsync(query, Math.Max(fromLine, startLine), Math.Max(0, fromColumn), endLine, int.MaxValue, matchCase, first: false, cancellationToken);
    }

    /// <summary>Counts occurrences whose start line is within [startLine, endLine]. Sequential scan over the range.</summary>
    public async Task<long> CountInRangeLinesAsync(string query, long startLine, long endLine, bool matchCase, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(query) || query.Contains('\n') || startLine > endLine)
        {
            return 0;
        }

        long count = 0;
        var line = startLine;
        var column = 0;
        SearchHit? hit;
        while ((hit = await ScanAsync(query, line, column, endLine, int.MaxValue, matchCase, first: true, cancellationToken)) != null)
        {
            count++;
            line = hit.Value.Line;
            column = hit.Value.Column + query.Length;
        }

        return count;
    }

    /// <summary>Counts non-overlapping occurrences of the byte pattern in [start, end) of the file.</summary>
    private async Task<long> CountInRangeAsync(byte[] pattern, long start, long end, CancellationToken cancellationToken)
    {
        await using FileStream stream = new(
            model.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, READ_BUFFER_CHARS, FileOptions.Asynchronous | FileOptions.SequentialScan);
        stream.Seek(start, SeekOrigin.Begin);

        var carry = pattern.Length - 1;
        var buffer = new byte[READ_BUFFER_CHARS + carry];
        var carried = 0;
        long remaining = end - start;
        long count = 0;

        while (remaining > 0)
        {
            var want = (int)Math.Min(READ_BUFFER_CHARS, remaining);
            var read = await stream.ReadAsync(buffer.AsMemory(carried, want), cancellationToken);
            if (read <= 0)
            {
                break;
            }

            remaining -= read;
            var total = carried + read;
            var from = 0;
            while (true)
            {
                var at = new ReadOnlySpan<byte>(buffer, from, total - from).IndexOf(pattern);
                if (at < 0)
                {
                    break;
                }

                count++;
                from += at + pattern.Length;   // non-overlapping
            }

            // Carry only bytes after the last counted match, or a match straddling the read is counted twice.
            var keep = Math.Min(carry, total - from);
            new ReadOnlySpan<byte>(buffer, total - keep, keep).CopyTo(buffer);
            carried = keep;
        }

        return count;
    }

    /// <summary>Whether the fast byte scan applies: a pure-ASCII, case-sensitive query on a UTF-8/ASCII file.</summary>
    private bool CanByteScan(string query, bool matchCase)
    {
        if (!matchCase)
        {
            return false;
        }

        // UTF-16 files must go through the char decoder; a byte scan for '\n' or ASCII bytes is wrong there.
        var codePage = model.Encoding.CodePage;
        if (codePage != 65001 && codePage != 20127)   // UTF-8, US-ASCII
        {
            return false;
        }

        foreach (var c in query)
        {
            if (c >= 128)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Finds the first occurrence at or after a line start using a vectorized byte scan.</summary>
    private async Task<SearchHit?> ByteFindForwardAsync(string query, long fromLine, CancellationToken cancellationToken)
    {
        var pattern = new byte[query.Length];
        for (var i = 0; i < query.Length; i++)
        {
            pattern[i] = (byte)query[i];
        }

        var startOffset = model.GetLineStartOffset(fromLine);

        await using FileStream stream = new(
            model.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, READ_BUFFER_CHARS, FileOptions.Asynchronous | FileOptions.SequentialScan);
        stream.Seek(startOffset, SeekOrigin.Begin);

        var carry = pattern.Length - 1;
        var buffer = new byte[READ_BUFFER_CHARS + carry];
        var carried = 0;
        var chunkStart = startOffset;

        while (true)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(carried, READ_BUFFER_CHARS), cancellationToken);
            if (read <= 0)
            {
                break;
            }

            var total = carried + read;
            var at = new ReadOnlySpan<byte>(buffer, 0, total).IndexOf(pattern);
            if (at >= 0)
            {
                var matchOffset = chunkStart + at;
                var line = model.LineAtOffset(matchOffset);
                var column = model.ColumnAtOffset(model.GetLineStartOffset(line), matchOffset);
                return new SearchHit(line, column, query.Length);
            }

            // Keep the last (pattern.Length - 1) bytes so a match straddling the chunk edge is caught.
            var keep = Math.Min(carry, total);
            new ReadOnlySpan<byte>(buffer, total - keep, keep).CopyTo(buffer);
            chunkStart += total - keep;
            carried = keep;
        }

        return null;
    }

    /// <summary>
    /// Sweeps the range [(lowLine, lowColumn), (highLine, highColumn)) for matches whose start falls
    /// inside it, returning the first or the last such match.
    /// </summary>
    private async Task<SearchHit?> ScanAsync(
        string query, long lowLine, int lowColumn, long highLine, int highColumn, bool matchCase, bool first, CancellationToken cancellationToken)
    {
        var pattern = matchCase ? query : query.ToLowerInvariant();
        var patternLength = pattern.Length;
        var failure = BuildFailure(pattern);

        var startOffset = model.GetLineStartOffset(lowLine);

        await using FileStream stream = new(
            model.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, READ_BUFFER_CHARS, FileOptions.Asynchronous | FileOptions.SequentialScan);
        stream.Seek(startOffset, SeekOrigin.Begin);

        // The start offset is mid-file, so the reader must not try to sniff a byte-order mark here.
        using StreamReader reader = new(stream, model.Encoding, detectEncodingFromByteOrderMarks: false, READ_BUFFER_CHARS, leaveOpen: true);

        var buffer = new char[READ_BUFFER_CHARS];
        long line = lowLine;
        var column = 0;
        var matched = 0;
        SearchHit? found = null;

        while (true)
        {
            var read = await reader.ReadAsync(buffer.AsMemory(), cancellationToken);
            if (read <= 0)
            {
                break;
            }

            for (var i = 0; i < read; i++)
            {
                var raw = buffer[i];
                var c = matchCase ? raw : char.ToLowerInvariant(raw);

                while (matched > 0 && c != pattern[matched])
                {
                    matched = failure[matched - 1];
                }

                if (c == pattern[matched])
                {
                    matched++;
                }

                if (matched == patternLength)
                {
                    // The query has no newline, so the whole match sits on this line; its start column
                    // is the current column minus the matched length plus one.
                    var startColumn = column - (patternLength - 1);
                    if (InRange(line, startColumn, lowLine, lowColumn, highLine, highColumn))
                    {
                        var hit = new SearchHit(line, startColumn, patternLength);
                        if (first)
                        {
                            return hit;
                        }

                        found = hit;
                    }

                    matched = failure[matched - 1];
                }

                if (raw == '\n')
                {
                    line++;
                    column = 0;

                    // Past the top bound: no later match can start inside the range.
                    if (line > highLine)
                    {
                        return found;
                    }
                }
                else
                {
                    column++;
                }
            }
        }

        return found;
    }

    private static bool InRange(long line, int column, long lowLine, int lowColumn, long highLine, int highColumn)
    {
        if (line < lowLine || (line == lowLine && column < lowColumn))
        {
            return false;
        }

        if (line > highLine || (line == highLine && column >= highColumn))
        {
            return false;
        }

        return true;
    }

    private static int[] BuildFailure(string pattern)
    {
        var failure = new int[pattern.Length];
        var length = 0;
        for (var i = 1; i < pattern.Length; i++)
        {
            while (length > 0 && pattern[i] != pattern[length])
            {
                length = failure[length - 1];
            }

            if (pattern[i] == pattern[length])
            {
                length++;
            }

            failure[i] = length;
        }

        return failure;
    }
}
