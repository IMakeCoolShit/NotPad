using NotPad.Core.Recording.Editing.Sequence;

namespace NotPad.Views.Controls;

/// <summary>
/// The timeline's measurements, shared by the tracks (<see cref="TrackTimeline"/>) and their headers so the two line
/// up row for row: the ruler's height, each track's row height, the gap between tracks and the padding at either end.
/// </summary>
/// <remarks>
/// On a short window the tracks are compact (<see cref="COMPACT_SCALE"/>), so every track, down to the music and the
/// voice-over, shows without scrolling, as a major editor's tracks shrink with its window.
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
    internal const double HEADER_WIDTH = 140;

    /// <summary>How much of their usual height compact tracks take.</summary>
    internal const double COMPACT_SCALE = 0.6;

    /// <summary>
    /// The most the tracks grow to fill a tall timeline, as a major editor's do: a little taller each, never so tall that
    /// the pictures and waveforms look blown up.
    /// </summary>
    internal const double MAX_GROWTH = 1.6;

    /// <summary>The least a compact row is: room for its header's name and buttons.</summary>
    internal const double MIN_COMPACT_ROW_HEIGHT = 15;

    /// <summary>The ruler over compact tracks.</summary>
    internal const double COMPACT_RULER_HEIGHT = 16;

    /// <summary>The ruler's height, over compact tracks or not.</summary>
    internal static double RulerHeight(bool compact = false) => compact ? COMPACT_RULER_HEIGHT : RULER_HEIGHT;

    /// <summary>
    /// How tall one row of <paramref name="kind"/> is; slim while the track is <paramref name="empty"/> (V1 never is),
    /// smaller when <paramref name="compact"/>, and <paramref name="growth"/> times taller when the timeline has room.
    /// </summary>
    internal static double RowHeight(SequenceTrackKind kind, bool empty = false, bool compact = false, double growth = 1)
    {
        var height = empty && kind != SequenceTrackKind.Video ? EMPTY_ROW_HEIGHT : kind switch
        {
            SequenceTrackKind.Video => VIDEO_ROW_HEIGHT,
            SequenceTrackKind.RecordingSound => SOUND_ROW_HEIGHT,
            SequenceTrackKind.Music => MUSIC_ROW_HEIGHT,
            SequenceTrackKind.Voice => VOICE_ROW_HEIGHT,
            _ => LOOK_ROW_HEIGHT
        };
        return compact ? Math.Max(MIN_COMPACT_ROW_HEIGHT, Math.Round(height * COMPACT_SCALE))
            : growth > 1 ? Math.Round(height * Math.Min(growth, MAX_GROWTH)) : height;
    }

    /// <summary>How tall the track <paramref name="kind"/> is with <paramref name="rows"/> rows, the gap under it included.</summary>
    internal static double TrackHeight(SequenceTrackKind kind, int rows, bool empty = false, bool compact = false, double growth = 1) =>
        (RowHeight(kind, empty, compact, growth) * Math.Max(1, rows)) + TRACK_GAP;

    /// <summary>
    /// How much the tracks grow to fill <paramref name="height"/> below the ruler: 1 when they already fill it (or are
    /// compact), up to <see cref="MAX_GROWTH"/>, in steps of a twentieth so a small resize does not redraw them.
    /// </summary>
    internal static double GrowthToFill(double height, IEnumerable<(SequenceTrackKind Kind, int Rows, bool Empty)> tracks, bool compact)
    {
        var natural = tracks.Sum(track => TrackHeight(track.Kind, track.Rows, track.Empty, compact) - TRACK_GAP);
        var gaps = tracks.Count() * TRACK_GAP;
        if (compact || natural <= 0 || height <= natural + gaps)
        {
            return 1;
        }

        return Math.Min(MAX_GROWTH, Math.Floor((height - gaps) / natural * 20) / 20);
    }
}
