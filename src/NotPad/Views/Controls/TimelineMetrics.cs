using NotPad.Core.Recording.Editing.Sequence;

namespace NotPad.Views.Controls;

/// <summary>
/// The timeline's measurements, shared by the tracks (<see cref="TrackTimeline"/>) and their headers so the two line
/// up row for row: the ruler's height, each track's row height, the gap between tracks and the padding at either end.
/// </summary>
/// <remarks>
/// On a short window the tracks are compact (<see cref="COMPACT_SCALE"/>), so V1 and the recording's sound under it
/// both show without scrolling, as a major editor's tracks shrink with its window.
/// </remarks>
internal static class TimelineMetrics
{
    /// <summary>Space left and right of the clips, so a handle at either end is not clipped.</summary>
    internal const double TRACK_PADDING = 8;

    /// <summary>The time ruler across the top, where a click or drag moves the playhead.</summary>
    internal const double RULER_HEIGHT = 22;

    /// <summary>The gap under each track, between it and the next.</summary>
    internal const double TRACK_GAP = 2;

    /// <summary>A row of V3 Text or V2 Effects &amp; drawings.</summary>
    internal const double LOOK_ROW_HEIGHT = 26;

    /// <summary>V1, tall enough to show the pictures.</summary>
    internal const double VIDEO_ROW_HEIGHT = 52;

    /// <summary>A1, tall enough to read the waveform and take hold of the volume line.</summary>
    internal const double SOUND_ROW_HEIGHT = 40;

    /// <summary>A2 Music.</summary>
    internal const double MUSIC_ROW_HEIGHT = 28;

    /// <summary>A3 Voice-over.</summary>
    internal const double VOICE_ROW_HEIGHT = 32;

    /// <summary>A track with nothing on it yet: slim, with room for its hint, so the tracks in use get the room.</summary>
    internal const double EMPTY_ROW_HEIGHT = 20;

    /// <summary>The headers' column beside the tracks.</summary>
    internal const double HEADER_WIDTH = 116;

    /// <summary>How much of their usual height compact tracks take.</summary>
    internal const double COMPACT_SCALE = 0.7;

    /// <summary>The ruler over compact tracks.</summary>
    internal const double COMPACT_RULER_HEIGHT = 16;

    /// <summary>The ruler's height, over compact tracks or not.</summary>
    internal static double RulerHeight(bool compact = false) => compact ? COMPACT_RULER_HEIGHT : RULER_HEIGHT;

    /// <summary>
    /// How tall one row of <paramref name="kind"/> is; slim while the track is <paramref name="empty"/> (V1 never is),
    /// and smaller when <paramref name="compact"/>.
    /// </summary>
    internal static double RowHeight(SequenceTrackKind kind, bool empty = false, bool compact = false)
    {
        var height = empty && kind != SequenceTrackKind.Video ? EMPTY_ROW_HEIGHT : kind switch
        {
            SequenceTrackKind.Video => VIDEO_ROW_HEIGHT,
            SequenceTrackKind.RecordingSound => SOUND_ROW_HEIGHT,
            SequenceTrackKind.Music => MUSIC_ROW_HEIGHT,
            SequenceTrackKind.Voice => VOICE_ROW_HEIGHT,
            _ => LOOK_ROW_HEIGHT
        };
        return compact ? Math.Round(height * COMPACT_SCALE) : height;
    }

    /// <summary>How tall the track <paramref name="kind"/> is with <paramref name="rows"/> rows, the gap under it included.</summary>
    internal static double TrackHeight(SequenceTrackKind kind, int rows, bool empty = false, bool compact = false) =>
        (RowHeight(kind, empty, compact) * Math.Max(1, rows)) + TRACK_GAP;
}
