using NotPad.Core.Recording.Editing;
using NotPad.Core.Recording.Editing.Sequence;

namespace NotPad.ViewModels;

/// <summary>
/// One undoable step: its name, for the undo and redo tooltips, and the edit and the locked tracks as they stood after
/// it, so locking a track is undone like any edit. Never listed.
/// </summary>
internal sealed record EditorHistoryEntry(string Title, EditDecisionList Edits, IReadOnlyList<SequenceTrackKind> Locked);

/// <summary>What kind of change a Changes entry is: it picks the entry's icon, and what removing it does.</summary>
internal enum EditorChangeKind
{
    TrimmedStart,
    TrimmedEnd,
    Cut,
    Muted,
    Split,

    /// <summary>A box on the picture blurred or covered.</summary>
    HiddenArea,

    /// <summary>The picture cut down to part of it.</summary>
    Crop,

    /// <summary>Words on the picture.</summary>
    Text,

    FadeIn,
    FadeOut,

    /// <summary>A part played faster.</summary>
    SpedUp,

    /// <summary>An arrow pointing at something.</summary>
    Arrow,

    /// <summary>An outline drawn round something.</summary>
    Box,

    /// <summary>The picture zoomed in on an area for a while.</summary>
    Zoom,

    /// <summary>Background noise taken down when saved.</summary>
    NoiseReduced,

    /// <summary>The volume evened out when saved.</summary>
    VolumeEvened,

    /// <summary>A part, or the whole recording, played louder or quieter.</summary>
    Volume,

    /// <summary>The sound rising from silence at the start of a part.</summary>
    SoundFadeIn,

    /// <summary>The sound falling to silence at the end of a part.</summary>
    SoundFadeOut,

    /// <summary>A crossfade, dip to black or slide at a join.</summary>
    Transition,

    /// <summary>A part played at another place in the result than where it was recorded.</summary>
    MovedPart,

    /// <summary>Music under the whole video.</summary>
    Music,

    /// <summary>Another recording, video or picture added after the recording.</summary>
    Clip,

    /// <summary>Words from a sound file spoken over the video.</summary>
    Voice,

    /// <summary>Where a phone's or a square's frame is aimed, from a moment on.</summary>
    FrameAim,

    /// <summary>The Text or Effects track hidden in the preview and the save.</summary>
    TrackHidden,

    /// <summary>The recording's sound, Music or Voice-over track muted in the preview and the save.</summary>
    TrackMuted,
}

/// <summary>
/// One change in effect now, as the Changes panel lists it: a trim, a cut, a muted stretch, a split, or a change to
/// the picture, with its place in the recording and the words for its row. Removing it undoes only that change.
/// </summary>
/// <param name="Kind">What it is.</param>
/// <param name="StartMs">Where it starts, in source time; a split's moment.</param>
/// <param name="EndMs">Where it ends; a split's moment again.</param>
/// <param name="Title">"Cut 1", "Trimmed start", "Muted", "Split".</param>
/// <param name="Detail">"0:12.0 – 0:19.0 · 7.0 s", or "at 0:07.0" for a split.</param>
/// <param name="RemoveToolTip">What removing it does, in words.</param>
/// <param name="LookId">The hidden area or caption it is, so removing it takes back that one; null for the rest.</param>
/// <param name="Track">The track hidden or muted, for those changes; none for the rest.</param>
internal sealed record EditorChange(
    EditorChangeKind Kind, long StartMs, long EndMs, string Title, string Detail, string RemoveToolTip, Guid? LookId = null,
    SequenceTrack Track = SequenceTrack.None);
