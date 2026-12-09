using NotPad.Core.Models;
using NotPad.Core.Recording.Editing.Sequence;

namespace NotPad.Core.Recording.Editing;

/// <summary>Saves an edit as a new attachment beside the original, which is never touched.</summary>
internal interface IRecordingEditService
{
    /// <summary>Opens the attachment for the editor's preview. The caller disposes the result.</summary>
    /// <exception cref="RecordingEditException">The file is gone, or an MP4 needs ffmpeg that is not there.</exception>
    public Task<IVideoFrameSource> OpenPreviewAsync(Attachment attachment, CancellationToken cancellationToken);

    /// <summary>
    /// Reserves the name a save of <paramref name="originalDisplayName"/> goes under: free among
    /// <paramref name="existingNames"/> and every save still running. Dispose it when the save has ended.
    /// </summary>
    public EditedNameReservation ReserveEditedName(string originalDisplayName, IReadOnlyCollection<string> existingNames);

    /// <summary>
    /// Reserves <paramref name="wantedName"/>, the name typed in Export, or "<c>{name} (2)</c>" and on when a tile or
    /// another save already has it. Dispose it when the save has ended.
    /// </summary>
    public EditedNameReservation ReserveName(string wantedName, IReadOnlyCollection<string> existingNames);

    /// <summary>Writes the edit, adds it to <paramref name="noteId"/> under <paramref name="displayName"/>, returns it.</summary>
    /// <param name="options">Quality, size and sound for an MP4; a .nxrec is copied frame for frame and ignores them.</param>
    /// <exception cref="RecordingEditException">Nothing to save, ffmpeg missing for an MP4, or ffmpeg failed (message is user-facing).</exception>
    /// <exception cref="OperationCanceledException">Cancelled; nothing is left behind.</exception>
    public Task<Attachment> SaveAsync(
        Attachment source,
        EditDecisionList edits,
        VideoSaveOptions options,
        Guid noteId,
        string displayName,
        IProgress<double>? progress,
        CancellationToken cancellationToken);

    /// <summary>Adds a still picture (PNG bytes) to <paramref name="noteId"/> as an image under <paramref name="displayName"/>.</summary>
    /// <exception cref="RecordingEditException">The picture could not be stored (message is user-facing).</exception>
    public Task<Attachment> SaveFrameAsync(Guid noteId, string displayName, byte[] png, CancellationToken cancellationToken);

    /// <summary>True when edits are kept as they are made, so closing the editor loses nothing and clips can be added.</summary>
    public bool KeepsEdits => false;

    /// <summary>True when an edit of <paramref name="sourceId"/> was kept, so its tile can offer to carry on with it.</summary>
    public bool HasKeptEdit(Guid sourceId) => false;

    /// <summary>The edit kept for <paramref name="source"/>, or null; see <see cref="EditProjectStore.LoadAsync"/>.</summary>
    public Task<EditDecisionList?> LoadKeptEditAsync(Attachment source, long recordingDurationMs, CancellationToken cancellationToken) =>
        Task.FromResult<EditDecisionList?>(null);

    /// <summary>
    /// Keeps <paramref name="edits"/> as the edit of <paramref name="source"/>, so closing loses nothing, with the name typed
    /// for its export (null when none was) and the tracks locked on the timeline.
    /// </summary>
    public Task KeepEditAsync(
        Attachment source, EditDecisionList edits, string? exportName, CancellationToken cancellationToken, IReadOnlyCollection<SequenceTrackKind>? lockedTracks = null) =>
        Task.CompletedTask;

    /// <summary>The export name kept with <paramref name="source"/>'s edit, or null when none was typed.</summary>
    public Task<string?> LoadKeptExportNameAsync(Attachment source, CancellationToken cancellationToken) => Task.FromResult<string?>(null);

    /// <summary>The tracks that were locked when <paramref name="source"/>'s edit was kept; none when none were.</summary>
    public Task<IReadOnlyList<SequenceTrackKind>> LoadKeptLockedTracksAsync(Attachment source, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<SequenceTrackKind>>([]);

    /// <summary>Forgets the kept edit of <paramref name="source"/>, with its clips.</summary>
    public void ForgetKeptEdit(Attachment source)
    {
    }

    /// <summary>True once someone has pressed "Got it" on the editor's guide, in any editor.</summary>
    public bool IsGuideSeen => false;

    /// <summary>Remembers "Got it" on the editor's guide for every editor from now on.</summary>
    public void RememberGuideSeen()
    {
    }

    /// <summary>The note's videos, recordings and pictures that can be added as clips, all but <paramref name="exceptId"/>.</summary>
    public Task<IReadOnlyList<ClipChoice>> ListClipChoicesAsync(Guid noteId, Guid exceptId, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<ClipChoice>>([]);

    /// <summary>
    /// A small picture of <paramref name="clip"/> for its tile in the media panel, encoded (PNG or JPEG) at most
    /// <paramref name="maxHeight"/> tall where it is drawn from a video; null when there is none to show.
    /// </summary>
    public Task<byte[]?> ClipThumbnailAsync(ClipChoice clip, int maxHeight, CancellationToken cancellationToken) =>
        Task.FromResult<byte[]?>(null);

    /// <summary>
    /// Makes <paramref name="clip"/> into a stretch of the working video of <paramref name="source"/>'s edit, the
    /// recording's own stretch first if it is not made yet. Returns the stretch's file name and length.
    /// </summary>
    /// <exception cref="RecordingEditException">The clip cannot be read or made (message is user-facing).</exception>
    public Task<(string Segment, long LengthMs)> MakeClipAsync(
        Attachment source, ClipChoice clip, long recordingDurationMs, IProgress<double>? progress, CancellationToken cancellationToken) =>
        throw new RecordingEditException(ClipReel.NOT_A_CLIP_MESSAGE);

    /// <summary>
    /// A copy of <paramref name="range"/> of <paramref name="edits"/>' working video (the recording, then its clips) made
    /// into a stretch of its own, for a duplicated clip. Returns the stretch's file name and length.
    /// </summary>
    /// <exception cref="RecordingEditException">The copy cannot be made (message is user-facing).</exception>
    public Task<(string Segment, long LengthMs)> MakeExcerptAsync(
        Attachment source, EditDecisionList edits, TimeRange range, IProgress<double>? progress, CancellationToken cancellationToken) =>
        throw new RecordingEditException(ClipReel.NOT_A_CLIP_MESSAGE);

    /// <summary>
    /// The folder <paramref name="source"/>'s edit keeps its own files in (voice takes recorded in the editor), made if
    /// need be, so they go when the recording does; null where edits are not kept.
    /// </summary>
    public string? FolderForEditFiles(Attachment source) => null;

    /// <summary>Opens the working video of <paramref name="source"/>'s edit with <paramref name="edits"/>' clips. The caller disposes it.</summary>
    /// <exception cref="RecordingEditException">A stretch is missing, or ffmpeg is not there.</exception>
    public Task<IVideoFrameSource> OpenWithClipsAsync(Attachment source, EditDecisionList edits, CancellationToken cancellationToken) =>
        throw new RecordingEditException(ClipReel.NOT_A_CLIP_MESSAGE);
}

/// <summary>Something that can be added to an edit as a clip: a file on the computer, or a video, recording or picture of the note.</summary>
/// <param name="Name">What it is called: the tile's or the file's name.</param>
/// <param name="Path">Where its file is.</param>
/// <param name="LengthMs">How long it plays, when known; a picture has none.</param>
internal sealed record ClipChoice(string Name, string Path, ClipKind Kind, long? LengthMs);
