using System.Globalization;
using System.Text;
using NotPad.Core.Data;
using NotPad.Core.Models;
using NotPad.Core.Notes;
using NotPad.Core.Storage;

namespace NotPad.Core.Services;

internal sealed partial class NoteService
{
    private static readonly UTF8Encoding _utf8WithBom = new(encoderShouldEmitUTF8Identifier: true);
    private static readonly UTF8Encoding _utf8WithoutBom = new(encoderShouldEmitUTF8Identifier: false);

    public async Task<Note> CreateFromFileAsync(string path, CancellationToken cancellationToken = default)
    {
        var fullPath = Path.GetFullPath(path);
        FileInfo info = new(fullPath);

        if (!info.Exists)
        {
            throw new FileNotFoundException($"There is no file at {fullPath}.", fullPath);
        }

        var (content, encoding) = await ReadForNoteAsync(fullPath, info.Length, cancellationToken);
        var now = UtcNow();

        Note note = new()
        {
            Title = NormaliseTitle(Path.GetFileName(fullPath)),
            Content = content,
            LanguageId = languages.ResolveByPath(fullPath),
            LinkedFilePath = fullPath,
            EncodingName = encoding.WebName,
            IsOpen = true,
            TabOrder = await noteRepository.GetNextTabOrderAsync(cancellationToken),
            CreatedUtc = now,
            UpdatedUtc = now
        };

        await noteRepository.InsertAsync(note, cancellationToken);
        log.Info(
            $"NoteService - opened file - NoteId={note.Id} Bytes={info.Length.ToString(CultureInfo.InvariantCulture)} "
            + $"Encoding={encoding.WebName} Streamed={info.Length > AppConstants.LARGE_TEXT_FILE_BYTES}");

        return note;
    }

    public Task<Note?> FindByLinkedPathAsync(string path, CancellationToken cancellationToken = default) =>
        noteRepository.FindByLinkedPathAsync(Path.GetFullPath(path), cancellationToken);

    public async Task<Note> ReloadFromFileAsync(Guid id, string path, CancellationToken cancellationToken = default)
    {
        var note = await RequireNoteAsync(id, cancellationToken);
        var fullPath = Path.GetFullPath(path);
        FileInfo info = new(fullPath);

        if (!info.Exists)
        {
            throw new FileNotFoundException($"There is no file at {fullPath}.", fullPath);
        }

        var (content, encoding) = await ReadForNoteAsync(fullPath, info.Length, cancellationToken);
        var now = UtcNow();

        // Unconditional: the file on disk is the authority on this path, and the caller has just
        // decided to take it. The body it replaces is kept as a version first. The file holds no
        // functions, so they are carried over to the disk text by line.
        var remapped = LineFunctionCodec.Remap(note.Content, note.LineFunctions, content);
        await noteRepository.UpdateAfterFileSaveAsync(
            id,
            NormaliseTitle(Path.GetFileName(fullPath)),
            fullPath,
            encoding.WebName,
            content,
            LineFunctionsWrite.Set(remapped),
            now,
            ForcedSnapshot(NoteVersionReason.BeforeFileReload, now),
            cancellationToken);

        note.Title = NormaliseTitle(Path.GetFileName(fullPath));
        note.Content = content;
        note.LineFunctions = remapped;
        note.LinkedFilePath = fullPath;
        note.EncodingName = encoding.WebName;
        note.UpdatedUtc = now;

        log.Info($"NoteService - reattached file - NoteId={id} Bytes={info.Length.ToString(CultureInfo.InvariantCulture)}");

        return note;
    }

    public async Task SaveStreamedToFileAsync(
        Guid id, string path, Action<TextWriter> write, Encoding encoding, CancellationToken cancellationToken = default)
    {
        var fullPath = Path.GetFullPath(path);

        // The document writes itself into a same-directory temp which then atomically replaces the file, so
        // a very large note never exists as one string AND a crash mid-write can't truncate the user's file.
        // The database keeps no copy of a file-backed note's text, so that atomicity is the only safety net.
        await AtomicFile.WriteTextAsync(fullPath, ForTarget(encoding, fullPath), write, cancellationToken);

        var now = UtcNow();
        var affected = await noteRepository.UpdateAfterFileSaveAsync(
            id,
            NormaliseTitle(Path.GetFileName(fullPath)),
            fullPath,
            encoding.WebName,
            string.Empty,
            LineFunctionsWrite.Keep,
            now,
            NoteSnapshotRequest.None,
            cancellationToken);

        if (affected == 0)
        {
            throw new InvalidOperationException($"There is no note with id {id}.");
        }

        log.Info($"NoteService - streamed note saved to file - NoteId={id} Path={fullPath}");
    }

    public Task SaveToFileAsync(
        Guid id, string path, string content, Encoding encoding, CancellationToken cancellationToken = default) =>
        SaveToFileCoreAsync(id, path, content, LineFunctionsWrite.Keep, encoding, cancellationToken);

    public Task SaveToFileAsync(
        Guid id, string path, string content, string? lineFunctions, Encoding encoding, CancellationToken cancellationToken = default) =>
        SaveToFileCoreAsync(id, path, content, LineFunctionsWrite.Set(lineFunctions), encoding, cancellationToken);

    private async Task SaveToFileCoreAsync(
        Guid id, string path, string content, LineFunctionsWrite lineFunctions, Encoding encoding, CancellationToken cancellationToken)
    {
        var fullPath = Path.GetFullPath(path);

        // Written through a same-directory temp then atomically swapped in, so a crash / power loss /
        // disk-full mid-write leaves the user's original file intact rather than truncated. File.Replace
        // keeps the destination's ACLs; only the rare Move fallback (file systems without Replace) lets the
        // file inherit directory-default ACLs. The database copy is also intact for small notes, but the
        // on-disk file is the user's, so it must not be left corrupt either.
        await AtomicFile.WriteAllTextAsync(fullPath, content, ForTarget(encoding, fullPath), cancellationToken);

        var now = UtcNow();
        var affected = await noteRepository.UpdateAfterFileSaveAsync(
            id,
            NormaliseTitle(Path.GetFileName(fullPath)),
            fullPath,
            encoding.WebName,
            content,
            lineFunctions,
            now,
            ThrottledSnapshot(NoteVersionReason.BeforeFileSave, now),
            cancellationToken);

        if (affected == 0)
        {
            throw new InvalidOperationException($"There is no note with id {id}.");
        }
    }

    /// <summary>
    /// The encoding to write <paramref name="fullPath"/> with: UTF-8 keeps a byte-order mark only
    /// when the file being overwritten already starts with one.
    /// </summary>
    /// <remarks>
    /// A note stores only the encoding's web name, which is <c>utf-8</c> with or without a mark,
    /// and that name resolves to an encoding that always writes one; a BOM-less script must not
    /// gain one on save.
    /// </remarks>
    private static Encoding ForTarget(Encoding encoding, string fullPath)
    {
        if (encoding is not UTF8Encoding)
        {
            return encoding;
        }

        return StartsWithUtf8Bom(fullPath) ? _utf8WithBom : _utf8WithoutBom;
    }

    /// <summary>True when the file exists and its first three bytes are the UTF-8 byte-order mark.</summary>
    private static bool StartsWithUtf8Bom(string fullPath)
    {
        try
        {
            using FileStream stream = new(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            Span<byte> head = stackalloc byte[3];
            return stream.ReadAtLeast(head, head.Length, throwOnEndOfStream: false) == head.Length
                && head.SequenceEqual(_utf8WithBom.Preamble);
        }
        catch (Exception ex) when (ExceptionFilters.IsFileAccessFailure(ex))
        {
            // A new file, or one that cannot be read: no mark to keep. If it cannot be written
            // either, the write that follows reports that.
            return false;
        }
    }

    /// <summary>
    /// Reads a text file, honouring a byte-order mark and falling back to UTF-8.
    /// </summary>
    /// <remarks>
    /// UTF-8 without a BOM is the right default in 2026 and is what every editor assumes. A file
    /// in a legacy single-byte codepage will decode with replacement characters rather than
    /// failing, which is the behaviour a notepad wants: the user can see the file, and saving it
    /// back is their decision.
    /// </remarks>
    /// <summary>
    /// The text to store for a note bound to a file. A small file is read whole and kept in the
    /// database, as always. A large one is not read here at all: its content stays empty in the
    /// database and the editor streams it from disk; only the encoding is sniffed.
    /// </summary>
    private static async Task<(string Content, Encoding Encoding)> ReadForNoteAsync(
        string path, long length, CancellationToken cancellationToken)
    {
        if (length <= AppConstants.LARGE_TEXT_FILE_BYTES)
        {
            return await ReadTextWithEncodingAsync(path, cancellationToken);
        }

        return (string.Empty, await DetectEncodingAsync(path, cancellationToken));
    }

    private static async Task<Encoding> DetectEncodingAsync(string path, CancellationToken cancellationToken)
    {
        await using FileStream stream = new(
            path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, AppConstants.FILE_STREAM_BUFFER_BYTES, FileOptions.Asynchronous);
        using StreamReader reader = new(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);

        // The mark is only examined once something has been read.
        var probe = new char[AppConstants.FILE_STREAM_BUFFER_BYTES];
        await reader.ReadAsync(probe.AsMemory(), cancellationToken);
        return reader.CurrentEncoding;
    }

    private static async Task<(string Content, Encoding Encoding)> ReadTextWithEncodingAsync(
        string path, CancellationToken cancellationToken)
    {
        await using FileStream stream = new(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite,
            AppConstants.FILE_STREAM_BUFFER_BYTES,
            FileOptions.Asynchronous);

        using StreamReader reader = new(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);

        var content = await reader.ReadToEndAsync(cancellationToken);

        // CurrentEncoding is only correct once something has been read, which is why it is taken
        // after ReadToEndAsync rather than before.
        return (content, reader.CurrentEncoding);
    }

    public Task<string?> SaveUnsavedCopyAsync(Guid id, string content, CancellationToken cancellationToken = default)
    {
        var stamp = DateTime.Now.ToString(CONFLICT_TIMESTAMP_FORMAT, CultureInfo.InvariantCulture);
        return WriteConflictFileAsync(id, content, stamp, UNSAVED_COPY_SUFFIX, cancellationToken);
    }

    /// <summary>
    /// Writes a losing autosave buffer to <c>conflicts/</c> and returns the path, or null when
    /// even that failed.
    /// </summary>
    /// <remarks>
    /// A file rather than a "keep yours or theirs?" prompt, because the right answer is almost always "keep both". A
    /// failure is logged and swallowed: this is already the recovery path.
    /// </remarks>
    private async Task<string?> WriteConflictFileAsync(
        Guid id, string content, string stamp, string suffix, CancellationToken cancellationToken)
    {
        var fileName = $"{id:N}-{stamp}{suffix}{CONFLICT_FILE_EXTENSION}";
        var path = Path.Combine(paths.ConflictsDirectory, fileName);

        try
        {
            Directory.CreateDirectory(paths.ConflictsDirectory);
            await File.WriteAllTextAsync(path, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), cancellationToken);

            return path;
        }
        catch (Exception ex) when (ExceptionFilters.IsFileAccessFailure(ex))
        {
            log.Error($"NoteService - the conflicting buffer could not be written - NoteId={id} Path={path}", ex);
            return null;
        }
    }
}
