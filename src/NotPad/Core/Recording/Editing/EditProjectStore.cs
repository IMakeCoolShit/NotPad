using System.Text.Json;
using System.Text.Json.Serialization;
using NotPad.Core.Recording.Editing.Sequence;

namespace NotPad.Core.Recording.Editing;

/// <summary>
/// Keeps each recording's edit while it is being worked on, so closing the editor (or NotPad) loses nothing: the edit
/// as data, beside the clips' stretches of video, in a folder of its own per recording.
/// </summary>
/// <remarks>
/// The folders live under the data folder's <c>edits</c>, never among the notes' attachments, so the attachment sweep
/// leaves them alone. A project is written whole to a staging file and moved into place, so a crash mid-write leaves
/// the last one. One that cannot be read, or no longer fits its recording, is set aside rather than trusted.
/// </remarks>
internal sealed class EditProjectStore(string rootDirectory, ILogSink log)
{
    internal const string EDITS_DIRECTORY_NAME = "edits";
    private const string PROJECT_FILE_NAME = "project.json";
    private const string GUIDE_SEEN_FILE_NAME = "guide-seen";
    private const string STAGING_SUFFIX = ".part";

    /// <summary>
    /// The project format written now: 2 keeps the captions, hidden areas, marks and close-ups in timeline time. 1 (the
    /// first) kept them in source time, and is still read, each moved to where it played then.
    /// </summary>
    internal const int VERSION = 2;

    /// <summary>The first format, whose Text and Effects items are in source time.</summary>
    internal const int SOURCE_TIME_LOOKS_VERSION = 1;

    /// <summary>How far a recording's length may differ from the project's before the project is taken as another recording's.</summary>
    private const long LENGTH_TOLERANCE_MS = 50;

    private static readonly JsonSerializerOptions _json = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    private string EditsDirectory => Path.Combine(rootDirectory, EDITS_DIRECTORY_NAME);

    /// <summary>The folder kept for the edit of the recording <paramref name="sourceId"/>: its project and its clips.</summary>
    public string FolderFor(Guid sourceId) => Path.Combine(EditsDirectory, sourceId.ToString("N"));

    /// <summary>True when an edit of <paramref name="sourceId"/> was kept, so its tile can offer to carry on with it.</summary>
    public bool Has(Guid sourceId) => File.Exists(Path.Combine(FolderFor(sourceId), PROJECT_FILE_NAME));

    /// <summary>True once someone has pressed "Got it" on the editor's guide.</summary>
    public bool IsGuideSeen => File.Exists(Path.Combine(EditsDirectory, GUIDE_SEEN_FILE_NAME));

    /// <summary>Remembers "Got it" for every editor from now on.</summary>
    public void RememberGuideSeen()
    {
        try
        {
            Directory.CreateDirectory(EditsDirectory);
            File.WriteAllText(Path.Combine(EditsDirectory, GUIDE_SEEN_FILE_NAME), string.Empty);
        }
        catch (Exception exception) when (ExceptionFilters.IsFileAccessFailure(exception))
        {
            log.Warn($"EditProjectStore - guide choice not kept. Reason={exception.Message}");
        }
    }

    /// <summary>
    /// The edit kept for <paramref name="sourceId"/>, or null when there is none, it cannot be read, or it was made on a
    /// recording <paramref name="recordingDurationMs"/> is not the length of.
    /// </summary>
    public async Task<EditDecisionList?> LoadAsync(Guid sourceId, long recordingDurationMs, CancellationToken cancellationToken)
    {
        var path = Path.Combine(FolderFor(sourceId), PROJECT_FILE_NAME);
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            await using var stream = File.OpenRead(path);
            var file = await JsonSerializer.DeserializeAsync<ProjectFile>(stream, _json, cancellationToken).ConfigureAwait(false);
            if (file is not { Version: VERSION or SOURCE_TIME_LOOKS_VERSION, Edit: { } parts })
            {
                log.Warn($"EditProjectStore - project not understood, set aside. SourceId={sourceId}");
                return null;
            }

            // Moved to timeline time through the whole edit as it was kept, clips and all, before a clip whose video has
            // gone is taken away below: so every item is where it showed, and stays there.
            var edits = file.Version == SOURCE_TIME_LOOKS_VERSION
                ? EditDecisionList.FromSourceTimeParts(parts.ToParts())
                : EditDecisionList.FromParts(parts.ToParts());
            if (Math.Abs(edits.RecordingDurationMs - recordingDurationMs) > LENGTH_TOLERANCE_MS)
            {
                log.Warn($"EditProjectStore - project made on another length, set aside. SourceId={sourceId} ProjectMs={edits.RecordingDurationMs} RecordingMs={recordingDurationMs}");
                return null;
            }

            // A clip whose stretch of video has gone cannot be shown or saved: it is taken away, the rest kept.
            foreach (var clip in edits.Clips.ToList())
            {
                if (!File.Exists(Path.Combine(FolderFor(sourceId), clip.Segment)))
                {
                    log.Warn($"EditProjectStore - clip's video gone, clip dropped. SourceId={sourceId} Clip={clip.Id}");
                    edits = edits.WithoutClip(clip.Id);
                }
            }

            if (edits.Clips.Count > 0 && !File.Exists(Path.Combine(FolderFor(sourceId), ClipReel.RECORDING_SEGMENT)))
            {
                foreach (var clip in edits.Clips.ToList())
                {
                    edits = edits.WithoutClip(clip.Id);
                }
            }

            return edits;
        }
        catch (Exception exception) when (exception is JsonException or RecordingEditException or ArgumentException or NotSupportedException
            || ExceptionFilters.IsFileAccessFailure(exception))
        {
            log.Warn($"EditProjectStore - project unreadable, set aside. SourceId={sourceId} Reason={exception.Message}");
            return null;
        }
    }

    /// <summary>The name typed for <paramref name="sourceId"/>'s export, kept with its edit; null when none was, or it cannot be read.</summary>
    public async Task<string?> LoadExportNameAsync(Guid sourceId, CancellationToken cancellationToken) =>
        await LoadFileAsync(sourceId, cancellationToken).ConfigureAwait(false) is { ExportName: { Length: > 0 } name } ? name : null;

    /// <summary>The timeline's tracks that were locked when <paramref name="sourceId"/>'s edit was kept; none when none were, or it cannot be read.</summary>
    public async Task<IReadOnlyList<SequenceTrackKind>> LoadLockedTracksAsync(Guid sourceId, CancellationToken cancellationToken) =>
        await LoadFileAsync(sourceId, cancellationToken).ConfigureAwait(false) is { Locked: { } locked } ? locked : [];

    /// <summary>
    /// Keeps <paramref name="edits"/> as the edit of <paramref name="sourceId"/>, in place of the last one, with the name
    /// typed for its export (null when none was) and the tracks locked on the timeline.
    /// </summary>
    public async Task SaveAsync(
        Guid sourceId,
        EditDecisionList edits,
        CancellationToken cancellationToken,
        string? exportName = null,
        IReadOnlyCollection<SequenceTrackKind>? lockedTracks = null)
    {
        var folder = FolderFor(sourceId);
        var path = Path.Combine(folder, PROJECT_FILE_NAME);
        var staging = path + STAGING_SUFFIX;
        try
        {
            Directory.CreateDirectory(folder);
            await using (var stream = File.Create(staging))
            {
                ProjectFile file = new(
                    VERSION,
                    EditFile.From(edits.ToParts()),
                    string.IsNullOrWhiteSpace(exportName) ? null : exportName.Trim(),
                    lockedTracks is { Count: > 0 } ? [.. lockedTracks.Distinct().Order()] : null);
                await JsonSerializer.SerializeAsync(stream, file, _json, cancellationToken).ConfigureAwait(false);
            }

            File.Move(staging, path, overwrite: true);
        }
        catch (Exception exception) when (ExceptionFilters.IsFileAccessFailure(exception))
        {
            log.Warn($"EditProjectStore - project not kept. SourceId={sourceId} Reason={exception.Message}");
        }
    }

    /// <summary>
    /// Forgets the edit of <paramref name="sourceId"/>, with its clips, unless a clip's video is still open (then the
    /// project goes and the rest waits for the next time).
    /// </summary>
    public void Forget(Guid sourceId)
    {
        var folder = FolderFor(sourceId);
        if (!Directory.Exists(folder))
        {
            return;
        }

        try
        {
            File.Delete(Path.Combine(folder, PROJECT_FILE_NAME));
            Directory.Delete(folder, recursive: true);
        }
        catch (Exception exception) when (ExceptionFilters.IsFileAccessFailure(exception))
        {
            log.Warn($"EditProjectStore - edit folder left for later. SourceId={sourceId} Reason={exception.Message}");
        }
    }

    /// <summary>The project file kept for <paramref name="sourceId"/>, or null when there is none, or one this NotPad can't read.</summary>
    private async Task<ProjectFile?> LoadFileAsync(Guid sourceId, CancellationToken cancellationToken)
    {
        var path = Path.Combine(FolderFor(sourceId), PROJECT_FILE_NAME);
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            await using var stream = File.OpenRead(path);
            var file = await JsonSerializer.DeserializeAsync<ProjectFile>(stream, _json, cancellationToken).ConfigureAwait(false);
            return file is { Version: VERSION or SOURCE_TIME_LOOKS_VERSION } ? file : null;
        }
        catch (Exception exception) when (exception is JsonException or NotSupportedException || ExceptionFilters.IsFileAccessFailure(exception))
        {
            log.Warn($"EditProjectStore - project unreadable. SourceId={sourceId} Reason={exception.Message}");
            return null;
        }
    }

    /// <summary>
    /// What a project file holds: a version, so an older NotPad can tell it does not understand a newer one, the edit, the
    /// name typed for its export, and the tracks locked on the timeline (the last two later and optional: an older
    /// NotPad ignores them).
    /// </summary>
    private sealed record ProjectFile(
        int Version,
        EditFile? Edit,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ExportName = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<SequenceTrackKind>? Locked = null);

    /// <summary>An edit as plain data; <see cref="PictureLooks"/> is spelled out, having no public constructor.</summary>
    /// <remarks>
    /// <c>Silenced</c> and <c>Markers</c> came later and are optional: a project without them loads with every track
    /// playing and no markers, and an older NotPad reading a newer project ignores them and keeps the rest.
    /// </remarks>
    private sealed record EditFile(
        long SourceDurationMs,
        IReadOnlyList<TimeRange> Kept,
        IReadOnlyList<long>? SplitPoints,
        IReadOnlyList<TimeRange>? Muted,
        LooksFile? Looks,
        IReadOnlyList<SpeedRange>? SpedUp,
        SoundCleanup? Sound,
        IReadOnlyList<VolumeRange>? Volumes,
        IReadOnlyList<PartSoundFade>? PartFades,
        IReadOnlyList<JoinTransition>? Transitions,
        IReadOnlyList<TimeRange>? PartOrder,
        BackgroundMusic? Music,
        IReadOnlyList<AddedClip>? Clips,
        IReadOnlyList<VoiceOver>? Voices,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] SequenceTrack? Silenced = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<TimelineMarker>? Markers = null)
    {
        public static EditFile From(EditParts parts) => new(
            parts.SourceDurationMs,
            parts.Kept,
            parts.SplitPoints,
            parts.Muted,
            LooksFile.From(parts.Looks),
            parts.SpedUp,
            parts.Sound,
            parts.Volumes,
            parts.PartFades,
            parts.Transitions,
            parts.PartOrder,
            parts.Music,
            parts.Clips,
            parts.Voices,
            parts.Silenced == SequenceTrack.None ? null : parts.Silenced,
            parts.Markers is { Count: > 0 } markers ? markers : null);

        public EditParts ToParts() => new(
            SourceDurationMs,
            Kept,
            SplitPoints ?? [],
            Muted ?? [],
            Looks?.ToLooks() ?? PictureLooks.None,
            SpedUp ?? [],
            Sound ?? SoundCleanup.None,
            Volumes ?? [],
            PartFades ?? [],
            Transitions ?? [],
            PartOrder ?? [],
            Music,
            Clips ?? [],
            Voices ?? [],
            Silenced ?? SequenceTrack.None,
            Markers ?? []);
    }

    private sealed record LooksFile(
        IReadOnlyList<HiddenArea>? Hidden,
        PictureRect? Crop,
        IReadOnlyList<Caption>? Captions,
        bool FadeIn,
        bool FadeOut,
        IReadOnlyList<PictureMark>? Marks,
        IReadOnlyList<PictureZoom>? Zooms,
        long FadeMs,
        IReadOnlyList<FrameAim>? Aims = null)
    {
        public static LooksFile From(PictureLooks looks) =>
            new(looks.Hidden, looks.Crop, looks.Captions, looks.FadeIn, looks.FadeOut, looks.Marks, looks.Zooms, looks.FadeMs, looks.Aims);

        public PictureLooks ToLooks() =>
            PictureLooks.Restore(Hidden ?? [], Crop, Captions ?? [], FadeIn, FadeOut, Marks ?? [], Zooms ?? [], FadeMs, Aims);
    }
}
