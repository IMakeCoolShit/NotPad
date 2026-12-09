using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using NotPad.Converters;
using NotPad.Core.Recording.Editing;
using NotPad.Core.Recording.Editing.Sequence;
using NotPad.Core.Recording.Editing.Sound;
using NotPad.ViewModels;
using NotPad.ViewModels.Timeline;

namespace NotPad.Views.Controls;

/// <summary>
/// How the timeline is drawn: the ruler, each track's lane and clips (pictures on V1, waveforms on the sound tracks),
/// the cuts and their transitions, the frame's aims, the marks, a drag's preview and the playhead. Brushes, pens and
/// labels are made once per theme.
/// </summary>
internal sealed partial class TrackTimeline
{
    /// <summary>The volume line of a recording's part reaches the clip's top at this gain, so 1 (as recorded) sits two thirds up.</summary>
    internal const double SOUND_TOP_GAIN = 1.5;

    private const double LINE_INSET = 3;
    private const double HANDLE_RADIUS = 4.5;
    private const double KEYFRAME_SIZE = 5;
    private const double TRANSITION_MIN_WIDTH = 12;
    private const double CLIP_CORNER = 4;
    private const double GHOST_MIN_WIDTH = 6;
    private const double GHOST_OUTLINE = 1.5;
    private const double CARET_THICKNESS = 3;
    private const byte REFUSED_ALPHA = 0x55;
    private const double LABEL_FONT_SIZE = 10.5;
    private const double LABEL_PADDING = 5;
    private const double RULER_FONT_SIZE = 10;
    private const double MAJOR_TICK_HEIGHT = 6;
    private const double MINOR_TICK_HEIGHT = 3;
    private const int MINOR_TICKS_PER_MAJOR = 5;
    private const double MIN_MAJOR_SPACING = 72;
    private const double MIN_MINOR_SPACING = 8;
    private const double LABEL_GAP = 3;
    private const double HATCH_SPACING = 6;
    private const double PLAYHEAD_THICKNESS = 2;
    private const double PLAYHEAD_HALO = 4;
    private const double PLAYHEAD_HALF_WIDTH = 6;
    private const double PLAYHEAD_HEAD_HEIGHT = 9;
    private const double SELECTION_OUTLINE = 2;
    private const double SPEED_BAND_HEIGHT = 13;
    private const double MARK_BAND_HEIGHT = 4;

    /// <summary>How near, in pixels, a right-click has to be to a marker to be on it.</summary>
    internal const double MARKER_REACH_PIXELS = 6;
    private const double MARKER_HALF_WIDTH = 5;
    private const double MARKER_HEIGHT = 11;
    private const byte MARKER_LINE_ALPHA = 0x70;
    private const double WAVE_STEP = 2;
    private const double CUT_TICK = 4;
    private const float MIN_NORMALISE_LEVEL = 0.02f;
    private const long WHOLE_SECOND_MS = 1_000;
    private const byte CLIP_FILL_ALPHA = 0x5C;
    private const byte WAVE_ALPHA = 0xC8;
    private const byte LANE_ALPHA = 0x80;
    private const byte VEIL_ALPHA = 0xB0;
    private const byte HALO_ALPHA = 0x99;
    private const byte GHOST_ALPHA = 0x40;
    private const byte TRANSITION_ALPHA = 0xE0;
    private const byte SEAM_ALPHA = 0x60;
    private const byte TILE_SEPARATOR_ALPHA = 0x80;
    private const byte OPAQUE = 0xFF;
    private const double MARK_THICKNESS = 2;
    private const double FOCUS_OUTLINE = 2;
    private const string FOCUS_VISIBLE = ":focus-visible";
    private const double CUT_THICKNESS = 1.5;
    private const double MARKER_OUTLINE = 1.5;
    private const double VOLUME_THICKNESS = 1.5;
    private const int MAX_CACHED_LABELS = 512;
    private const string SPEED_LABEL_FORMAT = "» {0} faster";
    private const string SLOW_LABEL_FORMAT = "« {0} slow motion";
    private const string VOLUME_LABEL_FORMAT = "{0}%";
    private const double PERCENT = 100;
    private const string LANE_BRUSH_KEY = "TileMediaBackgroundBrush";
    private const string RULER_BRUSH_KEY = "PanelBackgroundBrush";
    private const string FAINT_BRUSH_KEY = "FaintForegroundBrush";
    private const string MUTED_BRUSH_KEY = "MutedForegroundBrush";
    private const string ACCENT_BRUSH_KEY = "AccentForegroundBrush";
    private const string FOREGROUND_BRUSH_KEY = "ForegroundBrush";
    internal const string ON_ACCENT_BRUSH_KEY = "OnAccentBrush";
    internal const string TEXT_TRACK_BRUSH_KEY = "TrackTextBrush";
    internal const string EFFECTS_TRACK_BRUSH_KEY = "TrackEffectsBrush";
    internal const string SOUND_TRACK_BRUSH_KEY = "TrackSoundBrush";
    internal const string MUSIC_TRACK_BRUSH_KEY = "TrackMusicBrush";
    internal const string VOICE_TRACK_BRUSH_KEY = "TrackVoiceBrush";
    internal const string QUIET_BRUSH_KEY = "TimelineQuietBrush";
    internal const string MARKER_BRUSH_KEY = "TimelineMarkerBrush";
    internal const string REFUSED_BRUSH_KEY = "TimelineRefusedBrush";

    /// <summary>The dashes of a seam between two parts that play straight on, and of a drag's ghost.</summary>
    private static readonly double[] _seamDashes = [2, 2];
    private static readonly double[] _ghostDashes = [4, 3];

    private static readonly long[] _rulerSteps = [100, 200, 500, 1_000, 2_000, 5_000, 10_000, 15_000, 30_000, 60_000, 120_000, 300_000, 600_000, 900_000, 1_800_000, 3_600_000];

    private readonly Cursor _scrubCursor = StandardCursors.Get(StandardCursorType.Hand);
    private readonly Cursor _resizeCursor = StandardCursors.Get(StandardCursorType.SizeWestEast);
    private readonly Cursor _volumeCursor = StandardCursors.Get(StandardCursorType.SizeNorthSouth);
    private readonly Cursor _razorCursor = StandardCursors.Get(StandardCursorType.Cross);
    private readonly List<(double X, FormattedText? Label)> _ruler = [];

    /// <summary>Where the markers' flags stand on the ruler this frame, so its labels can step clear of them.</summary>
    private readonly List<double> _flagXs = [];
    private readonly List<long> _wantedThumbnails = [];
    private readonly Dictionary<SequenceTrackKind, int> _drawnWaveColumns = [];

    /// <summary>The edit's voice-overs by id, found again only when the edit changes, so each A3 clip finds its own at once.</summary>
    private readonly Dictionary<Guid, VoiceOver> _voices = [];
    private IReadOnlyList<VoiceOver>? _voicesFrom;
    private Palette? _palette;

    /// <summary>The playhead's head and a marker's flag, about x = 0: made once and moved to where they are drawn.</summary>
    private StreamGeometry? _playheadHead;
    private StreamGeometry? _markerFlag;
    private double _markerFlagHeight;
    private (double Width, double StartMs, double LengthMs) _rulerFor;

    /// <summary>How many columns of waveform the last redraw drew on the sound track <paramref name="kind"/>; for tests.</summary>
    internal int DrawnWaveColumns(SequenceTrackKind kind) => _drawnWaveColumns.GetValueOrDefault(kind);

    /// <summary>The colour of words drawn on the accent (a speed band's, a transition's); for tests.</summary>
    internal IBrush OnAccentBrush => (_palette ??= new Palette(this)).OnAccent;

    /// <summary>The colour the track <paramref name="kind"/>'s clips are outlined in, from the theme; for tests.</summary>
    internal Color TrackColor(SequenceTrackKind kind) => ((ISolidColorBrush)(_palette ??= new Palette(this)).Outline(kind).Brush!).Color;

    /// <summary>The thumbnails the last redraw asked the filmstrip for, most wanted first; for tests.</summary>
    internal IReadOnlyList<long> WantedThumbnails => _wantedThumbnails;

    /// <summary>The ruler's step: the smallest "nice" interval whose labels are at least a label's width apart.</summary>
    internal static long RulerStepMs(double width, double lengthMs)
    {
        var usable = width - (2 * TimelineMetrics.TRACK_PADDING);
        if (usable <= 0 || lengthMs <= 0)
        {
            return _rulerSteps[^1];
        }

        foreach (var step in _rulerSteps)
        {
            if (step / lengthMs * usable >= MIN_MAJOR_SPACING)
            {
                return step;
            }
        }

        return _rulerSteps[^1];
    }

    /// <summary>The middle part of a picture <paramref name="source"/> big with the shape of <paramref name="target"/>.</summary>
    internal static Rect CropToFill(Size source, Size target)
    {
        if (source.Width <= 0 || source.Height <= 0 || target.Width <= 0 || target.Height <= 0)
        {
            return new Rect(source);
        }

        var targetAspect = target.Width / target.Height;
        if (source.Width / source.Height > targetAspect)
        {
            var cropWidth = source.Height * targetAspect;
            return new Rect((source.Width - cropWidth) / 2, 0, cropWidth, source.Height);
        }

        var cropHeight = source.Width / targetAspect;
        return new Rect(0, (source.Height - cropHeight) / 2, source.Width, cropHeight);
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        if (Timeline is not { } timeline || Bounds.Width <= 0)
        {
            return;
        }

        var palette = _palette ??= new Palette(this);
        var width = Bounds.Width;
        context.FillRectangle(palette.Ruler, new Rect(0, 0, width, RulerHeight));
        DrawRuler(context, palette, timeline, width);
        DrawMarks(context, palette, timeline);

        _wantedThumbnails.Clear();
        _drawnWaveColumns.Clear();
        foreach (var track in timeline.Tracks)
        {
            var lane = TrackRect(track.Kind);
            context.FillRectangle(palette.Lane, lane);
            if (track.IsEmpty)
            {
                var hint = palette.Text(track.EmptyHint, palette.Muted);
                context.DrawText(hint, new Point(TimelineMetrics.TRACK_PADDING + LABEL_PADDING, lane.Top + ((lane.Height - hint.Height) / 2)));
            }

            foreach (var clip in track.Clips)
            {
                var rect = ClipRect(clip);
                if (rect.Right >= 0 && rect.Left <= width)
                {
                    DrawClip(context, palette, timeline, clip, rect);
                }
            }

            if (track.IsSilenced)
            {
                // Hidden or muted: its clips are still there, faded, as a major editor shows a track switched off.
                context.FillRectangle(palette.Veil, lane);
            }

            if (track.IsLocked)
            {
                DrawHatch(context, lane, palette.HatchPen);
            }
        }

        AskForThumbnails(timeline);
        DrawCuts(context, palette, timeline);
        DrawKeyframes(context, palette, timeline);
        DrawDrag(context, palette);
        DrawDropGhost(context, palette, timeline);
        if (_snapMs is { } snapped)
        {
            TimelineSnap.DrawLine(context, palette.Accent, XAt(snapped), ContentHeight);
        }

        DrawMarkers(context, palette, timeline);
        if (IsFocusVisible)
        {
            // Reached by Tab: an outline says the keys (D, Delete, the menu key) now act on the timeline.
            context.DrawRectangle(null, palette.FocusPen, new Rect(Bounds.Size).Deflate(FOCUS_OUTLINE / 2));
        }

        TrackRedraws++;
    }

    /// <summary>True while the timeline has focus reached by keyboard, and shows it.</summary>
    internal bool IsFocusVisible => IsFocused && Classes.Contains(FOCUS_VISIBLE);

    /// <summary>How many times the tracks have been drawn; the playhead is drawn on its own layer. For tests.</summary>
    internal int TrackRedraws { get; private set; }

    /// <summary>
    /// Each marker as a flag on the ruler, with a faint line down the tracks so clips can be lined up with it; one on a
    /// moment cut away as a hollow flag at the cut.
    /// </summary>
    private void DrawMarkers(DrawingContext context, Palette palette, TimelineViewModel timeline)
    {
        foreach (var marker in timeline.Markers)
        {
            if (marker.AtResultMs < timeline.Viewport.StartMs || marker.AtResultMs > timeline.Viewport.EndMs)
            {
                continue;
            }

            var x = XAt(marker.AtResultMs);
            context.DrawLine(palette.MarkerLinePen, new Point(x, RulerHeight), new Point(x, ContentHeight));
            using (context.PushTransform(Matrix.CreateTranslation(x, 0)))
            {
                // One whose moment was cut away is hollow: still there, at the cut, but not on anything played.
                context.DrawGeometry(marker.IsInCut ? palette.Ruler : palette.Marker, marker.IsInCut ? palette.MarkerOutlinePen : palette.HaloPen, MarkerFlag());
            }
        }
    }

    /// <summary>A marker's flag, about x = 0, made once for the ruler's height rather than for every marker drawn.</summary>
    private StreamGeometry MarkerFlag()
    {
        var height = Math.Min(MARKER_HEIGHT, RulerHeight - 2);
        if (_markerFlag is { } made && _markerFlagHeight == height)
        {
            return made;
        }

        StreamGeometry flag = new();
        using (var geometry = flag.Open())
        {
            geometry.BeginFigure(new Point(-MARKER_HALF_WIDTH, 1), true);
            geometry.LineTo(new Point(MARKER_HALF_WIDTH, 1));
            geometry.LineTo(new Point(MARKER_HALF_WIDTH, height - MARKER_HALF_WIDTH));
            geometry.LineTo(new Point(0, height));
            geometry.LineTo(new Point(-MARKER_HALF_WIDTH, height - MARKER_HALF_WIDTH));
            geometry.EndFigure(true);
        }

        (_markerFlag, _markerFlagHeight) = (flag, height);
        return flag;
    }

    /// <summary>The diagonal hatch over a locked track and a muted stretch of sound.</summary>
    internal static void DrawHatch(DrawingContext context, Rect rect, Pen pen)
    {
        using (context.PushClip(rect))
        {
            for (var x = rect.Left - rect.Height; x < rect.Right; x += HATCH_SPACING)
            {
                context.DrawLine(pen, new Point(x, rect.Bottom), new Point(x + rect.Height, rect.Top));
            }
        }
    }

    /// <summary><paramref name="brush"/>'s colour at <paramref name="alpha"/>; a brush that is not a plain colour is used as it is.</summary>
    internal static IBrush WithAlpha(IBrush brush, byte alpha) =>
        brush is ISolidColorBrush solid ? new ImmutableSolidColorBrush(Color.FromArgb(alpha, solid.Color.R, solid.Color.G, solid.Color.B)) : brush;

    private void DrawRuler(DrawingContext context, Palette palette, TimelineViewModel timeline, double width)
    {
        var viewport = timeline.Viewport;
        if (_ruler.Count == 0 || _rulerFor != (width, viewport.StartMs, viewport.LengthMs))
        {
            BuildRuler(palette, timeline, width);
        }

        var flags = MarkerFlagXs(timeline);
        foreach (var (x, label) in _ruler)
        {
            var tickHeight = label == null ? MINOR_TICK_HEIGHT : MAJOR_TICK_HEIGHT;
            context.DrawLine(palette.TickPen, new Point(x, RulerHeight - tickHeight), new Point(x, RulerHeight));
            if (label != null && RulerLabelLeft(x, label.Width, flags) is var left && left + label.Width <= width)
            {
                context.DrawText(label, new Point(left, 1));
            }
        }

        context.DrawLine(palette.TickPen, new Point(0, RulerHeight - 0.5), new Point(width, RulerHeight - 0.5));
    }

    /// <summary>
    /// Where a ruler label for the tick at <paramref name="tickX"/> starts: just right of its tick, or, when a marker's flag
    /// would sit over it, just right of that flag, so the time stays readable beside the marker as in major editors.
    /// </summary>
    internal static double RulerLabelLeft(double tickX, double labelWidth, IReadOnlyList<double> flagXs)
    {
        var left = tickX + LABEL_GAP;
        foreach (var flag in flagXs.Order())
        {
            var (flagLeft, flagRight) = (flag - MARKER_HALF_WIDTH - 1, flag + MARKER_HALF_WIDTH + 1);
            if (flagRight > left && flagLeft < left + labelWidth)
            {
                left = flagRight + LABEL_GAP;
            }
        }

        return left;
    }

    /// <summary>Where the markers' flags stand on the ruler, for the part shown.</summary>
    private List<double> MarkerFlagXs(TimelineViewModel timeline)
    {
        _flagXs.Clear();
        foreach (var marker in timeline.Markers)
        {
            if (marker.AtResultMs >= timeline.Viewport.StartMs && marker.AtResultMs <= timeline.Viewport.EndMs)
            {
                _flagXs.Add(XAt(marker.AtResultMs));
            }
        }

        return _flagXs;
    }

    /// <summary>The ticks over the part shown; zoomed in, the step shrinks so the labels stay about as far apart.</summary>
    private void BuildRuler(Palette palette, TimelineViewModel timeline, double width)
    {
        _ruler.Clear();
        var viewport = timeline.Viewport;
        _rulerFor = (width, viewport.StartMs, viewport.LengthMs);
        if (viewport.LengthMs <= 0)
        {
            return;
        }

        var step = RulerStepMs(width, viewport.LengthMs);
        var usable = width - (2 * TimelineMetrics.TRACK_PADDING);
        var minorStep = (double)step / MINOR_TICKS_PER_MAJOR;
        var drawMinor = minorStep / viewport.LengthMs * usable >= MIN_MINOR_SPACING;
        var last = Math.Min(viewport.DurationMs, viewport.EndMs);
        for (var index = (long)Math.Ceiling(viewport.StartMs / minorStep); ; index++)
        {
            var ms = index * minorStep;
            if (ms > last)
            {
                break;
            }

            var major = index % MINOR_TICKS_PER_MAJOR == 0;
            if (!major && !drawMinor)
            {
                continue;
            }

            var text = step % WHOLE_SECOND_MS == 0 ? DurationConverter.Format((long)ms) : DurationConverter.FormatTenths((long)ms);
            _ruler.Add((XAt(ms), major ? palette.MakeText(text, palette.Muted, RULER_FONT_SIZE) : null));
        }
    }

    /// <summary>A start and end marked by hand (I and O): a band along the ruler's foot over where they play.</summary>
    private void DrawMarks(DrawingContext context, Palette palette, TimelineViewModel timeline)
    {
        var editor = timeline.Editor;
        if (editor.Edits is not { } edits || editor.InMs is not { } inMs)
        {
            return;
        }

        var top = RulerHeight - MARK_BAND_HEIGHT;
        if (editor.OutMs is { } outMs && outMs > inMs)
        {
            foreach (var range in edits.InResult(new TimeRange(inMs, outMs)))
            {
                var left = XAt(range.StartMs);
                context.FillRectangle(palette.Accent, new Rect(left, top, Math.Max(1, XAt(range.EndMs) - left), MARK_BAND_HEIGHT));
            }

            return;
        }

        if (edits.ToResultMs(inMs) is { } at)
        {
            var x = XAt(at);
            context.DrawLine(palette.MarkPen, new Point(x, 0), new Point(x, RulerHeight));
        }
    }

    /// <summary>The voice-over <paramref name="id"/> of the edit shown, or null.</summary>
    private VoiceOver? VoiceOf(TimelineViewModel timeline, Guid id)
    {
        var voices = timeline.Editor.Edits?.Voices ?? [];
        if (!ReferenceEquals(voices, _voicesFrom))
        {
            _voices.Clear();
            foreach (var voice in voices)
            {
                _voices[voice.Id] = voice;
            }

            _voicesFrom = voices;
        }

        return _voices.GetValueOrDefault(id);
    }

    private void DrawClip(DrawingContext context, Palette palette, TimelineViewModel timeline, TimelineClipViewModel clip, Rect rect)
    {
        var kind = clip.Item.Track;
        context.DrawRectangle(palette.Fill(kind), null, rect, CLIP_CORNER, CLIP_CORNER);
        using (context.PushClip(new RoundedRect(rect, CLIP_CORNER)))
        {
            switch (kind)
            {
                case SequenceTrackKind.Video when clip.Part is { } part:
                    DrawPictures(context, palette, part, rect);
                    DrawSpeeds(context, palette, part, rect);
                    break;
                case SequenceTrackKind.RecordingSound when clip.Part is { } part:
                    CountColumns(kind, DrawWave(context, palette.Wave(kind), rect, SoundPeaks, ms => part.ToSourceMs(ms)));
                    DrawSound(context, palette, clip.Item.Sound, rect);
                    if (SoundPeaks == null && SoundStatus is { Length: > 0 } status)
                    {
                        var words = palette.Text(status, palette.Muted);
                        context.DrawText(words, new Point(Math.Max(rect.Left, 0) + (2 * LABEL_PADDING) + (2 * HANDLE_RADIUS), rect.Bottom - words.Height - 2));
                    }

                    break;
                case SequenceTrackKind.Music when MusicPeaks is { DurationMs: > 0 } music:
                    CountColumns(kind, DrawWave(context, palette.Wave(kind), rect, music, ms => (long)ms % music.DurationMs));
                    DrawLoopSeams(context, palette, timeline, rect);
                    break;
                case SequenceTrackKind.Voice when VoiceOf(timeline, clip.Id) is { } voice:
                    var peaks = VoicePeaks != null && VoicePeaks.TryGetValue(voice.Path, out var found) ? found : null;
                    CountColumns(kind, DrawWave(context, palette.Wave(kind), rect, peaks, ms => voice.FromMs + (long)(ms - voice.AtResultMs)));
                    break;
            }

            DrawFades(context, palette, clip, rect);
            if (clip.HasVolumeLine)
            {
                var y = GainY(clip, clip.Item.Gain);
                context.DrawLine(palette.VolumePen, new Point(rect.Left, y), new Point(rect.Right, y));
            }

            DrawLabel(context, palette, clip, rect);
        }

        context.DrawRectangle(null, palette.Outline(kind), rect, CLIP_CORNER, CLIP_CORNER);
        if (clip.CanFadeIn)
        {
            context.DrawEllipse(palette.Foreground, palette.HandlePen, FadeHandle(clip, ClipEdge.Start), HANDLE_RADIUS, HANDLE_RADIUS);
        }

        if (clip.CanFadeOut)
        {
            context.DrawEllipse(palette.Foreground, palette.HandlePen, FadeHandle(clip, ClipEdge.End), HANDLE_RADIUS, HANDLE_RADIUS);
        }

        if (clip.IsSelected)
        {
            context.DrawRectangle(null, palette.SelectionPen, rect.Inflate(1), CLIP_CORNER + 1, CLIP_CORNER + 1);
        }
    }

    /// <summary>The clip's name in its top-left corner, on a chip so it reads over pictures and waveforms; left out when too narrow.</summary>
    private void DrawLabel(DrawingContext context, Palette palette, TimelineClipViewModel clip, Rect rect)
    {
        var label = palette.Text(clip.Label, palette.Foreground);
        var left = Math.Max(rect.Left, 0) + LABEL_PADDING + (clip.CanFadeIn ? 2 * HANDLE_RADIUS : 0);
        if (left + Math.Min(label.Width, 24) > rect.Right - LABEL_PADDING)
        {
            return;
        }

        var top = clip.Item.Track == SequenceTrackKind.Video ? rect.Bottom - label.Height - 2 : rect.Top + ((rect.Height - label.Height) / 2);
        var chip = new Rect(left - 3, top - 1, Math.Min(label.Width, rect.Right - left - LABEL_PADDING) + 6, label.Height + 2);
        if (clip.Item.Track is SequenceTrackKind.Video or SequenceTrackKind.RecordingSound or SequenceTrackKind.Music or SequenceTrackKind.Voice)
        {
            context.DrawRectangle(palette.Chip, null, chip, 3, 3);
        }

        using (context.PushClip(chip))
        {
            context.DrawText(label, new Point(left, top));
        }
    }

    /// <summary>
    /// V1's pictures: for each piece of the part, a thumbnail per cell of the filmstrip's grid at that piece's speed,
    /// cropped to fill its cell; the cells not in yet are asked for after the redraw, nearest the middle first.
    /// </summary>
    private void DrawPictures(DrawingContext context, Palette palette, SequencePart part, Rect rect)
    {
        if (Filmstrip is not { } strip || Timeline?.Viewport is not { LengthMs: > 0 } viewport)
        {
            return;
        }

        var pixelsPerMs = (Bounds.Width - (2 * TimelineMetrics.TRACK_PADDING)) / viewport.LengthMs;
        if (pixelsPerMs <= 0)
        {
            return;
        }

        foreach (var piece in part.Pieces)
        {
            var shownStart = Math.Max(piece.ResultStartMs, viewport.StartMs);
            var shownEnd = Math.Min(piece.ResultEndMs, viewport.EndMs);
            if (shownEnd <= shownStart)
            {
                continue;
            }

            var step = EditorFilmstrip.StepFor(rect.Height * strip.AspectRatio / pixelsPerMs * piece.Factor);
            var fromMs = piece.Source.StartMs + (long)((shownStart - piece.ResultStartMs) * piece.Factor);
            var toMs = piece.Source.StartMs + (long)Math.Ceiling((shownEnd - piece.ResultStartMs) * piece.Factor);
            for (var key = fromMs / step * step; key < toMs; key += step)
            {
                var left = XAt(piece.ToResult(Math.Max(key, piece.Source.StartMs)));
                var right = XAt(piece.ToResult(Math.Min(key + step, piece.Source.EndMs)));
                var cell = new Rect(left, rect.Top, Math.Max(1, right - left), rect.Height);
                _wantedThumbnails.Add(key);
                if (strip.Find(key, step) is { PixelSize.Width: > 0, PixelSize.Height: > 0 } picture)
                {
                    context.DrawImage(picture, CropToFill(picture.Size, cell.Size), cell);
                    context.DrawLine(palette.TileSeparatorPen, new Point(left, cell.Top), new Point(left, cell.Bottom));
                }
            }
        }
    }

    private void AskForThumbnails(TimelineViewModel timeline)
    {
        if (Filmstrip is not { } strip || _wantedThumbnails.Count == 0)
        {
            return;
        }

        var middle = timeline.Editor.Edits?.ToSourceMs((long)(timeline.Viewport.StartMs + (timeline.Viewport.LengthMs / 2))) ?? 0;
        _wantedThumbnails.Sort((a, b) => Math.Abs(a - middle).CompareTo(Math.Abs(b - middle)));
        strip.Want(_wantedThumbnails);
    }

    /// <summary>A band along the foot of each faster or slower piece: "» 2x faster", "« 0.5x slow motion", or "2x" where narrow.</summary>
    private void DrawSpeeds(DrawingContext context, Palette palette, SequencePart part, Rect rect)
    {
        foreach (var piece in part.Pieces)
        {
            if (piece.Factor == 1)
            {
                continue;
            }

            var left = XAt(piece.ResultStartMs);
            var band = new Rect(left, rect.Top, Math.Max(1, XAt(piece.ResultEndMs) - left), SPEED_BAND_HEIGHT);
            context.FillRectangle(palette.Accent, band);
            var factor = SpeedRange.Label(piece.Factor);
            var label = palette.Text(string.Format(CultureInfo.CurrentCulture, piece.Factor < 1 ? SLOW_LABEL_FORMAT : SPEED_LABEL_FORMAT, factor), palette.OnAccent);
            if (label.Width + (2 * LABEL_PADDING) > band.Width)
            {
                label = palette.Text(factor, palette.OnAccent);
            }

            if (label.Width + LABEL_PADDING <= band.Width)
            {
                context.DrawText(label, new Point(band.Left + LABEL_PADDING, band.Top + ((band.Height - label.Height) / 2)));
            }
        }
    }

    /// <summary>
    /// A waveform across <paramref name="rect"/>: each column the loudest and quietest of the sound it plays, found
    /// through <paramref name="toSoundMs"/> (a moment of the result to one of the sound), drawn taller for a quiet sound.
    /// </summary>
    private int DrawWave(DrawingContext context, Pen pen, Rect rect, AudioPeaks? peaks, Func<double, long> toSoundMs)
    {
        if (peaks is not { DurationMs: > 0 })
        {
            return 0;
        }

        var columns = 0;
        var scale = 1 / Math.Max(MIN_NORMALISE_LEVEL, peaks.Loudest);
        var middle = rect.Top + (rect.Height / 2);
        var half = (rect.Height / 2) - 2;
        var from = Math.Max(rect.Left, 0);
        var to = Math.Min(rect.Right, Bounds.Width);
        StreamGeometry wave = new();
        using (var geometry = wave.Open())
        {
            for (var x = from; x < to; x += WAVE_STEP)
            {
                var start = toSoundMs(MsAt(x));
                var end = Math.Max(start + 1, toSoundMs(MsAt(Math.Min(x + WAVE_STEP, to))));
                if (start >= peaks.DurationMs)
                {
                    continue;
                }

                var (minimum, maximum) = peaks.Between(start, end);
                var top = middle - (Math.Min(1, maximum * scale) * half);
                var bottom = middle - (Math.Max(-1, minimum * scale) * half);
                geometry.BeginFigure(new Point(x, top), false);
                geometry.LineTo(new Point(x, Math.Max(bottom, top + 1)));
                geometry.EndFigure(false);
                columns++;
            }
        }

        context.DrawGeometry(null, pen, wave);
        return columns;
    }

    private void CountColumns(SequenceTrackKind kind, int columns) => _drawnWaveColumns[kind] = _drawnWaveColumns.GetValueOrDefault(kind) + columns;

    /// <summary>A part's muted stretches veiled and hatched, and the quiet stretches found marked along its foot.</summary>
    private void DrawSound(DrawingContext context, Palette palette, SequenceSound? sound, Rect rect)
    {
        if (sound == null)
        {
            return;
        }

        foreach (var muted in sound.Muted)
        {
            var left = XAt(muted.StartMs);
            var stretch = new Rect(left, rect.Top, Math.Max(1, XAt(muted.EndMs) - left), rect.Height);
            context.FillRectangle(palette.Veil, stretch);
            DrawHatch(context, stretch, palette.HatchPen);
        }

        foreach (var quiet in sound.Quiet)
        {
            var left = XAt(quiet.StartMs);
            context.FillRectangle(palette.Quiet, new Rect(left, rect.Bottom - MARK_BAND_HEIGHT, Math.Max(1, XAt(quiet.EndMs) - left), MARK_BAND_HEIGHT));
        }
    }

    /// <summary>Where the music starts over: a faint line down the clip at each loop.</summary>
    private void DrawLoopSeams(DrawingContext context, Palette palette, TimelineViewModel timeline, Rect rect)
    {
        foreach (var seam in timeline.Layout.LoopSeamsMs)
        {
            var x = XAt(seam);
            context.DrawLine(palette.SeamPen, new Point(x, rect.Top), new Point(x, rect.Bottom));
        }
    }

    /// <summary>A fade drawn as a ramp shaded at the clip's corner, as long as the fade.</summary>
    private void DrawFades(DrawingContext context, Palette palette, TimelineClipViewModel clip, Rect rect)
    {
        if (clip.CanFadeIn && clip.Item.FadeInMs > 0)
        {
            var x = XAt(clip.StartMs + clip.Item.FadeInMs);
            DrawRamp(context, palette, new Point(rect.Left, rect.Bottom), new Point(x, rect.Top), new Point(rect.Left, rect.Top));
        }

        if (clip.CanFadeOut && clip.Item.FadeOutMs > 0)
        {
            var x = XAt(clip.EndMs - clip.Item.FadeOutMs);
            DrawRamp(context, palette, new Point(rect.Right, rect.Bottom), new Point(x, rect.Top), new Point(rect.Right, rect.Top));
        }
    }

    private static void DrawRamp(DrawingContext context, Palette palette, Point foot, Point top, Point corner)
    {
        StreamGeometry ramp = new();
        using (var geometry = ramp.Open())
        {
            geometry.BeginFigure(foot, true);
            geometry.LineTo(top);
            geometry.LineTo(corner);
            geometry.EndFigure(true);
        }

        context.DrawGeometry(palette.Veil, null, ramp);
        context.DrawLine(palette.HandlePen, foot, top);
    }

    /// <summary>Each cut along V1's top: a block as wide as its transition, or a notch at a plain cut; the selected one outlined.</summary>
    private void DrawCuts(DrawingContext context, Palette palette, TimelineViewModel timeline)
    {
        var lane = TrackRect(SequenceTrackKind.Video);
        foreach (var cut in timeline.Layout.Cuts)
        {
            var (left, right) = CutSpan(cut);
            if (right < 0 || left > Bounds.Width)
            {
                continue;
            }

            var selected = timeline.SelectedCut is { } chosen && chosen.JoinSourceMs == cut.JoinSourceMs;
            if (cut.Transition is { } transition)
            {
                var block = new Rect(left, lane.Top + 1, Math.Max(TRANSITION_MIN_WIDTH, right - left), CUT_STRIP);
                context.DrawRectangle(palette.Transition, selected ? palette.SelectionPen : palette.TransitionPen, block, 3, 3);
                var label = palette.Text(VideoEditorViewModel.ChoiceLabel(transition.Kind), palette.OnAccent);
                if (label.Width + 4 <= block.Width)
                {
                    context.DrawText(label, new Point(block.Left + ((block.Width - label.Width) / 2), block.Top + ((block.Height - label.Height) / 2)));
                }

                continue;
            }

            var x = XAt(cut.AtResultMs);
            context.DrawLine(selected ? palette.SelectionPen : palette.CutPen, new Point(x, lane.Top), new Point(x, lane.Top + CUT_STRIP));
            context.DrawLine(palette.CutPen, new Point(x - CUT_TICK, lane.Top + 1), new Point(x + CUT_TICK, lane.Top + 1));
        }
    }

    /// <summary>The frame's aims: diamonds along V1's foot, the selected one filled.</summary>
    private void DrawKeyframes(DrawingContext context, Palette palette, TimelineViewModel timeline)
    {
        var lane = TrackRect(SequenceTrackKind.Video);
        var y = lane.Bottom - (KEYFRAME_STRIP / 2);
        foreach (var keyframe in timeline.Layout.Keyframes)
        {
            var x = XAt(keyframe.AtResultMs);
            StreamGeometry diamond = new();
            using (var geometry = diamond.Open())
            {
                geometry.BeginFigure(new Point(x, y - KEYFRAME_SIZE), true);
                geometry.LineTo(new Point(x + KEYFRAME_SIZE, y));
                geometry.LineTo(new Point(x, y + KEYFRAME_SIZE));
                geometry.LineTo(new Point(x - KEYFRAME_SIZE, y));
                geometry.EndFigure(true);
            }

            context.DrawGeometry(timeline.SelectedKeyframeId == keyframe.AimId ? palette.Accent : palette.Foreground, palette.HandlePen, diamond);
        }
    }

    /// <summary>Where a dragged clip will go, its new ends, its fade or its volume, until let go.</summary>
    private void DrawDrag(DrawingContext context, Palette palette)
    {
        if (_dragClip is not { } clip || !_moved)
        {
            return;
        }

        var rect = ClipRect(clip);
        switch (_drag)
        {
            case DragMode.Move:
                var left = XAt(_dragMs);
                var ghost = new Rect(left, rect.Top, rect.Width, rect.Height);
                context.DrawRectangle(palette.Ghost, palette.SelectionPen, ghost, CLIP_CORNER, CLIP_CORNER);
                break;
            case DragMode.TrimStart or DragMode.TrimEnd:
                var x = XAt(_dragMs);
                var (from, to) = _drag == DragMode.TrimStart ? (x, rect.Right) : (rect.Left, x);
                context.DrawRectangle(palette.Ghost, palette.SelectionPen, new Rect(Math.Min(from, to), rect.Top, Math.Max(1, Math.Abs(to - from)), rect.Height), CLIP_CORNER, CLIP_CORNER);
                break;
            case DragMode.FadeIn or DragMode.FadeOut:
                var edge = _drag == DragMode.FadeIn ? ClipEdge.Start : ClipEdge.End;
                var length = FadeLength(clip, edge, _dragMs);
                var fadeX = XAt(edge == ClipEdge.Start ? clip.StartMs + length : clip.EndMs - length);
                context.DrawLine(palette.SelectionPen, new Point(edge == ClipEdge.Start ? rect.Left : rect.Right, rect.Bottom), new Point(fadeX, rect.Top));
                break;
            case DragMode.Volume:
                var y = GainY(clip, _dragGain);
                context.DrawLine(palette.SelectionPen, new Point(rect.Left, y), new Point(rect.Right, y));
                var label = palette.Text(string.Format(CultureInfo.CurrentCulture, VOLUME_LABEL_FORMAT, Math.Round(_dragGain * PERCENT)), palette.Foreground);
                var origin = new Point(Math.Clamp(_pressPoint.X, rect.Left, Math.Max(rect.Left, rect.Right - label.Width)), Math.Max(rect.Top, y - label.Height - 1));
                context.DrawRectangle(palette.Chip, null, new Rect(origin, new Size(label.Width, label.Height)).Inflate(2), 3, 3);
                context.DrawText(label, origin);
                break;
        }
    }

    /// <summary>
    /// The ghost of what is dragged from the media panel: where it would land on its track, in its track's colour and
    /// dashed, with what letting go does written on it; a clip going in between V1 clips also shows the caret it goes
    /// in at. Where it can't go the ghost is red and says why.
    /// </summary>
    private void DrawDropGhost(DrawingContext context, Palette palette, TimelineViewModel timeline)
    {
        if (timeline.DropPreview is not { } drop)
        {
            return;
        }

        var lane = TrackRect(drop.Track);
        var rowHeight = RowHeightOf(drop.Track);
        var left = XAt(drop.StartMs);
        var right = Math.Max(left + GHOST_MIN_WIDTH, XAt(drop.EndMs));
        Rect ghost = new(left, lane.Top + 1, right - left, Math.Max(1, rowHeight - 2));
        context.DrawRectangle(drop.IsAccepted ? palette.Fill(drop.Track) : palette.Refused, drop.IsAccepted ? palette.GhostPen : palette.RefusedPen, ghost, CLIP_CORNER, CLIP_CORNER);
        if (drop.IsInsert)
        {
            context.DrawLine(palette.CaretPen, new Point(left, lane.Top - TimelineMetrics.TRACK_GAP), new Point(left, lane.Bottom + TimelineMetrics.TRACK_GAP));
        }

        var label = palette.Text(drop.Text, palette.Foreground);
        var origin = new Point(
            Math.Clamp(left + LABEL_PADDING, LABEL_PADDING, Math.Max(LABEL_PADDING, Bounds.Width - label.Width - LABEL_PADDING)),
            ghost.Top + Math.Max(0, (ghost.Height - label.Height) / 2));
        context.DrawRectangle(palette.Chip, null, new Rect(origin, new Size(label.Width, label.Height)).Inflate(2), 3, 3);
        context.DrawText(label, origin);
    }

    /// <summary>The playhead down the ruler and every track, haloed so it shows over any picture.</summary>
    private void DrawPlayhead(DrawingContext context, Palette palette, TimelineViewModel timeline)
    {
        var at = timeline.PlayheadMs;
        if (at < timeline.Viewport.StartMs || at > timeline.Viewport.EndMs)
        {
            return;
        }

        var x = XAt(at);
        var top = new Point(x, 0);
        var bottom = new Point(x, ContentHeight);
        context.DrawLine(palette.PlayheadHaloPen, top, bottom);
        context.DrawLine(palette.PlayheadPen, top, bottom);
        // The head's shape is made once and moved along: the playhead is drawn on every frame played.
        if (_playheadHead == null)
        {
            _playheadHead = new StreamGeometry();
            using var geometry = _playheadHead.Open();
            geometry.BeginFigure(new Point(-PLAYHEAD_HALF_WIDTH, 0), true);
            geometry.LineTo(new Point(PLAYHEAD_HALF_WIDTH, 0));
            geometry.LineTo(new Point(0, PLAYHEAD_HEAD_HEIGHT));
            geometry.EndFigure(true);
        }

        using (context.PushTransform(Matrix.CreateTranslation(x, 0)))
        {
            context.DrawGeometry(palette.Foreground, palette.HaloPen, _playheadHead);
        }
    }

    /// <summary>The playhead, drawn on a layer of its own over the tracks: as it moves only the line is drawn again.</summary>
    private sealed class PlayheadLayer : Control
    {
        private readonly TrackTimeline _owner;

        public PlayheadLayer(TrackTimeline owner)
        {
            _owner = owner;
            IsHitTestVisible = false;
        }

        public override void Render(DrawingContext context)
        {
            if (_owner.Timeline is { } timeline && _owner.Bounds.Width > 0)
            {
                _owner.DrawPlayhead(context, _owner._palette ??= new Palette(_owner), timeline);
            }
        }
    }

    /// <summary>The theme's brushes and pens, and each track's colour, looked up once per theme rather than on every redraw.</summary>
    private sealed class Palette
    {
        private readonly Dictionary<(string Text, IBrush Brush, double Size), FormattedText> _labels = [];
        private readonly Dictionary<SequenceTrackKind, (IBrush Fill, Pen Outline, Pen Wave)> _tracks = [];

        public Palette(TrackTimeline owner)
        {
            Foreground = owner.ResolveBrush(FOREGROUND_BRUSH_KEY, Colors.White);
            Muted = owner.ResolveBrush(MUTED_BRUSH_KEY, Color.FromRgb(0x8A, 0x90, 0x9C));
            Accent = owner.ResolveBrush(ACCENT_BRUSH_KEY, Color.FromRgb(0x5E, 0xA0, 0xFF));
            Ruler = owner.ResolveBrush(RULER_BRUSH_KEY, Color.FromRgb(0x25, 0x25, 0x25));
            var lane = owner.ResolveBrush(LANE_BRUSH_KEY, Color.FromRgb(0x15, 0x17, 0x1B));
            Lane = WithAlpha(lane, LANE_ALPHA);
            Veil = WithAlpha(lane, VEIL_ALPHA);
            Chip = WithAlpha(Ruler, VEIL_ALPHA);
            Ghost = WithAlpha(Accent, GHOST_ALPHA);
            OnAccent = owner.ResolveBrush(ON_ACCENT_BRUSH_KEY, Color.FromRgb(0x0B, 0x12, 0x20));
            Transition = WithAlpha(Accent, TRANSITION_ALPHA);
            var unthemed = ColorOf(Muted);
            Quiet = owner.ResolveBrush(QUIET_BRUSH_KEY, unthemed);
            var marker = ColorOf(owner.ResolveBrush(MARKER_BRUSH_KEY, unthemed));
            Marker = new ImmutableSolidColorBrush(marker);
            MarkerLinePen = new Pen(new ImmutableSolidColorBrush(Color.FromArgb(MARKER_LINE_ALPHA, marker.R, marker.G, marker.B)), 1);
            MarkerOutlinePen = new Pen(Marker, MARKER_OUTLINE);
            var faint = owner.ResolveBrush(FAINT_BRUSH_KEY, Color.FromRgb(0x5C, 0x62, 0x70));
            var halo = WithAlpha(Ruler, HALO_ALPHA);
            TickPen = new Pen(faint, 1);
            HatchPen = new Pen(faint, 1);
            SeamPen = new Pen(WithAlpha(Foreground, SEAM_ALPHA), 1, new DashStyle(_seamDashes, 0));
            MarkPen = new Pen(Accent, MARK_THICKNESS);
            FocusPen = new Pen(Accent, FOCUS_OUTLINE);
            CutPen = new Pen(Foreground, CUT_THICKNESS);
            TransitionPen = new Pen(Accent, 1);
            HandlePen = new Pen(WithAlpha(lane, OPAQUE), 1);
            VolumePen = new Pen(Foreground, VOLUME_THICKNESS);
            SelectionPen = new Pen(Foreground, SELECTION_OUTLINE);
            PlayheadPen = new Pen(Foreground, PLAYHEAD_THICKNESS);
            PlayheadHaloPen = new Pen(halo, PLAYHEAD_THICKNESS + PLAYHEAD_HALO);
            HaloPen = new Pen(halo, 1);
            TileSeparatorPen = new Pen(WithAlpha(lane, TILE_SEPARATOR_ALPHA), 1);
            var refused = ColorOf(owner.ResolveBrush(REFUSED_BRUSH_KEY, unthemed));
            Refused = new ImmutableSolidColorBrush(Color.FromArgb(REFUSED_ALPHA, refused.R, refused.G, refused.B));
            DashStyle ghostDashes = new(_ghostDashes, 0);
            RefusedPen = new Pen(new ImmutableSolidColorBrush(refused), GHOST_OUTLINE, ghostDashes);
            GhostPen = new Pen(Foreground, GHOST_OUTLINE, ghostDashes);
            CaretPen = new Pen(Accent, CARET_THICKNESS);
            // The tracks' colours are the theme's (AppStyles), as the media panel's waveforms draw them too.
            AddTrack(SequenceTrackKind.Text, ColorOf(owner.ResolveBrush(TEXT_TRACK_BRUSH_KEY, unthemed)));
            AddTrack(SequenceTrackKind.Effects, ColorOf(owner.ResolveBrush(EFFECTS_TRACK_BRUSH_KEY, unthemed)));
            AddTrack(SequenceTrackKind.Video, ColorOf(Accent));
            AddTrack(SequenceTrackKind.RecordingSound, ColorOf(owner.ResolveBrush(SOUND_TRACK_BRUSH_KEY, unthemed)));
            AddTrack(SequenceTrackKind.Music, ColorOf(owner.ResolveBrush(MUSIC_TRACK_BRUSH_KEY, unthemed)));
            AddTrack(SequenceTrackKind.Voice, ColorOf(owner.ResolveBrush(VOICE_TRACK_BRUSH_KEY, unthemed)));
        }

        public IBrush Foreground { get; }

        public IBrush Muted { get; }

        public IBrush Accent { get; }

        public IBrush OnAccent { get; }

        /// <summary>The outline round the timeline while it has focus from the keyboard.</summary>
        public Pen FocusPen { get; }

        public IBrush Ruler { get; }

        public IBrush Lane { get; }

        public IBrush Veil { get; }

        public IBrush Chip { get; }

        public IBrush Ghost { get; }

        public IBrush Transition { get; }

        public IBrush Quiet { get; }

        /// <summary>A marker's flag on the ruler.</summary>
        public IBrush Marker { get; }

        public Pen MarkerLinePen { get; }

        /// <summary>The outline of a marker's flag whose moment was cut away.</summary>
        public Pen MarkerOutlinePen { get; }

        /// <summary>A dragged tile where it can't go.</summary>
        public IBrush Refused { get; }

        public Pen RefusedPen { get; }

        public Pen GhostPen { get; }

        /// <summary>Where a clip dragged in between V1 clips goes in.</summary>
        public Pen CaretPen { get; }

        public Pen TickPen { get; }

        public Pen HatchPen { get; }

        public Pen SeamPen { get; }

        public Pen MarkPen { get; }

        public Pen CutPen { get; }

        public Pen TransitionPen { get; }

        public Pen HandlePen { get; }

        public Pen VolumePen { get; }

        public Pen SelectionPen { get; }

        public Pen PlayheadPen { get; }

        public Pen PlayheadHaloPen { get; }

        public Pen HaloPen { get; }

        public Pen TileSeparatorPen { get; }

        public IBrush Fill(SequenceTrackKind kind) => _tracks[kind].Fill;

        public Pen Outline(SequenceTrackKind kind) => _tracks[kind].Outline;

        public Pen Wave(SequenceTrackKind kind) => _tracks[kind].Wave;

        /// <summary><paramref name="text"/> in a clip's label size, made once.</summary>
        public FormattedText Text(string text, IBrush brush) => MakeText(text, brush, LABEL_FONT_SIZE);

        /// <summary><paramref name="text"/> at <paramref name="size"/>, made once; the cache is emptied when it grows large.</summary>
        public FormattedText MakeText(string text, IBrush brush, double size)
        {
            if (_labels.TryGetValue((text, brush, size), out var made))
            {
                return made;
            }

            if (_labels.Count >= MAX_CACHED_LABELS)
            {
                _labels.Clear();
            }

            made = new FormattedText(text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, Typeface.Default, size, brush);
            _labels[(text, brush, size)] = made;
            return made;
        }

        private static Color ColorOf(IBrush brush) => brush is ISolidColorBrush solid ? solid.Color : Colors.Gray;

        private void AddTrack(SequenceTrackKind kind, Color color) =>
            _tracks[kind] = (
                new ImmutableSolidColorBrush(Color.FromArgb(CLIP_FILL_ALPHA, color.R, color.G, color.B)),
                new Pen(new ImmutableSolidColorBrush(color), 1),
                new Pen(new ImmutableSolidColorBrush(Color.FromArgb(WAVE_ALPHA, color.R, color.G, color.B)), 1));
    }
}
