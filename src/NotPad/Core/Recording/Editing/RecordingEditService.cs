using System.Globalization;
using NotPad.Core.Models;
using NotPad.Core.Services;
using NotPad.Core.Storage;

namespace NotPad.Core.Recording.Editing;

/// <summary>Saves an edit as a new attachment beside the original, which is never touched.</summary>
internal interface IRecordingEditService
{
    /// <summary>True when the attachment is a recording this build can edit (a .nxrec, or an MP4 with ffmpeg present).</summary>
    public bool CanEdit(Attachment attachment, bool ffmpegAvailable);

    /// <summary>Opens the attachment for the editor's preview. The caller disposes the result.</summary>
    /// <exception cref="InvalidOperationException">The file is gone, or an MP4 needs ffmpeg that is not there.</exception>
    public Task<IVideoFrameSource> OpenPreviewAsync(Attachment attachment, CancellationToken cancellationToken);

    /// <summary>Writes the edit, adds it to <paramref name="noteId"/> under <paramref name="displayName"/>, returns it.</summary>
    /// <exception cref="InvalidOperationException">Nothing to save, ffmpeg missing for an MP4, or ffmpeg failed (message is user-facing).</exception>
    /// <exception cref="OperationCanceledException">Cancelled; nothing is left behind.</exception>
    public Task<Attachment> SaveAsync(
        Attachment source,
        EditDecisionList edits,
        Guid noteId,
        string displayName,
        IProgress<double>? progress,
        CancellationToken cancellationToken);
}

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
    private const string EDITED_SUFFIX = "edited";

    public bool CanEdit(Attachment attachment, bool ffmpegAvailable) =>
        IsNxrec(attachment) || (IsMp4(attachment) && ffmpegAvailable);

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
            throw new InvalidOperationException(NOT_EDITABLE_MESSAGE);
        }

        var ffmpeg = findFfmpeg() ?? throw new InvalidOperationException(NO_FFMPEG_MESSAGE);
        return await Mp4FrameSource.OpenAsync(ffmpeg, sourcePath, log, cancellationToken).ConfigureAwait(false);
    }

    public Task<Attachment> SaveAsync(
        Attachment source,
        EditDecisionList edits,
        Guid noteId,
        string displayName,
        IProgress<double>? progress,
        CancellationToken cancellationToken)
    {
        var reason = edits.Validate();
        if (reason != null)
        {
            throw new InvalidOperationException(reason);
        }

        var sourcePath = RequireSourcePath(source);
        if (IsNxrec(source))
        {
            return SaveNxrecAsync(source, sourcePath, edits, noteId, displayName, progress, cancellationToken);
        }

        return IsMp4(source)
            ? SaveMp4Async(sourcePath, edits, noteId, displayName, progress, cancellationToken)
            : throw new InvalidOperationException(NOT_EDITABLE_MESSAGE);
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

    private static bool IsMp4(Attachment attachment) =>
        string.Equals(attachment.ContentType, AppConstants.MP4_CONTENT_TYPE, StringComparison.OrdinalIgnoreCase);

    private string RequireSourcePath(Attachment attachment) =>
        AttachmentLocator.Exists(fileStore, attachment)
            ? AttachmentLocator.GetPath(fileStore, attachment)
            : throw new InvalidOperationException(SOURCE_MISSING_MESSAGE);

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
        int width;
        int height;
        long byteSize;

        // Disposing an uncommitted write aborts it, so a throw or cancel anywhere before the commit deletes the staging file.
        await using (var staging = fileStore.BeginWrite(storedName))
        {
            (cut, width, height) = await Task.Run(
                () =>
                {
                    using var reader = RecordingReader.OpenFile(sourcePath);
                    var result = NxrecCutter.Cut(reader, edits, staging.Stream, progress, cancellationToken);
                    return (result, reader.Width, reader.Height);
                },
                cancellationToken).ConfigureAwait(false);

            byteSize = await staging.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        log.Info($"RecordingEditService - Saved - SourceId={source.Id} FileName={storedName} Frames={cut.FrameCount} DurationMs={cut.DurationMs}");

        // A save that got this far is not cancelled: the file is in place and wants its row.
        return await attachments.AddRecordingAsync(
            noteId,
            displayName,
            new RecordingResult(storedName, byteSize, width, height, cut.FrameCount, cut.DurationMs, false, RecordingOutcome.Committed),
            CancellationToken.None).ConfigureAwait(false);
    }

    private async Task<Attachment> SaveMp4Async(
        string sourcePath,
        EditDecisionList edits,
        Guid noteId,
        string displayName,
        IProgress<double>? progress,
        CancellationToken cancellationToken)
    {
        var ffmpeg = findFfmpeg() ?? throw new InvalidOperationException(NO_FFMPEG_MESSAGE);
        var stagingPath = fileStore.CreateStagingPath();
        var storedName = FileNameSanitizer.CreateStoredName(Guid.NewGuid(), AppConstants.MP4_EXTENSION);
        long byteSize;
        try
        {
            var result = await mp4Cutter.CutAsync(ffmpeg, sourcePath, edits, stagingPath, progress, cancellationToken).ConfigureAwait(false);
            if (result.Failure == Mp4CutFailure.Cancelled)
            {
                throw new OperationCanceledException(cancellationToken);
            }

            if (!result.Succeeded)
            {
                throw new InvalidOperationException(MessageFor(result));
            }

            byteSize = await fileStore.CommitStagedFileAsync(stagingPath, storedName, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            TryDelete(stagingPath);
            throw;
        }

        var size = await Mp4Probe.ProbeAsync(ffmpeg, fileStore.GetFullPath(storedName), log, CancellationToken.None).ConfigureAwait(false);
        var durationMs = (int)Math.Min(int.MaxValue, Mp4BoxInspector.Inspect(fileStore.GetFullPath(storedName)).DurationMs);
        log.Info($"RecordingEditService - Saved - FileName={storedName} DurationMs={durationMs}");

        // A save that got this far is not cancelled: the file is in place and wants its row.
        return await attachments.AddRecordingAsync(
            noteId,
            displayName,
            new RecordingResult(storedName, byteSize, size.Width ?? 0, size.Height ?? 0, 0, durationMs, false, RecordingOutcome.Committed),
            CancellationToken.None).ConfigureAwait(false);
    }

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
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            log.Warn($"RecordingEditService - staging file left behind. Path={path} Reason={exception.Message}");
        }
    }
}
