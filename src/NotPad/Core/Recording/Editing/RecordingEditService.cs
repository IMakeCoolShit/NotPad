using System.Globalization;
using NotPad.Core.Models;
using NotPad.Core.Services;
using NotPad.Core.Storage;

namespace NotPad.Core.Recording.Editing;

/// <inheritdoc cref="IRecordingEditService"/>
/// <remarks>
/// A .nxrec is cut by copying frames into a staging write, an MP4 by ffmpeg writing a staging path; either way the
/// bytes are committed under a fresh id before the row is added, so a failure or cancel never leaves a row without a
/// file nor a file in <c>attachments/</c> without a row.
/// </remarks>
internal sealed class RecordingEditService(
    IAttachmentFileStore fileStore,
    IAttachmentService attachments,
    Mp4Cutter mp4Cutter,
    Func<string?> findFfmpeg,
    ILogSink log) : IRecordingEditService
{
    internal const string SOURCE_MISSING_MESSAGE = "The original recording's file is gone, so there is nothing to cut.";
    internal const string NO_FFMPEG_MESSAGE = "Cutting a video needs ffmpeg, which was not found.";
    internal const string NOT_EDITABLE_MESSAGE = "Only recordings and MP4 videos can be cut.";
    internal const string NO_FRAMES_MESSAGE = "This recording has no pictures to show or cut.";
    internal const string FRAME_NOT_SAVED_MESSAGE = "The picture could not be saved: ";
    private const string EDITED_SUFFIX = "edited";

    private readonly EditedNameReservations _names = new();

    /// <summary>True for the kinds the editor opens: a .nxrec recording, or an MP4 video.</summary>
    internal static bool IsEditableKind(Attachment attachment) => IsNxrec(attachment) || IsMp4(attachment);

    /// <summary>True when opening or saving this attachment runs ffmpeg (an MP4); a .nxrec needs none.</summary>
    internal static bool NeedsFfmpeg(Attachment attachment) => IsMp4(attachment);

    public EditedNameReservation ReserveEditedName(string originalDisplayName, IReadOnlyCollection<string> existingNames) =>
        _names.Reserve(originalDisplayName, existingNames);

    public async Task<IVideoFrameSource> OpenPreviewAsync(Attachment attachment, CancellationToken cancellationToken)
    {
        var sourcePath = RequireSourcePath(attachment);
        if (IsNxrec(attachment))
        {
            var reader = await Task.Run(() => RecordingReader.OpenFile(sourcePath), cancellationToken).ConfigureAwait(false);
            return new NxrecFrameSource(reader);
        }

        if (!IsMp4(attachment))
        {
            throw new RecordingEditException(NOT_EDITABLE_MESSAGE);
        }

        var ffmpeg = findFfmpeg() ?? throw new RecordingEditException(NO_FFMPEG_MESSAGE);
        return await Mp4FrameSource.OpenAsync(ffmpeg, sourcePath, log, cancellationToken).ConfigureAwait(false);
    }

    public Task<Attachment> SaveAsync(
        Attachment source,
        EditDecisionList edits,
        VideoSaveOptions options,
        Guid noteId,
        string displayName,
        IProgress<double>? progress,
        CancellationToken cancellationToken)
    {
        if (edits.WhyNotSavable is { } reason)
        {
            throw new RecordingEditException(reason);
        }

        var sourcePath = RequireSourcePath(source);
        if (IsNxrec(source))
        {
            return SaveNxrecAsync(source, sourcePath, edits, noteId, displayName, progress, cancellationToken);
        }

        return IsMp4(source)
            ? SaveMp4Async(new Mp4Save(source, sourcePath, edits, options, noteId, displayName), progress, cancellationToken)
            : throw new RecordingEditException(NOT_EDITABLE_MESSAGE);
    }

    /// <summary>
    /// "<c>{name} (edited)</c>", then "<c>(edited 2)</c>", "<c>(edited 3)</c>"… the first no name in
    /// <paramref name="existingNames"/> has. A recording or MP4 extension on the original stays at the end.
    /// </summary>
    /// <remarks>
    /// A long original is shortened before the suffix goes on, never after: the stored name is cut to the title limit,
    /// and cutting the suffix off would give every edit of a long-named recording the same name.
    /// </remarks>
    internal static string EditedName(string originalDisplayName, IReadOnlyCollection<string> existingNames)
    {
        var trimmed = originalDisplayName.Trim();
        var extension = Path.GetExtension(trimmed);
        var keepsExtension = extension.Equals(AppConstants.RECORDING_EXTENSION, StringComparison.OrdinalIgnoreCase)
            || extension.Equals(AppConstants.MP4_EXTENSION, StringComparison.OrdinalIgnoreCase);
        var stem = keepsExtension ? trimmed[..^extension.Length] : trimmed;
        var tail = keepsExtension ? extension : string.Empty;

        HashSet<string> taken = new(existingNames, StringComparer.Ordinal);
        var candidate = Fit(stem, $" ({EDITED_SUFFIX}){tail}");
        for (var number = 2; taken.Contains(candidate); number++)
        {
            candidate = Fit(stem, $" ({EDITED_SUFFIX} {number.ToString(CultureInfo.InvariantCulture)}){tail}");
        }

        return candidate;
    }

    private static string Fit(string stem, string suffix) =>
        stem[..Math.Min(stem.Length, Math.Max(0, AppConstants.MAX_TITLE_LENGTH - suffix.Length))].TrimEnd() + suffix;

    private static bool IsNxrec(Attachment attachment) => attachment.Kind == AttachmentKind.Recording;

    /// <remarks>
    /// An MP4 imported before imports named its type was kept as a plain file; its stored <c>.mp4</c> name still says
    /// what it is, so it can be edited too.
    /// </remarks>
    private static bool IsMp4(Attachment attachment) =>
        string.Equals(attachment.ContentType, AppConstants.MP4_CONTENT_TYPE, StringComparison.OrdinalIgnoreCase)
        || (attachment.Kind == AttachmentKind.File && attachment.LinkedPath == null
            && attachment.FileName?.EndsWith(AppConstants.MP4_EXTENSION, StringComparison.OrdinalIgnoreCase) == true);

    private string RequireSourcePath(Attachment attachment) =>
        AttachmentLocator.Exists(fileStore, attachment)
            ? AttachmentLocator.GetPath(fileStore, attachment)
            : throw new RecordingEditException(SOURCE_MISSING_MESSAGE);

    private async Task<Attachment> SaveNxrecAsync(
        Attachment source,
        string sourcePath,
        EditDecisionList edits,
        Guid noteId,
        string displayName,
        IProgress<double>? progress,
        CancellationToken cancellationToken)
    {
        var storedName = FileNameSanitizer.CreateStoredName(Guid.NewGuid(), AppConstants.RECORDING_EXTENSION);
        NxrecCutResult cut;
        long byteSize;

        // Disposing an uncommitted write aborts it, so a throw or cancel anywhere before the commit deletes the staging file.
        await using (var staging = fileStore.BeginWrite(storedName))
        {
            cut = await Task.Run(
                () =>
                {
                    using var reader = RecordingReader.OpenFile(sourcePath);
                    return NxrecCutter.Cut(reader, edits, staging.Stream, progress, cancellationToken);
                },
                cancellationToken).ConfigureAwait(false);

            byteSize = await staging.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        log.Info(
            $"RecordingEditService - Saved - SourceId={source.Id} FileName={storedName} Frames={cut.FrameCount} DurationMs={cut.DurationMs} "
            + $"Hidden={edits.Looks.Hidden.Count} Cropped={edits.Looks.Crop != null} Captions={edits.Looks.Captions.Count}");
        return await AddRowAsync(noteId, displayName, storedName, byteSize, cut.Width, cut.Height, cut.FrameCount, cut.DurationMs).ConfigureAwait(false);
    }

    public async Task<Attachment> SaveFrameAsync(Guid noteId, string displayName, byte[] png, CancellationToken cancellationToken)
    {
        try
        {
            var saved = await attachments.AddImageAsync(noteId, displayName, png, cancellationToken).ConfigureAwait(false);
            log.Info($"RecordingEditService - Frame saved - Id={saved.Id} Bytes={saved.ByteSize}");
            return saved;
        }
        catch (Exception exception) when (ExceptionFilters.IsFileAccessFailure(exception))
        {
            log.Warn($"RecordingEditService - Frame not saved. Reason={exception.Message}");
            throw new RecordingEditException(FRAME_NOT_SAVED_MESSAGE + exception.Message, exception);
        }
    }

    private async Task<Attachment> SaveMp4Async(Mp4Save save, IProgress<double>? progress, CancellationToken cancellationToken)
    {
        var (source, sourcePath, edits, options, noteId, displayName) = save;
        var ffmpeg = findFfmpeg() ?? throw new RecordingEditException(NO_FFMPEG_MESSAGE);
        var stagingPath = fileStore.CreateStagingPath();
        var storedName = FileNameSanitizer.CreateStoredName(Guid.NewGuid(), AppConstants.MP4_EXTENSION);
        Mp4CutResult cut;
        long byteSize;
        try
        {
            cut = await mp4Cutter.CutAsync(ffmpeg, sourcePath, edits, options, stagingPath, progress, cancellationToken).ConfigureAwait(false);
            if (cut.Failure == Mp4CutFailure.Cancelled)
            {
                throw new OperationCanceledException(cancellationToken);
            }

            if (!cut.Succeeded)
            {
                throw new RecordingEditException(MessageFor(cut));
            }

            byteSize = await fileStore.CommitStagedFileAsync(stagingPath, storedName, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            TryDelete(stagingPath);
            throw;
        }

        var durationMs = (int)Math.Min(int.MaxValue, cut.DurationMs);
        log.Info($"RecordingEditService - Saved - SourceId={source.Id} FileName={storedName} Frames=0 DurationMs={durationMs}");
        return await AddRowAsync(noteId, displayName, storedName, byteSize, cut.Width, cut.Height, frameCount: 0, durationMs).ConfigureAwait(false);
    }

    /// <remarks>A save that got this far is not cancelled: the file is in place and wants its row.</remarks>
    private Task<Attachment> AddRowAsync(
        Guid noteId, string displayName, string storedName, long byteSize, int width, int height, int frameCount, int durationMs) =>
        attachments.AddRecordingAsync(
            noteId,
            displayName,
            new RecordingResult(
                FileName: storedName,
                ByteSize: byteSize,
                Width: width,
                Height: height,
                FrameCount: frameCount,
                DurationMs: durationMs,
                StoppedByCap: false,
                Outcome: RecordingOutcome.Committed),
            CancellationToken.None);

    private static string MessageFor(Mp4CutResult result) => result.Failure switch
    {
        Mp4CutFailure.NoFfmpeg => NO_FFMPEG_MESSAGE,
        Mp4CutFailure.NothingToSave => result.Detail ?? EditDecisionList.NOTHING_TO_SAVE_MESSAGE,
        Mp4CutFailure.TimedOut => "Cutting the video took too long and was stopped.",
        Mp4CutFailure.OutputInvalid => "ffmpeg wrote a video that does not match the cut, so it was not saved.",
        Mp4CutFailure.FileError => "The cut video could not be written: " + result.Detail,
        _ => string.IsNullOrWhiteSpace(result.Detail) ? "ffmpeg could not cut this video." : "ffmpeg could not cut this video: " + result.Detail
    };

    private void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception exception) when (ExceptionFilters.IsFileAccessFailure(exception))
        {
            log.Warn($"RecordingEditService - staging file left behind. Path={path} Reason={exception.Message}");
        }
    }
    /// <summary>What one MP4 save writes, and where it goes.</summary>
    private sealed record Mp4Save(
        Attachment Source, string SourcePath, EditDecisionList Edits, VideoSaveOptions Options, Guid NoteId, string DisplayName);
}
