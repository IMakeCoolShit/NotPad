using System.Buffers;

namespace NotPad.Core.LargeFiles;

/// <summary>
/// Replaces every occurrence of a string in a huge file, writing the result back to the same file
/// without ever holding the file in memory.
/// </summary>
/// <remarks>
/// <para>
/// Two paths, chosen by whether the edit changes the file's length. When the replacement encodes to
/// the same number of bytes as the search text (a case-sensitive "change this value to that one"),
/// the matches are overwritten <b>in place</b>: only the changed bytes are written, nothing else in
/// the file moves, and no second copy is made. This is the "editing only what you changed" case.
/// </para>
/// <para>
/// When the length changes, everything after a match must shift, so the file is streamed through a
/// temporary file in the same folder and then swapped over the original by an atomic rename. The
/// path the user opened is the one that ends up updated; the rewrite is crash-safe (a failure leaves
/// the original intact) and never buffers more than a window of text. If nothing matched, neither
/// path touches the file.
/// </para>
/// </remarks>
internal sealed class HugeFileReplace(LargeFileModel model)
{
    private const int STREAM_BUFFER_CHARS = 1 << 16;
    private const int BYTE_BUFFER = 1 << 20;

    /// <summary>Replaces all occurrences and returns how many were changed. Zero leaves the file untouched.</summary>
    public async Task<long> ReplaceAllAsync(string find, string replace, bool matchCase, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(find))
        {
            return 0;
        }

        var findBytes = model.Encoding.GetBytes(find);
        var replaceBytes = model.Encoding.GetBytes(replace);

        // Same byte length and an exact (case-sensitive) match: overwrite the matched bytes where they
        // sit. Nothing else in the file changes and there is no temporary copy.
        if (matchCase && findBytes.Length == replaceBytes.Length)
        {
            return await ReplaceInPlaceAsync(findBytes, replaceBytes, cancellationToken);
        }

        return await ReplaceByRewriteAsync(find, replace, matchCase, cancellationToken);
    }

    private async Task<long> ReplaceInPlaceAsync(byte[] find, byte[] replace, CancellationToken cancellationToken)
    {
        var failure = BuildFailure(find);
        long count = 0;

        await using FileStream stream = new(
            model.Path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read, BYTE_BUFFER, FileOptions.Asynchronous);

        var buffer = ArrayPool<byte>.Shared.Rent(BYTE_BUFFER);
        try
        {
            long readPosition = model.BomLength;
            stream.Seek(readPosition, SeekOrigin.Begin);
            var matched = 0;

            while (true)
            {
                var read = await stream.ReadAsync(buffer.AsMemory(0, BYTE_BUFFER), cancellationToken);
                if (read <= 0)
                {
                    break;
                }

                for (var i = 0; i < read; i++)
                {
                    var b = buffer[i];
                    while (matched > 0 && b != find[matched])
                    {
                        matched = failure[matched - 1];
                    }

                    if (b == find[matched])
                    {
                        matched++;
                    }

                    if (matched == find.Length)
                    {
                        // The match ends at this byte; its start is that many bytes back. Write the
                        // replacement there, then carry on reading from where we were.
                        var matchStart = readPosition + i - (find.Length - 1);
                        var resume = stream.Position;
                        stream.Seek(matchStart, SeekOrigin.Begin);
                        await stream.WriteAsync(replace.AsMemory(), cancellationToken);
                        stream.Seek(resume, SeekOrigin.Begin);
                        count++;
                        matched = 0;   // non-overlapping replacements
                    }
                }

                readPosition += read;
            }

            await stream.FlushAsync(cancellationToken);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        return count;
    }

    private async Task<long> ReplaceByRewriteAsync(string find, string replace, bool matchCase, CancellationToken cancellationToken)
    {
        var directory = System.IO.Path.GetDirectoryName(model.Path) ?? ".";
        var temp = System.IO.Path.Combine(directory, "." + System.IO.Path.GetFileName(model.Path) + "." + Guid.NewGuid().ToString("N") + ".tmp");
        var comparison = matchCase ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        var writerEncoding = WithoutPreamble(model.Encoding);
        long count = 0;

        try
        {
            await using (FileStream source = new(model.Path, FileMode.Open, FileAccess.Read, FileShare.Read, STREAM_BUFFER_CHARS, FileOptions.Asynchronous | FileOptions.SequentialScan))
            await using (FileStream destination = new(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, STREAM_BUFFER_CHARS, FileOptions.Asynchronous))
            {
                // Keep the original byte-order mark verbatim, then re-encode the body without one.
                if (model.BomLength > 0)
                {
                    var bom = new byte[model.BomLength];
                    var got = await source.ReadAsync(bom.AsMemory(), cancellationToken);
                    await destination.WriteAsync(bom.AsMemory(0, got), cancellationToken);
                }

                using StreamReader reader = new(source, model.Encoding, detectEncodingFromByteOrderMarks: false, STREAM_BUFFER_CHARS, leaveOpen: true);
                await using StreamWriter writer = new(destination, writerEncoding, STREAM_BUFFER_CHARS, leaveOpen: true);

                var block = new char[STREAM_BUFFER_CHARS];
                var carry = string.Empty;

                while (true)
                {
                    var read = await reader.ReadAsync(block.AsMemory(), cancellationToken);
                    var eof = read <= 0;
                    var window = read > 0 ? carry + new string(block, 0, read) : carry;
                    if (window.Length == 0)
                    {
                        if (eof)
                        {
                            break;
                        }

                        continue;
                    }

                    var emitted = 0;
                    var search = 0;
                    while (true)
                    {
                        var at = window.IndexOf(find, search, comparison);
                        if (at < 0)
                        {
                            break;
                        }

                        writer.Write(window.AsSpan(emitted, at - emitted));
                        writer.Write(replace);
                        count++;
                        search = at + find.Length;
                        emitted = search;
                    }

                    // Hold back the tail that a match could still grow into on the next read.
                    var carryStart = eof ? window.Length : Math.Max(emitted, window.Length - (find.Length - 1));
                    if (carryStart > emitted)
                    {
                        writer.Write(window.AsSpan(emitted, carryStart - emitted));
                    }

                    carry = window[carryStart..];

                    if (eof)
                    {
                        break;
                    }
                }

                await writer.FlushAsync(cancellationToken);
                await destination.FlushAsync(cancellationToken);
            }

            if (count == 0)
            {
                File.Delete(temp);
                return 0;
            }

            // Release the model's persistent read handle before the rename. It is opened as soon as the
            // file is displayed (GetLine), and on Windows it blocks File.Replace/Move over the original with
            // a sharing violation. The save path does the same (HugeTextDocument closes the reader before its
            // swap); the caller re-indexes afterwards, which reopens the reader on the new file.
            model.CloseReader();
            ReplaceOriginal(temp);
        }
        catch
        {
            TryDelete(temp);
            throw;
        }

        return count;
    }

    /// <summary>Swaps the finished temp file over the original by rename, so the same path is updated.</summary>
    private void ReplaceOriginal(string temp)
    {
        try
        {
            File.Replace(temp, model.Path, destinationBackupFileName: null, ignoreMetadataErrors: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            // File.Replace needs both files on one volume and can be unsupported on some file systems;
            // an overwriting move reaches the same end state on the same path.
            File.Move(temp, model.Path, overwrite: true);
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static System.Text.Encoding WithoutPreamble(System.Text.Encoding encoding)
    {
        if (encoding.GetPreamble().Length == 0)
        {
            return encoding;
        }

        return encoding switch
        {
            System.Text.UnicodeEncoding when encoding.CodePage == System.Text.Encoding.BigEndianUnicode.CodePage
                => new System.Text.UnicodeEncoding(bigEndian: true, byteOrderMark: false),
            System.Text.UnicodeEncoding => new System.Text.UnicodeEncoding(bigEndian: false, byteOrderMark: false),
            _ => new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
        };
    }

    private static int[] BuildFailure(byte[] pattern)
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
