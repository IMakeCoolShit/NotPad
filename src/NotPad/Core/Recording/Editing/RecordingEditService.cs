using System.Globalization;
using NotPad.Core.Models;
using NotPad.Core.Recording.Editing.Sequence;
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
    ILogSink log,
    EditProjectStore? projects = null,
    Mp4Exporter? exporter = null) : IRecordingEditService
{
    internal const string SOURCE_MISSING_MESSAGE = "The original recording's file is gone, so there is nothing to cut.";
    internal const string NO_FFMPEG_MESSAGE = "Cutting a video needs ffmpeg, which was not found.";
    internal const string NOT_EDITABLE_MESSAGE = "Only recordings and MP4 videos can be cut.";
    internal const string NO_FRAMES_MESSAGE = "This recording has no pictures to show or cut.";
    internal const string FRAME_NOT_SAVED_MESSAGE = "The picture could not be saved: ";

    /// <summary>How far into a video or recording its tile's picture is taken from, or halfway in on a shorter one.</summary>

    private const long CLIP_THUMBNAIL_AT_MS = 1_000;
    private const string EDITED_SUFFIX = "edited";
    internal const string NO_CLIPS_MESSAGE = "Clips cannot be added here: there is nowhere to keep them.";
    private const string EXPORT_SUFFIX = ".export.mp4";

    private readonly EditedNameReservations _names = new();

    /// <summary>True for the kinds the editor opens: a .nxrec recording, or an MP4 video.</summary>
    internal static bool IsEditableKind(Attachment attachment) => IsNxrec(attachment) || IsMp4(attachment);

    /// <summary>True when opening or saving this attachment runs ffmpeg (an MP4); a .nxrec needs none.</summary>
    internal static bool NeedsFfmpeg(Attachment attachment) => IsMp4(attachment);

    public EditedNameReservation ReserveEditedName(string originalDisplayName, IReadOnlyCollection<string> existingNames) =>
        _names.Reserve(originalDisplayName, existingNames);

    public EditedNameReservation ReserveName(string wantedName, IReadOnlyCollection<string> existingNames) =>
        _names.ReserveAs(wantedName, existingNames);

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
        if (ClipReel.NeedsWorkingVideo(edits, IsNxrec(source)))
        {
            return SaveWithClipsAsync(new Mp4Save(source, sourcePath, edits, options, noteId, displayName), progress, cancellationToken);
        }

        if (IsNxrec(source))
        {
            return SaveNxrecAsync(source, sourcePath, edits, noteId, displayName, progress, cancellationToken);
        }

        return IsMp4(source)
            ? SaveMp4Async(new Mp4Save(source, sourcePath, edits, options, noteId, displayName), progress, cancellationToken)
            : throw new RecordingEditException(NOT_EDITABLE_MESSAGE);
    }

    public bool KeepsEdits => projects != null;

    public bool HasKeptEdit(Guid sourceId) => projects?.Has(sourceId) == true;

    public Task<EditDecisionList?> LoadKeptEditAsync(Attachment source, long recordingDurationMs, CancellationToken cancellationToken) =>
        projects?.LoadAsync(source.Id, recordingDurationMs, cancellationToken) ?? Task.FromResult<EditDecisionList?>(null);

    public Task<string?> LoadKeptExportNameAsync(Attachment source, CancellationToken cancellationToken) =>
        projects?.LoadExportNameAsync(source.Id, cancellationToken) ?? Task.FromResult<string?>(null);

    public Task<IReadOnlyList<SequenceTrackKind>> LoadKeptLockedTracksAsync(Attachment source, CancellationToken cancellationToken) =>
        projects?.LoadLockedTracksAsync(source.Id, cancellationToken) ?? Task.FromResult<IReadOnlyList<SequenceTrackKind>>([]);

    /// <remarks>An edit with nothing in it is not kept: the tile then has nothing to carry on with.</remarks>
    public Task KeepEditAsync(
        Attachment source, EditDecisionList edits, string? exportName, CancellationToken cancellationToken, IReadOnlyCollection<SequenceTrackKind>? lockedTracks = null)
    {
        if (projects == null)
        {
            return Task.CompletedTask;
        }

        if (!edits.HasChanges && edits.Markers.Count == 0)
        {
            if (projects.Has(source.Id))
            {
                projects.Forget(source.Id);
            }

            return Task.CompletedTask;
        }

        return projects.SaveAsync(source.Id, edits, cancellationToken, exportName, lockedTracks);
    }

    public void ForgetKeptEdit(Attachment source) => projects?.Forget(source.Id);

    public bool IsGuideSeen => projects?.IsGuideSeen == true;

    public void RememberGuideSeen() => projects?.RememberGuideSeen();

    public async Task<IReadOnlyList<ClipChoice>> ListClipChoicesAsync(Guid noteId, Guid exceptId, CancellationToken cancellationToken)
    {
        List<ClipChoice> choices = [];
        foreach (var attachment in await attachments.ListAsync(noteId, cancellationToken).ConfigureAwait(false))
        {
            if (attachment.Id == exceptId || !AttachmentLocator.Exists(fileStore, attachment))
            {
                continue;
            }

            ClipKind? kind = IsNxrecFile(attachment) ? ClipKind.Recording
                : IsMp4(attachment) ? ClipKind.Video
                : attachment.Kind == AttachmentKind.Image ? ClipKind.Picture
                : null;
            if (kind is { } found)
            {
                choices.Add(new ClipChoice(attachment.DisplayName, AttachmentLocator.GetPath(fileStore, attachment), found, attachment.DurationMs));
            }
        }

        return choices;
    }

    public async Task<byte[]?> ClipThumbnailAsync(ClipChoice clip, int maxHeight, CancellationToken cancellationToken)
    {
        try
        {
            if (clip.Kind == ClipKind.Picture)
            {
                return await File.ReadAllBytesAsync(clip.Path, cancellationToken).ConfigureAwait(false);
            }

            using IVideoFrameSource frames = clip.Kind == ClipKind.Recording
                ? new NxrecFrameSource(await Task.Run(() => RecordingReader.OpenFile(clip.Path), cancellationToken).ConfigureAwait(false))
                : await Mp4FrameSource.OpenAsync(findFfmpeg() ?? throw new RecordingEditException(NO_FFMPEG_MESSAGE), clip.Path, log, cancellationToken)
                    .ConfigureAwait(false);

            // A little way in, past a fade from black or a title, as the note's own tiles show it.
            var atMs = Math.Min(CLIP_THUMBNAIL_AT_MS, frames.DurationMs / 2);
            return await frames.GetThumbnailAsync(atMs, maxHeight, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is RecordingEditException or RecordingFormatException || ExceptionFilters.IsFileAccessFailure(exception))
        {
            log.Warn($"RecordingEditService - Clip thumbnail not made; its tile shows an icon. Name={clip.Name} Reason={exception.Message}");
            return null;
        }
    }

    public string? FolderForEditFiles(Attachment source)
    {
        if (projects?.FolderFor(source.Id) is not { } folder)
        {
            return null;
        }

        Directory.CreateDirectory(folder);
        return folder;
    }
    public async Task<(string Segment, long LengthMs)> MakeClipAsync(
        Attachment source, ClipChoice clip, long recordingDurationMs, IProgress<double>? progress, CancellationToken cancellationToken)
    {
        var ffmpeg = findFfmpeg() ?? throw new RecordingEditException(NO_FFMPEG_MESSAGE);
        var folder = projects?.FolderFor(source.Id) ?? throw new RecordingEditException(NO_CLIPS_MESSAGE);
        var (recording, makesRecording) = await EnsureRecordingStretchAsync(ffmpeg, folder, source, recordingDurationMs, progress, cancellationToken)
            .ConfigureAwait(false);
        var clipShare = makesRecording ? 0.5 : 1;

        var segment = ClipReel.NewSegmentName();
        var length = await MakeStretchAsync(
            ffmpeg,
            clip.Path,
            clip.Kind,
            recording,
            clip.Kind == ClipKind.Picture ? ClipReel.PICTURE_MS : null,
            Path.Combine(folder, segment),
            progress == null ? null : new Progress<double>(done => progress.Report((1 - clipShare) + (done * clipShare))),
            cancellationToken).ConfigureAwait(false);
        return (segment, length);
    }

    public async Task<(string Segment, long LengthMs)> MakeExcerptAsync(
        Attachment source, EditDecisionList edits, TimeRange range, IProgress<double>? progress, CancellationToken cancellationToken)
    {
        var ffmpeg = findFfmpeg() ?? throw new RecordingEditException(NO_FFMPEG_MESSAGE);
        var folder = projects?.FolderFor(source.Id) ?? throw new RecordingEditException(NO_CLIPS_MESSAGE);
        var (recording, makesRecording) = await EnsureRecordingStretchAsync(ffmpeg, folder, source, edits.RecordingDurationMs, progress, cancellationToken)
            .ConfigureAwait(false);
        var copyShare = makesRecording ? 0.5 : 1;
        var reel = await ClipReel.JoinAsync(ffmpeg, folder, ClipReel.SegmentsOf(edits), log, cancellationToken).ConfigureAwait(false);
        var size = await Mp4Probe.ProbeAsync(ffmpeg, recording, log, cancellationToken).ConfigureAwait(false);
        if (size.Width is not > 0 || size.Height is not > 0)
        {
            throw new RecordingEditException(ClipReel.NOT_A_CLIP_MESSAGE);
        }

        var segment = ClipReel.NewSegmentName();
        var length = await ClipReel.MakeSegmentAsync(
            ffmpeg,
            reel,
            isPicture: false,
            EvenUp(size.Width.Value),
            EvenUp(size.Height.Value),
            range.LengthMs,
            Path.Combine(folder, segment),
            log,
            progress == null ? null : new Progress<double>(done => progress.Report((1 - copyShare) + (done * copyShare))),
            cancellationToken,
            range.StartMs).ConfigureAwait(false);
        return (segment, length);
    }

    /// <summary>The recording's own stretch of the working video, made first if it is not there yet; and whether it was made now.</summary>
    private async Task<(string Path, bool Made)> EnsureRecordingStretchAsync(
        string ffmpeg, string folder, Attachment source, long recordingDurationMs, IProgress<double>? progress, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(folder);
        var recording = Path.Combine(folder, ClipReel.RECORDING_SEGMENT);
        if (File.Exists(recording))
        {
            return (recording, false);
        }

        var sourcePath = RequireSourcePath(source);
        await MakeStretchAsync(ffmpeg, sourcePath, IsNxrec(source) ? ClipKind.Recording : ClipKind.Video, null, recordingDurationMs, recording,
            progress == null ? null : new Progress<double>(done => progress.Report(done / 2)), cancellationToken).ConfigureAwait(false);
        return (recording, true);
    }

    public async Task<IVideoFrameSource> OpenWithClipsAsync(Attachment source, EditDecisionList edits, CancellationToken cancellationToken)
    {
        var ffmpeg = findFfmpeg() ?? throw new RecordingEditException(NO_FFMPEG_MESSAGE);
        var folder = projects?.FolderFor(source.Id) ?? throw new RecordingEditException(NO_CLIPS_MESSAGE);
        await EnsureRecordingStretchAsync(ffmpeg, folder, source, edits.RecordingDurationMs, null, cancellationToken).ConfigureAwait(false);
        var segments = ClipReel.SegmentsOf(edits);
        var reel = await ClipReel.JoinAsync(ffmpeg, folder, segments, log, cancellationToken).ConfigureAwait(false);
        return await Mp4FrameSource.OpenAsync(ffmpeg, reel, log, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Makes one stretch of an edit's working video from <paramref name="path"/>, at the size of
    /// <paramref name="sizeFrom"/> (the recording's stretch), or at the file's own size, made even, when null. A
    /// recording is turned into a video first.
    /// </summary>
    private async Task<long> MakeStretchAsync(
        string ffmpeg, string path, ClipKind kind, string? sizeFrom, long? lengthMs, string output, IProgress<double>? progress, CancellationToken cancellationToken)
    {
        var input = path;
        string? exported = null;
        try
        {
            if (kind == ClipKind.Recording)
            {
                if (exporter == null)
                {
                    throw new RecordingEditException(NO_CLIPS_MESSAGE);
                }

                exported = output + EXPORT_SUFFIX;
                try
                {
                    await exporter.ExportAsync(ffmpeg, path, exported, ClipReel.FPS, cancellationToken).ConfigureAwait(false);
                }
                catch (InvalidOperationException exception)
                {
                    throw new RecordingEditException(ClipReel.CLIP_FAILED_MESSAGE + exception.Message, exception);
                }
                catch (Exception exception) when (exception is RecordingFormatException || ExceptionFilters.IsFileAccessFailure(exception))
                {
                    throw new RecordingEditException(ClipReel.CLIP_FAILED_MESSAGE + exception.Message, exception);
                }

                input = exported;
            }

            var size = await Mp4Probe.ProbeAsync(ffmpeg, sizeFrom ?? input, log, cancellationToken).ConfigureAwait(false);
            if (size.Width is not > 0 || size.Height is not > 0)
            {
                throw new RecordingEditException(ClipReel.NOT_A_CLIP_MESSAGE);
            }

            return await ClipReel.MakeSegmentAsync(
                ffmpeg, input, kind == ClipKind.Picture, EvenUp(size.Width.Value), EvenUp(size.Height.Value), lengthMs, output, log, progress, cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            if (exported != null)
            {
                TryDelete(exported);
            }
        }
    }

    private static int EvenUp(int pixels) => (pixels + 1) / 2 * 2;

    /// <summary>Saves an edit with clips: its working video, the recording and every clip joined, cut as any MP4 is.</summary>
    private async Task<Attachment> SaveWithClipsAsync(Mp4Save save, IProgress<double>? progress, CancellationToken cancellationToken)
    {
        var ffmpeg = findFfmpeg() ?? throw new RecordingEditException(NO_FFMPEG_MESSAGE);
        var folder = projects?.FolderFor(save.Source.Id) ?? throw new RecordingEditException(NO_CLIPS_MESSAGE);
        await EnsureRecordingStretchAsync(ffmpeg, folder, save.Source, save.Edits.RecordingDurationMs, null, cancellationToken).ConfigureAwait(false);
        var reel = await ClipReel.JoinAsync(ffmpeg, folder, ClipReel.SegmentsOf(save.Edits), log, cancellationToken).ConfigureAwait(false);
        // A recording with clips or music is saved as a video, so its name says so.
        var name = Path.GetExtension(save.DisplayName).Equals(AppConstants.RECORDING_EXTENSION, StringComparison.OrdinalIgnoreCase)
            ? Path.ChangeExtension(save.DisplayName, AppConstants.MP4_EXTENSION)
            : save.DisplayName;
        return await SaveMp4Async(save with { SourcePath = reel, DisplayName = name }, progress, cancellationToken).ConfigureAwait(false);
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

    /// <summary>
    /// <paramref name="wantedName"/> when no name in <paramref name="existingNames"/> has it, else "<c>{name} (2)</c>",
    /// "<c>(3)</c>"… the first that is free. A recording or MP4 extension stays at the end.
    /// </summary>
    internal static string FreeName(string wantedName, IReadOnlyCollection<string> existingNames)
    {
        var trimmed = wantedName.Trim();
        var extension = Path.GetExtension(trimmed);
        var keepsExtension = extension.Equals(AppConstants.RECORDING_EXTENSION, StringComparison.OrdinalIgnoreCase)
            || extension.Equals(AppConstants.MP4_EXTENSION, StringComparison.OrdinalIgnoreCase);
        var stem = keepsExtension ? trimmed[..^extension.Length] : trimmed;
        var tail = keepsExtension ? extension : string.Empty;

        HashSet<string> taken = new(existingNames, StringComparer.OrdinalIgnoreCase);
        var candidate = Fit(stem, tail);
        for (var number = 2; taken.Contains(candidate); number++)
        {
            candidate = Fit(stem, $" ({number.ToString(CultureInfo.InvariantCulture)}){tail}");
        }

        return candidate;
    }

    private static string Fit(string stem, string suffix) =>
        stem[..Math.Min(stem.Length, Math.Max(0, AppConstants.MAX_TITLE_LENGTH - suffix.Length))].TrimEnd() + suffix;

    private static bool IsNxrec(Attachment attachment) => attachment.Kind == AttachmentKind.Recording;

    /// <summary>True for a NotPad recording's own file, whatever kind of tile it is.</summary>
    private static bool IsNxrecFile(Attachment attachment) =>
        attachment.Kind == AttachmentKind.Recording && attachment.FileName?.EndsWith(AppConstants.RECORDING_EXTENSION, StringComparison.OrdinalIgnoreCase) == true;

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

            if (options.IsGif)
            {
                return await AddGifAsync(stagingPath, noteId, displayName, cancellationToken).ConfigureAwait(false);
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

    /// <summary>Adds a GIF the cutter wrote to <paramref name="gifPath"/> as a picture of the note, under the edit's name.</summary>
    private async Task<Attachment> AddGifAsync(string gifPath, Guid noteId, string displayName, CancellationToken cancellationToken)
    {
        byte[] bytes;
        try
        {
            bytes = await File.ReadAllBytesAsync(gifPath, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            TryDelete(gifPath);
        }

        var name = Path.GetExtension(displayName).Equals(AppConstants.MP4_EXTENSION, StringComparison.OrdinalIgnoreCase)
            ? Path.GetFileNameWithoutExtension(displayName)
            : displayName;
        try
        {
            var saved = await attachments.AddImageAsync(noteId, name, bytes, CancellationToken.None).ConfigureAwait(false);
            log.Info($"RecordingEditService - GIF saved - Id={saved.Id} Bytes={bytes.Length}");
            return saved;
        }
        catch (InvalidOperationException exception)
        {
            throw new RecordingEditException(FRAME_NOT_SAVED_MESSAGE + exception.Message, exception);
        }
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
