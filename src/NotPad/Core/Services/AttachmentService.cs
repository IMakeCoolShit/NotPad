using System.Globalization;
using NotPad.Core.Data;
using NotPad.Core.Imaging;
using NotPad.Core.Models;
using NotPad.Core.Recording;
using NotPad.Core.Storage;

namespace NotPad.Core.Services;

/// <summary>Attachment use cases: add, import, rename, delete, and the startup reconciliation.</summary>
/// <remarks>
/// <para>
/// Every add follows the same shape and the order is load-bearing: generate a machine name,
/// write the bytes atomically, and only then insert the row. Nothing here ever derives a file
/// name from user input, so the path-traversal guard in the file store is defending against a
/// tampered database rather than against this class.
/// </para>
/// <para>
/// <b>What happens when the row fails is the part to read.</b> Deleting the bytes on any failure
/// was wrong for the case that matters most: a recording's bytes are the only copy of something
/// that cannot be made again — the bug it captured has already happened — and the failures that
/// reach here include a transient lock from a second instance, which the rest of the application
/// treats as "retry", not "destroy". Bytes are now kept whenever the row could still exist later,
/// and always for a recording.
/// </para>
/// </remarks>
internal sealed class AttachmentService(
    IAttachmentRepository attachmentRepository,
    INoteRepository noteRepository,
    IAttachmentFileStore fileStore,
    IAppPaths paths,
    ILogSink log) : IAttachmentService
{
    public Task<IReadOnlyList<Attachment>> ListAsync(Guid noteId, CancellationToken cancellationToken = default) =>
        attachmentRepository.ListForNoteAsync(noteId, cancellationToken);

    public async Task<Attachment> AddImageAsync(
        Guid noteId, string displayName, ReadOnlyMemory<byte> imageBytes, CancellationToken cancellationToken = default)
    {
        // The clipboard is not a trusted input on a desktop: any process running as the same user
        // can put an arbitrarily large bitmap on it, and Ctrl+Shift+V is all it takes to store it.
        if (imageBytes.Length > AppConstants.MAX_IMPORT_BYTES)
        {
            throw new InvalidOperationException(
                $"That image is {FormatMegabytes(imageBytes.Length)} MB and the limit is "
                + $"{FormatMegabytes(AppConstants.MAX_IMPORT_BYTES)} MB.");
        }

        var probe = ImageProbe.Probe(imageBytes.Span);

        if (!probe.IsRecognised)
        {
            throw new InvalidOperationException(
                "Those bytes are not a PNG, JPEG, GIF, BMP or WebP image, so there is nothing to attach.");
        }

        EnsureWithinPixelCeiling(probe, "That image");

        var attachmentId = Guid.NewGuid();
        var fileName = FileNameSanitizer.CreateStoredName(attachmentId, ImageProbe.GetExtension(probe.Format));

        var byteSize = await fileStore.WriteAsync(fileName, imageBytes, cancellationToken);

        return await InsertAsync(
            new Attachment
            {
                Id = attachmentId,
                NoteId = noteId,
                Kind = AttachmentKind.Image,
                DisplayName = BuildDisplayName(displayName, ImageProbe.GetExtension(probe.Format)),
                FileName = fileName,
                ContentType = ImageProbe.GetContentType(probe.Format),
                ByteSize = byteSize,
                Width = probe.HasDimensions ? probe.Width : null,
                Height = probe.HasDimensions ? probe.Height : null,
                CreatedUtc = DateTime.UtcNow
            },
            cancellationToken);
    }

    public async Task<Attachment> ImportFileAsync(Guid noteId, string sourcePath, CancellationToken cancellationToken = default)
    {
        FileInfo info = new(sourcePath);

        if (!info.Exists)
        {
            throw new FileNotFoundException($"There is no file at {sourcePath}.", sourcePath);
        }

        if (info.Length <= 0)
        {
            throw new InvalidOperationException("That file is empty, so there is nothing to attach.");
        }

        if (info.Length > AppConstants.MAX_IMPORT_BYTES)
        {
            throw new InvalidOperationException(
                $"That file is {FormatMegabytes(info.Length)} MB and the limit is {FormatMegabytes(AppConstants.MAX_IMPORT_BYTES)} MB.");
        }

        var extension = Path.GetExtension(sourcePath);

        if (string.Equals(extension, AppConstants.RECORDING_EXTENSION, StringComparison.OrdinalIgnoreCase))
        {
            return await ImportRecordingAsync(noteId, sourcePath, info.Length, cancellationToken);
        }

        if (AppConstants.AllowedImageExtensions.Contains(extension) || extension.Length == 0 && (await ProbeFileAsync(sourcePath, cancellationToken)).IsRecognised)
        {
            return await ImportImageAsync(noteId, sourcePath, info.Length, extension, cancellationToken);
        }

        return await ImportGenericFileAsync(noteId, sourcePath, info.Length, extension, cancellationToken);
    }

    public async Task<Attachment> LinkFileAsync(Guid noteId, string sourcePath, CancellationToken cancellationToken = default)
    {
        var fullPath = Path.GetFullPath(sourcePath);
        FileInfo info = new(fullPath);

        if (!info.Exists)
        {
            throw new FileNotFoundException($"There is no file at {sourcePath}.", sourcePath);
        }

        var extension = Path.GetExtension(fullPath);
        var isRecording = string.Equals(extension, AppConstants.RECORDING_EXTENSION, StringComparison.OrdinalIgnoreCase);
        var isImage = AppConstants.AllowedImageExtensions.Contains(extension);
        var kind = isRecording ? AttachmentKind.Recording : isImage ? AttachmentKind.Image : AttachmentKind.File;

        var normalised = extension.ToLowerInvariant();
        var storedExtension = FileNameSanitizer.IsStorableExtension(normalised) && normalised.AsSpan(1).ToArray().All(char.IsAsciiLetterOrDigit)
            ? normalised
            : AppConstants.GENERIC_FILE_EXTENSION;

        var attachmentId = Guid.NewGuid();

        return await InsertAsync(
            new Attachment
            {
                Id = attachmentId,
                NoteId = noteId,
                Kind = kind,
                DisplayName = BuildDisplayName(Path.GetFileName(fullPath), storedExtension),
                FileName = FileNameSanitizer.CreateStoredName(attachmentId, storedExtension),
                ContentType = isImage
                    ? ImageProbe.GetContentType(FormatForExtension(extension))
                    : isRecording ? AppConstants.RECORDING_CONTENT_TYPE : AppConstants.GENERIC_FILE_CONTENT_TYPE,
                ByteSize = info.Length,
                CreatedUtc = DateTime.UtcNow,
                LinkedPath = fullPath
            },
            cancellationToken);
    }

    /// <summary>The format an allowed image extension names. Linking trusts the name; nothing is decoded.</summary>
    private static ProbedImageFormat FormatForExtension(string extension)
    {
        foreach (var format in Enum.GetValues<ProbedImageFormat>())
        {
            if (format != ProbedImageFormat.Unknown && ImageProbe.MatchesExtension(format, extension))
            {
                return format;
            }
        }

        return ProbedImageFormat.Unknown;
    }

    /// <summary>Keeps any other file with the note, byte for byte, under a non-executable stored name.</summary>
    private async Task<Attachment> ImportGenericFileAsync(
        Guid noteId, string sourcePath, long byteSize, string extension, CancellationToken cancellationToken)
    {
        var normalised = extension.ToLowerInvariant();
        var storedExtension = FileNameSanitizer.IsStorableExtension(normalised) && normalised.AsSpan(1).ToArray().All(char.IsAsciiLetterOrDigit)
            ? normalised
            : AppConstants.GENERIC_FILE_EXTENSION;

        var attachmentId = Guid.NewGuid();
        var fileName = FileNameSanitizer.CreateStoredName(attachmentId, storedExtension);
        var storedSize = await fileStore.ImportAsync(sourcePath, fileName, cancellationToken);

        return await InsertAsync(
            new Attachment
            {
                Id = attachmentId,
                NoteId = noteId,
                Kind = AttachmentKind.File,
                DisplayName = BuildDisplayName(Path.GetFileName(sourcePath), storedExtension),
                FileName = fileName,
                ContentType = AppConstants.GENERIC_FILE_CONTENT_TYPE,
                ByteSize = storedSize > 0 ? storedSize : byteSize,
                CreatedUtc = DateTime.UtcNow
            },
            cancellationToken);
    }

    public async Task<Attachment> AddRecordingAsync(
        Guid noteId, string displayName, RecordingResult result, CancellationToken cancellationToken = default)
    {
        if (!result.IsCommitted)
        {
            throw new InvalidOperationException(
                result.Outcome == RecordingOutcome.DiscardedEmpty
                    ? "That recording captured no frames, so there is nothing to attach."
                    : "That recording was stopped before anything was kept, so there is nothing to attach.");
        }

        if (!fileStore.Exists(result.FileName))
        {
            throw new InvalidOperationException($"The recording file is missing: {result.FileName}");
        }

        // The note id was captured when recording started, which may have been ten minutes ago.
        // With foreign_keys = ON a deleted parent turns the insert into a constraint violation,
        // and the user would be told "something went wrong" about a recording they cannot repeat.
        if (!await noteRepository.ExistsAsync(noteId, cancellationToken))
        {
            log.Warn($"AttachmentService - recording kept, its note is gone - NoteId={noteId} FileName={result.FileName}");

            throw new InvalidOperationException(
                $"The note this recording belongs to was deleted while it was running. The recording is safe in "
                + $"{Path.Combine(AppConstants.ATTACHMENTS_DIRECTORY_NAME, result.FileName)} and can be attached to "
                + "another note with Capture > Import File.");
        }

        // The bytes were committed by the recording session, so the id has to be derived from the
        // name the session already chose rather than generated fresh.
        var attachmentId = ParseIdFromStoredName(result.FileName);
        var isMp4 = result.FileName.EndsWith(AppConstants.MP4_EXTENSION, StringComparison.OrdinalIgnoreCase);

        return await InsertAsync(
            new Attachment
            {
                Id = attachmentId,
                NoteId = noteId,
                Kind = isMp4 ? AttachmentKind.File : AttachmentKind.Recording,
                DisplayName = BuildDisplayName(displayName, isMp4 ? AppConstants.MP4_EXTENSION : AppConstants.RECORDING_EXTENSION),
                FileName = result.FileName,
                ContentType = isMp4 ? AppConstants.MP4_CONTENT_TYPE : AppConstants.RECORDING_CONTENT_TYPE,
                ByteSize = result.ByteSize,
                Width = result.Width,
                Height = result.Height,
                DurationMs = Math.Max(0, result.DurationMs),
                CreatedUtc = DateTime.UtcNow
            },
            cancellationToken);
    }

    public Task RenameAsync(Guid attachmentId, string displayName, CancellationToken cancellationToken = default)
    {
        var trimmed = displayName.Trim();

        if (trimmed.Length == 0)
        {
            throw new ArgumentException("An attachment name cannot be blank.", nameof(displayName));
        }

        if (trimmed.Length > AppConstants.MAX_TITLE_LENGTH)
        {
            trimmed = trimmed.Substring(0, AppConstants.MAX_TITLE_LENGTH);
        }

        return attachmentRepository.RenameAsync(attachmentId, trimmed, cancellationToken);
    }

    public async Task DeleteAsync(Guid attachmentId, CancellationToken cancellationToken = default)
    {
        var attachment = await attachmentRepository.GetAsync(attachmentId, cancellationToken);

        if (attachment == null)
        {
            return;
        }

        // Same ordering as deleting a note, for the same reason: the row goes first, so a crash
        // before the file is removed leaves a harmless orphan rather than a row with no bytes.
        await attachmentRepository.DeleteAsync(attachmentId, cancellationToken);

        TryDeleteFile(attachment.FileName);
        TryDeleteThumbnail(attachmentId);
        TryDeleteOriginals(attachmentId);

        log.Info($"AttachmentService - deleted - AttachmentId={attachmentId} FileName={attachment.FileName}");
    }

    public async Task<Attachment> ReplaceImageAsync(Guid attachmentId, ReadOnlyMemory<byte> imageBytes, CancellationToken cancellationToken = default)
    {
        var attachment = await attachmentRepository.GetAsync(attachmentId, cancellationToken)
            ?? throw new InvalidOperationException("That attachment no longer exists.");

        if (attachment.Kind != AttachmentKind.Image)
        {
            throw new InvalidOperationException("Only images can be marked up.");
        }

        var probe = ImageProbe.Probe(imageBytes.Span);
        if (!probe.IsRecognised)
        {
            throw new InvalidOperationException("The edited picture could not be encoded.");
        }

        EnsureWithinPixelCeiling(probe, "The edited picture");

        // A linked file is the user's own, at their path, and stays exactly as it is: the edit
        // becomes a stored copy and the row stops pointing at the link. A stored file is copied
        // aside once, before its bytes change for the first time.
        if (attachment.LinkedPath == null)
        {
            fileStore.PreserveOriginal(attachment.FileName);
        }

        return await WriteImageAsync(attachment, imageBytes, probe, cancellationToken);
    }

    public async Task<Attachment> RestoreOriginalImageAsync(Guid attachmentId, CancellationToken cancellationToken = default)
    {
        var attachment = await attachmentRepository.GetAsync(attachmentId, cancellationToken)
            ?? throw new InvalidOperationException("That attachment no longer exists.");

        var originalName = fileStore.FindOriginalFileName(attachmentId)
            ?? throw new InvalidOperationException("There is no original to go back to.");

        byte[] bytes;
        using (var stream = fileStore.OpenReadOriginal(originalName))
        using (MemoryStream buffer = new())
        {
            await stream.CopyToAsync(buffer, cancellationToken);
            bytes = buffer.ToArray();
        }

        var probe = ImageProbe.Probe(bytes);
        if (!probe.IsRecognised)
        {
            throw new InvalidOperationException("The original file is not a readable picture.");
        }

        var restored = await WriteImageAsync(attachment, bytes, probe, cancellationToken);
        fileStore.DeleteOriginals(attachmentId);
        log.Info($"AttachmentService - restored original - AttachmentId={attachmentId}");
        return restored;
    }

    public bool HasOriginalImage(Attachment attachment) =>
        attachment.Kind == AttachmentKind.Image && fileStore.FindOriginalFileName(attachment.Id) != null;

    /// <summary>Writes new bytes for an existing row: a fresh stored name when the format changed, the same one otherwise.</summary>
    private async Task<Attachment> WriteImageAsync(
        Attachment attachment, ReadOnlyMemory<byte> imageBytes, ImageProbeResult probe, CancellationToken cancellationToken)
    {
        var extension = ImageProbe.GetExtension(probe.Format);
        var fileName = FileNameSanitizer.CreateStoredName(attachment.Id, extension);
        var byteSize = await fileStore.WriteAsync(fileName, imageBytes, cancellationToken);

        await attachmentRepository.UpdateImageAsync(
            attachment.Id,
            fileName,
            ImageProbe.GetContentType(probe.Format),
            byteSize,
            probe.HasDimensions ? probe.Width : null,
            probe.HasDimensions ? probe.Height : null,
            cancellationToken);

        // The row now points at the new name; a stored file under the old name is an orphan.
        if (attachment.LinkedPath == null && !string.Equals(attachment.FileName, fileName, StringComparison.Ordinal))
        {
            TryDeleteFile(attachment.FileName);
        }

        TryDeleteThumbnail(attachment.Id);
        log.Info($"AttachmentService - image replaced - AttachmentId={attachment.Id} FileName={fileName} Bytes={byteSize}");

        return await attachmentRepository.GetAsync(attachment.Id, cancellationToken)
            ?? throw new InvalidOperationException("The attachment vanished while it was being written.");
    }

    public async Task<int> SweepOrphansAsync(CancellationToken cancellationToken = default)
    {
        var keep = await attachmentRepository.ListAllFileNamesAsync(cancellationToken);

        // The file work is enumeration, stats and moves — real syscalls against a folder that can
        // hold thousands of files — and it used to run on the UI thread while the window was
        // already on screen and unresponsive.
        return await Task.Run(
            () =>
            {
                var quarantined = fileStore.SweepOrphans(keep);
                var purged = fileStore.PurgeExpiredQuarantine();
                var thumbnails = fileStore.SweepThumbnails(BuildThumbnailKeepSet(keep));

                if (quarantined > 0 || purged > 0 || thumbnails > 0)
                {
                    log.Info(
                        $"AttachmentService - reconciled storage - Quarantined={quarantined.ToString(CultureInfo.InvariantCulture)} "
                        + $"PurgedFromQuarantine={purged.ToString(CultureInfo.InvariantCulture)} "
                        + $"ThumbnailsRemoved={thumbnails.ToString(CultureInfo.InvariantCulture)}");
                }

                return quarantined;
            },
            cancellationToken);
    }

    /// <summary>
    /// The thumbnail names that must survive: one per stored attachment, keyed on its id.
    /// </summary>
    /// <remarks>
    /// A thumbnail is named <c>{attachmentId:N}.png</c> and a stored attachment is named
    /// <c>{attachmentId:N}{ext}</c>, so the keep-set is the same stems with a different extension.
    /// That avoids a second query for ids the keep-set already implies.
    /// </remarks>
    private static IReadOnlySet<string> BuildThumbnailKeepSet(IReadOnlySet<string> storedFileNames)
    {
        HashSet<string> names = new(StringComparer.Ordinal);

        foreach (var storedFileName in storedFileNames)
        {
            names.Add(Path.GetFileNameWithoutExtension(storedFileName) + AppConstants.PNG_EXTENSION);
        }

        return names;
    }

    private static string BuildDisplayName(string? requested, string extension)
    {
        if (!string.IsNullOrWhiteSpace(requested))
        {
            var trimmed = requested.Trim();

            return trimmed.Length <= AppConstants.MAX_TITLE_LENGTH
                ? trimmed
                : trimmed.Substring(0, AppConstants.MAX_TITLE_LENGTH);
        }

        var stamp = DateTime.Now.ToString("yyyy-MM-dd HH-mm-ss", CultureInfo.InvariantCulture);

        return extension == AppConstants.RECORDING_EXTENSION
            ? $"Recording {stamp}"
            : $"Image {stamp}";
    }

    private static string FormatMegabytes(long bytes) =>
        (bytes / (1024d * 1024d)).ToString("0.#", CultureInfo.InvariantCulture);

    /// <summary>
    /// Refuses an image whose declared pixel count is a decompression bomb, before a single byte
    /// is copied into the data folder.
    /// </summary>
    /// <remarks>
    /// The probe already reads the dimensions and used to throw them away. A PNG declaring
    /// 20000 x 20000 of all-zero image data is under a hundred kilobytes on disk, so it passes the
    /// byte cap, the magic-byte sniff and the extension check, and then asks the decoder for
    /// 1.6 GB the moment its thumbnail is rendered. Rejecting it here is cheaper than rejecting it
    /// in the codec, and this is the only place that can do so before the file is stored.
    /// </remarks>
    private static void EnsureWithinPixelCeiling(ImageProbeResult probe, string subject)
    {
        if (probe.ExceedsPixelCeiling)
        {
            throw new InvalidOperationException(
                $"{subject} is {probe.Width.ToString(CultureInfo.InvariantCulture)}x{probe.Height.ToString(CultureInfo.InvariantCulture)}, "
                + $"which is larger than {AppConstants.APP_NAME} will decode.");
        }
    }

    /// <summary>
    /// Recovers the attachment id from a stored file name, which is always <c>{guid:N}{ext}</c>.
    /// </summary>
    /// <remarks>
    /// Falls back to a fresh id rather than throwing. A mismatch would only mean the thumbnail
    /// for that one recording is cached under a different key, which is not worth discarding a
    /// recording the user just spent a minute making.
    /// </remarks>
    private static Guid ParseIdFromStoredName(string fileName)
    {
        var stem = Path.GetFileNameWithoutExtension(fileName);

        return Guid.TryParseExact(stem, "N", out var id) ? id : Guid.NewGuid();
    }

    /// <summary>Reads only the leading bytes needed to identify a file. Never decodes it.</summary>
    private static async Task<ImageProbeResult> ProbeFileAsync(string sourcePath, CancellationToken cancellationToken)
    {
        await using FileStream stream = new(
            sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read, AppConstants.IMAGE_PROBE_BYTES, FileOptions.Asynchronous);

        var header = new byte[AppConstants.IMAGE_PROBE_BYTES];
        var read = await stream.ReadAtLeastAsync(header, AppConstants.IMAGE_PROBE_BYTES, throwOnEndOfStream: false, cancellationToken);

        return ImageProbe.Probe(header.AsSpan(0, read));
    }

    private async Task<Attachment> ImportImageAsync(
        Guid noteId, string sourcePath, long byteSize, string extension, CancellationToken cancellationToken)
    {
        var probe = await ProbeFileAsync(sourcePath, cancellationToken);

        if (!probe.IsRecognised)
        {
            throw new InvalidOperationException(
                $"{Path.GetFileName(sourcePath)} is not a PNG, JPEG, GIF, BMP or WebP image.");
        }

        if (extension.Length == 0)
        {
            // The stored name is machine-generated from the probed format anyway, so an
            // extensionless file is perfectly importable. Refusing it with "is named as  but its
            // contents are Png" was a sentence about nothing.
            log.Info($"AttachmentService - importing an extensionless file as {probe.Format} - Path={Path.GetFileName(sourcePath)}");
        }
        else if (!ImageProbe.MatchesExtension(probe.Format, extension))
        {
            // The name says one thing and the bytes say another. Refusing is the point: this is
            // how a renamed executable is stopped before it can be stored and shell-opened.
            throw new InvalidOperationException(
                $"{Path.GetFileName(sourcePath)} is named as {extension} but its contents are {probe.Format}, so it was not attached.");
        }

        EnsureWithinPixelCeiling(probe, Path.GetFileName(sourcePath));

        var attachmentId = Guid.NewGuid();
        var fileName = FileNameSanitizer.CreateStoredName(attachmentId, ImageProbe.GetExtension(probe.Format));
        var storedSize = await fileStore.ImportAsync(sourcePath, fileName, cancellationToken);

        return await InsertAsync(
            new Attachment
            {
                Id = attachmentId,
                NoteId = noteId,
                Kind = AttachmentKind.Image,
                DisplayName = BuildDisplayName(Path.GetFileName(sourcePath), ImageProbe.GetExtension(probe.Format)),
                FileName = fileName,
                ContentType = ImageProbe.GetContentType(probe.Format),
                ByteSize = storedSize > 0 ? storedSize : byteSize,
                Width = probe.HasDimensions ? probe.Width : null,
                Height = probe.HasDimensions ? probe.Height : null,
                CreatedUtc = DateTime.UtcNow
            },
            cancellationToken);
    }

    private async Task<Attachment> ImportRecordingAsync(
        Guid noteId, string sourcePath, long byteSize, CancellationToken cancellationToken)
    {
        RecordingMetadata metadata;

        try
        {
            // Header and trailer only. Opening a full reader here indexed every frame of a file
            // that can be hundreds of megabytes, on the thread the import loop runs on, to learn
            // three integers.
            metadata = RecordingReader.ReadMetadata(sourcePath);
        }
        catch (RecordingFormatException ex)
        {
            // Validated before anything is copied: a file that the player could not open must not
            // become an attachment that shows a broken tile forever.
            throw new InvalidOperationException(
                $"{Path.GetFileName(sourcePath)} is not a readable NotPad recording. ({ex.Message})", ex);
        }

        var attachmentId = Guid.NewGuid();
        var fileName = FileNameSanitizer.CreateStoredName(attachmentId, AppConstants.RECORDING_EXTENSION);
        var storedSize = await fileStore.ImportAsync(sourcePath, fileName, cancellationToken);

        return await InsertAsync(
            new Attachment
            {
                Id = attachmentId,
                NoteId = noteId,
                Kind = AttachmentKind.Recording,
                DisplayName = BuildDisplayName(Path.GetFileName(sourcePath), AppConstants.RECORDING_EXTENSION),
                FileName = fileName,
                ContentType = AppConstants.RECORDING_CONTENT_TYPE,
                ByteSize = storedSize > 0 ? storedSize : byteSize,
                Width = metadata.Width,
                Height = metadata.Height,
                DurationMs = metadata.DurationMs,
                CreatedUtc = DateTime.UtcNow
            },
            cancellationToken);
    }

    /// <summary>Writes the row. The bytes are already on disk by now.</summary>
    /// <remarks>
    /// <para>
    /// <b>The bytes are kept whenever the row could still be created later.</b> A lock from a
    /// second instance and a full disk are both transient, and the design's stated policy for the
    /// first of them elsewhere is to retry — so deleting the user's screenshot because of one
    /// would be the application contradicting itself. A kept file becomes an orphan, and an orphan
    /// is now quarantined rather than deleted, so the worst case is recoverable.
    /// </para>
    /// <para>
    /// <b>A recording's bytes are never deleted, whatever the failure.</b> They are the only copy
    /// of something that cannot be captured again.
    /// </para>
    /// </remarks>
    private async Task<Attachment> InsertAsync(Attachment attachment, CancellationToken cancellationToken)
    {
        try
        {
            await attachmentRepository.InsertAsync(attachment, cancellationToken);
        }
        catch (DataStoreException ex) when (ex.Failure is DataStoreFailure.Locked or DataStoreFailure.DiskFull)
        {
            log.Warn(
                $"AttachmentService - row insert failed, bytes kept - FileName={attachment.FileName} "
                + $"Kind={attachment.Kind} Failure={ex.Failure}");
            throw;
        }
        catch (Exception ex)
        {
            if (attachment.Kind == AttachmentKind.Recording)
            {
                log.Error(
                    $"AttachmentService - recording kept despite a failed insert - FileName={attachment.FileName}", ex);
                throw;
            }

            // A copy of something that still exists elsewhere, and a row that can never be
            // created. Removing the bytes keeps the folder clean, and the original failure still
            // reaches the caller.
            log.Error($"AttachmentService - row insert failed, bytes removed - FileName={attachment.FileName}", ex);
            if (attachment.LinkedPath == null)
            {
                TryDeleteFile(attachment.FileName);
            }

            throw;
        }

        log.Info(
            $"AttachmentService - added - AttachmentId={attachment.Id} NoteId={attachment.NoteId} "
            + $"Kind={attachment.Kind} Bytes={attachment.ByteSize.ToString(CultureInfo.InvariantCulture)}");

        return attachment;
    }

    private void TryDeleteFile(string fileName)
    {
        try
        {
            fileStore.Delete(fileName);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            log.Warn($"AttachmentService - attachment file left behind - FileName={fileName} Error={ex.GetType().Name}");
        }
    }

    private void TryDeleteOriginals(Guid attachmentId)
    {
        try
        {
            fileStore.DeleteOriginals(attachmentId);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Nothing points at an original once its attachment is gone; a leftover costs disk
            // space and nothing else.
            log.Warn($"AttachmentService - original left behind - AttachmentId={attachmentId} Error={ex.GetType().Name}");
        }
    }

    private void TryDeleteThumbnail(Guid attachmentId)
    {
        try
        {
            File.Delete(paths.GetThumbnailPath(attachmentId));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log.Warn($"AttachmentService - thumbnail left behind - AttachmentId={attachmentId} Error={ex.GetType().Name}");
        }
    }
}
