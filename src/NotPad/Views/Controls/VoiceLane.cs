using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Media;
using NotPad.Core.Recording.Editing;
using NotPad.Core.Recording.Editing.Sound;
using NotPad.ViewModels;

namespace NotPad.Views.Controls;

/// <summary>What a drag on the voice-over lane did.</summary>
internal enum VoiceEdit
{
    Move,
    Trim,
    Volume,
}

/// <summary>A voice-over dragged on its lane: what it was, what it is now, and how it changed.</summary>
internal sealed class VoiceEditedEventArgs(VoiceOver before, VoiceOver after, VoiceEdit kind) : EventArgs
{
    public VoiceOver Before { get; } = before;

    public VoiceOver After { get; } = after;

    public VoiceEdit Kind { get; } = kind;
}

/// <summary>
/// The voice-overs' own lane, on the timeline's time scale: each one a block over where it is spoken, with its waveform,
/// its name and its volume. Drag a block to move it, drag its ends to trim it, drag its line up or down for its volume;
/// a click elsewhere moves the playhead.
/// </summary>
/// <remarks>
/// Voice-overs run in result time, so a cut part shows none (a gap) and a block can span a cut. While dragging, the
/// block's ends snap to the playhead, part edges, marks, captions and the other voice-overs (<see cref="TimelineSnap"/>),
/// shown by a dashed line; Alt drags freely. One drag is one change, applied on release.
/// </remarks>
internal sealed class VoiceLane : Control
{
    private const double LANE_CORNER = 4;
    private const double BLOCK_CORNER = 4;
    private const double BLOCK_INSET = 2;
    private const double EDGE_REACH = 7;
    private const double LINE_REACH = 5;
    private const double PLAYHEAD_THICKNESS = 2;
    private const double LABEL_FONT_SIZE = 10.5;
    private const double LABEL_PADDING = 6;
    private const double DRAG_THRESHOLD = 3;
    private const double HANDLE_WIDTH = 3;
    private const float MIN_NORMALISE_LEVEL = 0.02f;
    private const double NO_PEAKS_LEVEL = 0.5;
    private const byte BLOCK_ALPHA = 0x55;
    private const byte WAVE_ALPHA = 0xD0;
    private const string TRACK_BRUSH_KEY = "TileMediaBackgroundBrush";
    private const string ACCENT_BRUSH_KEY = "AccentForegroundBrush";
    private const string FOREGROUND_BRUSH_KEY = "ForegroundBrush";
    private const string VOLUME_FORMAT = "{0} · {1}%";
    private const double PERCENT = 100;

    /// <summary>The voice's colour: a warm orange apart from the sound lane's blue and the music's green.</summary>
    private static readonly Color _voiceColor = Color.FromRgb(0xF0, 0x8A, 0x3C);

    private static readonly Cursor _moveCursor = new(StandardCursorType.SizeAll);
    private static readonly Cursor _trimCursor = new(StandardCursorType.SizeWestEast);
    private static readonly Cursor _volumeCursor = new(StandardCursorType.SizeNorthSouth);

    public static readonly StyledProperty<EditDecisionList?> EditsProperty =
        AvaloniaProperty.Register<VoiceLane, EditDecisionList?>(nameof(Edits));

    public static readonly StyledProperty<IReadOnlyDictionary<string, AudioPeaks>?> PeaksProperty =
        AvaloniaProperty.Register<VoiceLane, IReadOnlyDictionary<string, AudioPeaks>?>(nameof(Peaks));

    public static readonly StyledProperty<double> DurationMsProperty =
        AvaloniaProperty.Register<VoiceLane, double>(nameof(DurationMs));

    public static readonly StyledProperty<double> PositionMsProperty =
        AvaloniaProperty.Register<VoiceLane, double>(nameof(PositionMs), defaultBindingMode: BindingMode.TwoWay);

    public static readonly StyledProperty<TimelineViewport?> ViewportProperty =
        AvaloniaProperty.Register<VoiceLane, TimelineViewport?>(nameof(Viewport));

    public static readonly StyledProperty<IReadOnlyList<long>?> SnapTargetsProperty =
        AvaloniaProperty.Register<VoiceLane, IReadOnlyList<long>?>(nameof(SnapTargets));

    private enum Grab
    {
        None,
        Seek,
        Move,
        TrimStart,
        TrimEnd,
        Volume,
    }

    private Grab _grab;
    private VoiceOver? _grabbed;
    private VoiceOver? _dragged;
    private double _pressX;
    private long _pressResultMs;
    private bool _moved;
    private long? _snappedMs;

    static VoiceLane()
    {
        AffectsRender<VoiceLane>(EditsProperty, PeaksProperty, DurationMsProperty, PositionMsProperty, ViewportProperty);
    }

    public VoiceLane()
    {
        // The lane's colours come from the theme: a switch to dark or light draws it again in the new ones.
        ActualThemeVariantChanged += (_, _) => InvalidateVisual();
    }
    /// <summary>Raised once a voice-over has been moved, trimmed or made louder or quieter by dragging.</summary>
    public event EventHandler<VoiceEditedEventArgs>? VoiceEdited;

    public EditDecisionList? Edits
    {
        get => GetValue(EditsProperty);
        set => SetValue(EditsProperty, value);
    }

    /// <summary>Each voice-over file's waveform, by path; a file still being read draws as a steady band.</summary>
    public IReadOnlyDictionary<string, AudioPeaks>? Peaks
    {
        get => GetValue(PeaksProperty);
        set => SetValue(PeaksProperty, value);
    }

    public double DurationMs
    {
        get => GetValue(DurationMsProperty);
        set => SetValue(DurationMsProperty, value);
    }

    public double PositionMs
    {
        get => GetValue(PositionMsProperty);
        set => SetValue(PositionMsProperty, value);
    }

    public TimelineViewport? Viewport
    {
        get => GetValue(ViewportProperty);
        set => SetValue(ViewportProperty, value);
    }

    /// <summary>The moments (source time) a dragged end snaps to: edges, marks, captions, other voice-overs.</summary>
    public IReadOnlyList<long>? SnapTargets
    {
        get => GetValue(SnapTargetsProperty);
        set => SetValue(SnapTargetsProperty, value);
    }

    /// <summary>The voice-over drawn under a drag, for tests: the dragged copy while dragging.</summary>
    internal VoiceOver? Dragged => _dragged;

    /// <summary>Where a snapped drag landed, in source time, or null; for tests and the dashed line.</summary>
    internal long? SnappedMs => _snappedMs;

    public override void Render(DrawingContext context)
    {
        var width = Bounds.Width;
        var lane = new Rect(0, 0, width, Bounds.Height);
        context.DrawRectangle(this.ResolveBrush(TRACK_BRUSH_KEY, Color.FromRgb(0x15, 0x17, 0x1B)), null, lane, LANE_CORNER, LANE_CORNER);
        if (Edits is not { } edits || width <= 0 || DurationMs <= 0)
        {
            return;
        }

        var foreground = this.ResolveBrush(FOREGROUND_BRUSH_KEY, Colors.White);
        foreach (var voice in edits.Voices)
        {
            DrawVoice(context, edits, _grabbed?.Id == voice.Id && _dragged != null ? _dragged : voice, foreground);
        }

        var accent = this.ResolveBrush(ACCENT_BRUSH_KEY, Color.FromRgb(0x5E, 0xA0, 0xFF));
        if (_snappedMs is { } snapped)
        {
            TimelineSnap.DrawLine(context, accent, XAt(snapped), lane.Height);
        }

        var playheadX = XAt(PositionMs);
        if (playheadX >= 0 && playheadX <= width)
        {
            context.DrawRectangle(accent, null, new Rect(playheadX - (PLAYHEAD_THICKNESS / 2), 0, PLAYHEAD_THICKNESS, lane.Height));
        }
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        var point = e.GetCurrentPoint(this);
        if (!point.Properties.IsLeftButtonPressed || Edits is not { } edits || DurationMs <= 0)
        {
            return;
        }

        var (grab, voice) = HitTest(edits, point.Position);
        _grab = grab;
        _grabbed = voice;
        _dragged = null;
        _pressX = point.Position.X;
        _pressResultMs = ResultAt(edits, MsAt(point.Position.X));
        _moved = false;
        e.Pointer.Capture(this);
        if (grab == Grab.Seek)
        {
            Seek(point.Position.X);
        }

        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        var position = e.GetPosition(this);
        if (_grab == Grab.None)
        {
            Cursor = Edits is { } edits ? HitTest(edits, position).Grab switch
            {
                Grab.Move => _moveCursor,
                Grab.TrimStart or Grab.TrimEnd => _trimCursor,
                Grab.Volume => _volumeCursor,
                _ => Cursor.Default
            } : Cursor.Default;
            return;
        }

        DragTo(position, TimelineSnap.IsOn(e.KeyModifiers));
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (_grab == Grab.None)
        {
            return;
        }

        DragTo(e.GetPosition(this), TimelineSnap.IsOn(e.KeyModifiers));
        var (grab, before, after) = (_grab, _grabbed, _dragged);
        if (grab is not Grab.Seek && !_moved)
        {
            // A click on a voice-over without a drag moves the playhead there, as anywhere else.
            Seek(e.GetPosition(this).X);
        }

        EndDrag();
        e.Pointer.Capture(null);
        if (_moved && before != null && after != null && after != before)
        {
            var kind = grab switch
            {
                Grab.Move => VoiceEdit.Move,
                Grab.Volume => VoiceEdit.Volume,
                _ => VoiceEdit.Trim
            };
            VoiceEdited?.Invoke(this, new VoiceEditedEventArgs(before, after, kind));
        }
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        EndDrag();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ViewportProperty)
        {
            if (change.OldValue is TimelineViewport old)
            {
                old.Changed -= OnViewportChanged;
            }

            if (change.NewValue is TimelineViewport viewport)
            {
                viewport.Changed += OnViewportChanged;
            }
        }
    }

    /// <summary>Where <paramref name="sourceMs"/> plays in the result; from a cut, where the result goes on after it.</summary>
    internal static long ResultAt(EditDecisionList edits, double sourceMs)
    {
        var at = (long)Math.Round(sourceMs);
        return edits.ToResultMs(at) ?? (edits.NextKeptMs(at) is { } next ? edits.ToResultMs(next) ?? edits.ResultDurationMs : edits.ResultDurationMs);
    }

    /// <summary>
    /// What a drag moves to <paramref name="position"/>: the grabbed voice-over moved, trimmed or made louder, with its
    /// dragged edge snapped when <paramref name="snap"/> allows.
    /// </summary>
    private void DragTo(Point position, bool snap)
    {
        if (Edits is not { } edits)
        {
            return;
        }

        if (_grab == Grab.Seek)
        {
            Seek(position.X);
            return;
        }

        if (_grabbed is not { } voice || (!_moved && Math.Abs(position.X - _pressX) < DRAG_THRESHOLD && _grab != Grab.Volume))
        {
            return;
        }

        _moved = true;
        _snappedMs = null;
        var resultMs = ResultAt(edits, MsAt(position.X));
        switch (_grab)
        {
            case Grab.Move:
                var start = Math.Max(0, voice.AtResultMs + (resultMs - _pressResultMs));
                var startSnap = snap ? SnapResult(edits, start) : null;
                var endSnap = snap ? SnapResult(edits, start + voice.LengthMs) : null;
                if (Closer(edits, startSnap, start, endSnap, start + voice.LengthMs) is var (snappedStart, snappedAt) && snappedStart != null)
                {
                    start = snappedStart.Value;
                    _snappedMs = snappedAt;
                }

                _dragged = voice with { AtResultMs = Math.Max(0, start) };
                break;

            case Grab.TrimStart:
                var newStart = snap && SnapResult(edits, resultMs) is { } trimStart ? Snapped(edits, trimStart) : resultMs;
                _dragged = voice.TrimmedTo(newStart, voice.InResult.EndMs);
                break;

            case Grab.TrimEnd:
                var newEnd = snap && SnapResult(edits, resultMs) is { } trimEnd ? Snapped(edits, trimEnd) : resultMs;
                _dragged = voice.TrimmedTo(voice.AtResultMs, newEnd);
                break;

            case Grab.Volume:
                var level = 1 - ((position.Y - BLOCK_INSET) / Math.Max(1, Bounds.Height - (2 * BLOCK_INSET)));
                _dragged = voice with { Volume = Math.Round(Math.Clamp(level, 0, 1) * VoiceOver.MAX_VOLUME, 2) };
                break;

            default:
                break;
        }

        InvalidateVisual();
    }

    /// <summary>The snap point (source time) nearest the result moment <paramref name="resultMs"/>, within reach.</summary>
    private long? SnapResult(EditDecisionList edits, long resultMs)
    {
        var sourceMs = edits.ToSourceMs(resultMs);
        var others = edits.Voices.Where(other => other.Id != _grabbed?.Id)
            .SelectMany(other => new[] { edits.ToSourceMs(other.AtResultMs), edits.ToSourceMs(other.InResult.EndMs) });
        return TimelineSnap.Nearest(sourceMs, (SnapTargets ?? []).Concat(others), ReachMs(), (long)PositionMs);
    }

    /// <summary>A snap point taken as the result moment it plays at, remembered for the dashed line.</summary>
    private long Snapped(EditDecisionList edits, long sourceMs)
    {
        _snappedMs = sourceMs;
        return ResultAt(edits, sourceMs);
    }

    /// <summary>For a move: whichever end snaps nearer, as the new start, and where the line goes.</summary>
    private static (long? Start, long? At) Closer(EditDecisionList edits, long? startSnap, long start, long? endSnap, long end)
    {
        var startDistance = startSnap is { } s ? Math.Abs(ResultAt(edits, s) - start) : long.MaxValue;
        var endDistance = endSnap is { } e ? Math.Abs(ResultAt(edits, e) - end) : long.MaxValue;
        if (startDistance == long.MaxValue && endDistance == long.MaxValue)
        {
            return (null, null);
        }

        return startDistance <= endDistance
            ? (ResultAt(edits, startSnap!.Value), startSnap)
            : (ResultAt(edits, endSnap!.Value) - (end - start), endSnap);
    }

    private void EndDrag()
    {
        _grab = Grab.None;
        _grabbed = null;
        _dragged = null;
        _snappedMs = null;
        InvalidateVisual();
    }

    /// <summary>What a press at <paramref name="point"/> takes hold of: a voice-over's end, its volume line, its body, or the playhead.</summary>
    private (Grab Grab, VoiceOver? Voice) HitTest(EditDecisionList edits, Point point)
    {
        foreach (var voice in edits.Voices.Reverse())
        {
            var (left, right) = Extent(edits, voice);
            if (point.X < left - EDGE_REACH || point.X > right + EDGE_REACH)
            {
                continue;
            }

            if (Math.Abs(point.X - left) <= EDGE_REACH)
            {
                return (Grab.TrimStart, voice);
            }

            if (Math.Abs(point.X - right) <= EDGE_REACH)
            {
                return (Grab.TrimEnd, voice);
            }

            if (point.X > left && point.X < right)
            {
                return (Math.Abs(point.Y - VolumeY(voice.ClampedVolume)) <= LINE_REACH ? Grab.Volume : Grab.Move, voice);
            }
        }

        return (Grab.Seek, null);
    }

    /// <summary>Where a voice-over is drawn across the lane: from where it starts to where it ends, through any cut.</summary>
    private (double Left, double Right) Extent(EditDecisionList edits, VoiceOver voice) =>
        (XAt(edits.ToSourceMs(voice.AtResultMs)), XAt(edits.ToSourceMs(Math.Min(voice.InResult.EndMs, edits.ResultDurationMs))));

    private void DrawVoice(DrawingContext context, EditDecisionList edits, VoiceOver voice, IBrush foreground)
    {
        var (left, right) = Extent(edits, voice);
        if (right <= 0 || left >= Bounds.Width || right - left < 1)
        {
            return;
        }

        var height = Bounds.Height - (2 * BLOCK_INSET);
        var block = new Rect(left, BLOCK_INSET, right - left, height);
        context.DrawRectangle(new SolidColorBrush(Color.FromArgb(BLOCK_ALPHA, _voiceColor.R, _voiceColor.G, _voiceColor.B)), null, block, BLOCK_CORNER, BLOCK_CORNER);

        // The waveform, at its volume, column by column: a cut column has none of it.
        var peaks = Peaks != null && Peaks.TryGetValue(voice.Path, out var found) ? found : null;
        var normalise = peaks != null && peaks.Loudest >= MIN_NORMALISE_LEVEL ? 1 / peaks.Loudest : 1;
        var middle = block.Center.Y;
        var gain = voice.ClampedVolume / VoiceOver.MAX_VOLUME;
        StreamGeometry geometry = new();
        using (var shape = geometry.Open())
        {
            for (var column = (int)Math.Max(0, Math.Floor(left)); column < Math.Min(Bounds.Width, Math.Ceiling(right)); column++)
            {
                var fromMs = MsAt(column);
                var toMs = MsAt(column + 1);
                if (edits.ToResultMs((long)((fromMs + toMs) / 2)) is not { } resultMs || !voice.InResult.Contains(resultMs))
                {
                    continue;
                }

                var fileMs = voice.FromMs + (resultMs - voice.AtResultMs);
                var level = peaks == null
                    ? NO_PEAKS_LEVEL
                    : Math.Min(1, Math.Max(Math.Abs(peaks.Between(fileMs, fileMs + Math.Max(1, toMs - fromMs)).Maximum), MIN_NORMALISE_LEVEL) * normalise);
                var barHeight = Math.Max(1, level * gain * 2 * (height - 4));
                shape.BeginFigure(new Point(column, middle - (barHeight / 2)), isFilled: true);
                shape.LineTo(new Point(column + 1, middle - (barHeight / 2)));
                shape.LineTo(new Point(column + 1, middle + (barHeight / 2)));
                shape.LineTo(new Point(column, middle + (barHeight / 2)));
                shape.EndFigure(isClosed: true);
            }
        }

        var solid = new SolidColorBrush(Color.FromArgb(WAVE_ALPHA, _voiceColor.R, _voiceColor.G, _voiceColor.B));
        context.DrawGeometry(solid, null, geometry);

        // The ends to trim by, and the volume line to drag.
        context.DrawRectangle(solid, null, new Rect(left, BLOCK_INSET, HANDLE_WIDTH, height), 1, 1);
        context.DrawRectangle(solid, null, new Rect(right - HANDLE_WIDTH, BLOCK_INSET, HANDLE_WIDTH, height), 1, 1);
        var lineY = VolumeY(voice.ClampedVolume);
        context.DrawLine(new Pen(foreground, 1.5), new Point(left + HANDLE_WIDTH, lineY), new Point(right - HANDLE_WIDTH, lineY));

        var label = new FormattedText(
            string.Format(CultureInfo.CurrentCulture, VOLUME_FORMAT, voice.Name, Math.Round(voice.ClampedVolume * PERCENT)),
            CultureInfo.CurrentCulture,
            FlowDirection.LeftToRight,
            Typeface.Default,
            LABEL_FONT_SIZE,
            foreground);
        if (label.Width + (2 * LABEL_PADDING) <= block.Width && label.Height + (2 * BLOCK_INSET) + 1 <= Bounds.Height)
        {
            context.DrawText(label, new Point(left + LABEL_PADDING, BLOCK_INSET + 1));
        }
    }

    /// <summary>Where the volume line sits for <paramref name="volume"/>: the top of the lane at the loudest, the bottom at silence.</summary>
    private double VolumeY(double volume) =>
        BLOCK_INSET + ((1 - (Math.Clamp(volume, 0, VoiceOver.MAX_VOLUME) / VoiceOver.MAX_VOLUME)) * (Bounds.Height - (2 * BLOCK_INSET)));

    private double MsAt(double x)
    {
        var (startMs, lengthMs) = EditTimeline.ShownPart(Viewport, DurationMs);
        return EditTimeline.MsAtX(x, Bounds.Width, startMs, lengthMs);
    }

    private double XAt(double ms)
    {
        var (startMs, lengthMs) = EditTimeline.ShownPart(Viewport, DurationMs);
        return EditTimeline.XAtMs(ms, Bounds.Width, startMs, lengthMs);
    }

    private double ReachMs()
    {
        var (_, lengthMs) = EditTimeline.ShownPart(Viewport, DurationMs);
        return Bounds.Width <= 0 ? 0 : TimelineSnap.REACH_PIXELS * lengthMs / Bounds.Width;
    }

    private void Seek(double x) => PositionMs = Math.Clamp(MsAt(x), 0, DurationMs);

    private void OnViewportChanged(object? sender, EventArgs e) => InvalidateVisual();
}
