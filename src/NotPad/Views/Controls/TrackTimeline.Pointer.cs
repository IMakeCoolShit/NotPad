using Avalonia;
using Avalonia.Input;
using NotPad.Core.Recording.Editing;
using NotPad.Core.Recording.Editing.Sequence;
using NotPad.ViewModels.Timeline;

namespace NotPad.Views.Controls;

/// <summary>What is under the pointer on the timeline, and what a press there starts.</summary>
internal enum TimelineHitKind
{
    /// <summary>Nothing: outside the tracks.</summary>
    None,

    /// <summary>The time ruler: a press moves the playhead.</summary>
    Ruler,

    /// <summary>A track where there is no clip.</summary>
    Empty,

    /// <summary>A clip's middle: a press selects it, a drag moves it.</summary>
    Body,

    /// <summary>A clip's start edge: a drag trims it.</summary>
    StartEdge,

    /// <summary>A clip's end edge: a drag trims it.</summary>
    EndEdge,

    /// <summary>A sound clip's volume line: a drag up or down sets its volume.</summary>
    VolumeLine,

    /// <summary>A clip's fade-in handle, at its top-left corner.</summary>
    FadeIn,

    /// <summary>A clip's fade-out handle, at its top-right corner.</summary>
    FadeOut,

    /// <summary>A cut between two V1 clips, or the transition on it.</summary>
    Cut,

    /// <summary>A frame's aim, a diamond on V1.</summary>
    Keyframe,
}

/// <summary>What is under a point of the timeline.</summary>
internal readonly record struct TimelineHit(TimelineHitKind Kind, TimelineClipViewModel? Clip = null, SequenceCut? Cut = null, Guid? KeyframeId = null);

/// <summary>The timeline's pointer: hit testing, selecting, scrubbing, and the drags that move, trim, fade and set volume.</summary>
internal sealed partial class TrackTimeline
{
    /// <summary>How near, in pixels, a clip's edge has to be to trim it rather than move it.</summary>
    internal const double EDGE_REACH = 6;

    /// <summary>How near, in pixels, the volume line has to be to take hold of it.</summary>
    internal const double LINE_REACH = 4;

    /// <summary>How near, in pixels, a fade handle's middle has to be.</summary>
    internal const double HANDLE_REACH = 7;

    /// <summary>How near, in pixels, a cut has to be to select it, in the strip along V1's top.</summary>
    internal const double CUT_REACH = 6;

    /// <summary>The strip along V1's top where a press means the cut rather than a clip's edge.</summary>
    internal const double CUT_STRIP = 14;

    /// <summary>The strip along V1's bottom where the frame's aims sit.</summary>
    internal const double KEYFRAME_STRIP = 12;

    private const double DRAG_THRESHOLD = 3;

    private DragMode _drag;
    private TimelineClipViewModel? _dragClip;
    private Point _pressPoint;
    private double _pressMs;
    private double _dragMs;
    private double _dragGain;
    private double? _snapMs;
    private bool _moved;
    private bool _snapOn = true;

    private enum DragMode
    {
        None,
        Scrub,
        PendingMove,
        Move,
        TrimStart,
        TrimEnd,
        Volume,
        FadeIn,
        FadeOut,
    }

    /// <summary>The moment the drag is at now, snapped, while a clip is moved or trimmed; for drawing and tests.</summary>
    internal double? DraggedMs => _drag is DragMode.Move or DragMode.TrimStart or DragMode.TrimEnd or DragMode.FadeIn or DragMode.FadeOut ? _dragMs : null;

    /// <summary>The moment the drag last snapped to, or null; for drawing its line and tests.</summary>
    internal double? SnappedMs => _snapMs;

    /// <summary>How many pixels a millisecond of the result takes at the zoom shown: for snapping.</summary>
    internal double PixelsPerMs =>
        Timeline is { Viewport.LengthMs: > 0 } timeline ? (Bounds.Width - (2 * TimelineMetrics.TRACK_PADDING)) / timeline.Viewport.LengthMs : 0;

    /// <summary>What is under <paramref name="point"/>.</summary>
    internal TimelineHit HitTest(Point point)
    {
        if (Timeline is not { } timeline || point.Y < 0 || point.Y > ContentHeight)
        {
            return new TimelineHit(TimelineHitKind.None);
        }

        if (point.Y < RulerHeight)
        {
            return new TimelineHit(TimelineHitKind.Ruler);
        }

        foreach (var track in timeline.Tracks)
        {
            var rect = TrackRect(track.Kind);
            if (point.Y < rect.Top || point.Y >= rect.Bottom)
            {
                continue;
            }

            if (track.Kind == SequenceTrackKind.Video && HitOnVideo(timeline, rect, point) is { } special)
            {
                return special;
            }

            var row = (int)((point.Y - rect.Top) / RowHeightOf(track.Kind));
            foreach (var clip in track.Clips)
            {
                if (clip.Row != row)
                {
                    continue;
                }

                var clipRect = ClipRect(clip);
                if (point.X < clipRect.Left - EDGE_REACH || point.X > clipRect.Right + EDGE_REACH)
                {
                    continue;
                }

                if (HitOnClip(clip, clipRect, point) is { } hit)
                {
                    return hit;
                }
            }

            return new TimelineHit(TimelineHitKind.Empty);
        }

        return new TimelineHit(TimelineHitKind.Empty);
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        if (Timeline?.Viewport is { } viewport
            && viewport.Wheel(e.Delta.X, e.Delta.Y, e.KeyModifiers.HasFlag(KeyModifiers.Control), MsAt(e.GetPosition(this).X)))
        {
            e.Handled = true;
        }
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        var point = e.GetCurrentPoint(this);
        if (!point.Properties.IsLeftButtonPressed || Timeline is not { } timeline || _drag != DragMode.None)
        {
            return;
        }

        var hit = HitTest(point.Position);
        var ms = MsAt(point.Position.X);
        _pressPoint = point.Position;
        _pressMs = ms;
        _moved = false;
        _snapOn = TimelineSnap.IsOn(e.KeyModifiers);
        e.Handled = true;

        if (e.ClickCount == 2 && hit.Clip != null)
        {
            timeline.OpenInInspectorCommand.Execute(hit.Clip);
            return;
        }

        if (timeline.IsRazor && hit.Clip?.Item.Track == SequenceTrackKind.Video)
        {
            timeline.SplitAt(Snap(ms));
            return;
        }

        switch (hit.Kind)
        {
            case TimelineHitKind.Ruler or TimelineHitKind.Empty:
                if (hit.Kind == TimelineHitKind.Empty)
                {
                    timeline.Select(null);
                }

                _drag = DragMode.Scrub;
                timeline.BeginScrub();
                timeline.SeekTo(ms);
                break;
            case TimelineHitKind.Cut:
                timeline.SelectCut(hit.Cut);
                return;
            case TimelineHitKind.Keyframe:
                timeline.SelectKeyframe(hit.KeyframeId);
                return;
            case TimelineHitKind.None:
                return;
            default:
                timeline.Select(hit.Clip);
                if (hit.Clip is not { } clip || clip.Track.IsLocked)
                {
                    return;
                }

                _dragClip = clip;
                _drag = hit.Kind switch
                {
                    TimelineHitKind.Body when clip.CanMove => DragMode.PendingMove,
                    TimelineHitKind.StartEdge => DragMode.TrimStart,
                    TimelineHitKind.EndEdge => DragMode.TrimEnd,
                    TimelineHitKind.VolumeLine => DragMode.Volume,
                    TimelineHitKind.FadeIn => DragMode.FadeIn,
                    TimelineHitKind.FadeOut => DragMode.FadeOut,
                    _ => DragMode.None
                };
                _dragMs = hit.Kind == TimelineHitKind.EndEdge ? clip.EndMs : clip.StartMs;
                _dragGain = clip.Item.Gain;
                break;
        }

        if (_drag != DragMode.None)
        {
            e.Pointer.Capture(this);
        }

        InvalidateVisual();
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        var point = e.GetPosition(this);
        if (_drag == DragMode.None)
        {
            Cursor = CursorFor(HitTest(point).Kind);
            return;
        }

        _snapOn = TimelineSnap.IsOn(e.KeyModifiers);
        if (_drag == DragMode.PendingMove)
        {
            if (Math.Abs(point.X - _pressPoint.X) < DRAG_THRESHOLD)
            {
                return;
            }

            _drag = DragMode.Move;
        }

        if (_drag == DragMode.Volume)
        {
            _moved |= Math.Abs(point.Y - _pressPoint.Y) >= 1;
            _dragGain = GainAtY(_dragClip!, point.Y);
            InvalidateVisual();
            return;
        }

        _autoScroll.Track(point.X, Bounds.Width);
        DragTo(point.X);
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (_drag == DragMode.None)
        {
            return;
        }

        e.Handled = true;
        var (drag, clip, moved, ms, gain) = (_drag, _dragClip, _moved, _dragMs, _dragGain);
        ResetDrag();
        e.Pointer.Capture(null);
        if (Timeline is not { } timeline)
        {
            return;
        }

        if (drag == DragMode.Scrub)
        {
            timeline.EndScrub();
            return;
        }

        // A clip an undo or another edit took away mid-drag is not acted on: its part may be another one now.
        if (clip == null || !moved || !clip.Track.Clips.Contains(clip))
        {
            return;
        }

        _ = drag switch
        {
            DragMode.Move => timeline.MoveClip(clip, ms),
            DragMode.TrimStart => timeline.TrimClip(clip, ClipEdge.Start, ms),
            DragMode.TrimEnd => timeline.TrimClip(clip, ClipEdge.End, ms),
            DragMode.Volume => timeline.SetClipVolume(clip, gain),
            DragMode.FadeIn => timeline.SetFade(clip, ClipEdge.Start, FadeLength(clip, ClipEdge.Start, ms)),
            DragMode.FadeOut => timeline.SetFade(clip, ClipEdge.End, FadeLength(clip, ClipEdge.End, ms)),
            _ => false
        };
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        if (_drag == DragMode.Scrub)
        {
            Timeline?.EndScrub();
        }

        ResetDrag();
    }

    /// <summary>How long a fade dragged to <paramref name="ms"/> from <paramref name="clip"/>'s <paramref name="edge"/> is, up to half the clip.</summary>
    internal static long FadeLength(TimelineClipViewModel clip, ClipEdge edge, double ms)
    {
        var length = edge == ClipEdge.Start ? ms - clip.StartMs : clip.EndMs - ms;
        return (long)Math.Round(Math.Clamp(length, 0, clip.LengthMs / 2));
    }

    /// <summary>The highest gain the volume line of a clip on <paramref name="kind"/> reaches, at the top of the clip.</summary>
    internal static double TopGain(SequenceTrackKind kind) => kind switch
    {
        SequenceTrackKind.Music => BackgroundMusic.MAX_VOLUME,
        SequenceTrackKind.Voice => VoiceOver.MAX_VOLUME,
        _ => SOUND_TOP_GAIN
    };

    /// <summary>Where <paramref name="clip"/>'s volume line is at <paramref name="gain"/>.</summary>
    internal double GainY(TimelineClipViewModel clip, double gain)
    {
        var rect = ClipRect(clip);
        var usable = Math.Max(1, rect.Height - (2 * LINE_INSET));
        return rect.Bottom - LINE_INSET - (Math.Clamp(gain / TopGain(clip.Item.Track), 0, 1) * usable);
    }

    /// <summary>The gain at <paramref name="y"/> on <paramref name="clip"/>'s volume line, to a whole percent.</summary>
    internal double GainAtY(TimelineClipViewModel clip, double y)
    {
        var rect = ClipRect(clip);
        var usable = Math.Max(1, rect.Height - (2 * LINE_INSET));
        return Math.Round(Math.Clamp((rect.Bottom - LINE_INSET - y) / usable, 0, 1) * TopGain(clip.Item.Track), 2);
    }

    /// <summary>Where the fade-in (or fade-out) handle of <paramref name="clip"/> is drawn, in from its edge by the fade.</summary>
    internal Point FadeHandle(TimelineClipViewModel clip, ClipEdge edge)
    {
        var rect = ClipRect(clip);
        var x = edge == ClipEdge.Start
            ? XAt(clip.StartMs + clip.Item.FadeInMs) + HANDLE_RADIUS
            : XAt(clip.EndMs - clip.Item.FadeOutMs) - HANDLE_RADIUS;
        return new Point(Math.Clamp(x, rect.Left + HANDLE_RADIUS, rect.Right - HANDLE_RADIUS), rect.Top + HANDLE_RADIUS + 1);
    }

    /// <summary>A cut or an aim on V1, which win over the clips' edges in their strips; null for neither.</summary>
    private TimelineHit? HitOnVideo(TimelineViewModel timeline, Rect rect, Point point)
    {
        if (point.Y < rect.Top + CUT_STRIP)
        {
            SequenceCut? nearest = null;
            var best = CUT_REACH;
            foreach (var cut in timeline.Layout.Cuts)
            {
                var (left, right) = CutSpan(cut);
                var distance = point.X < left ? left - point.X : point.X > right ? point.X - right : 0;
                if (distance <= best)
                {
                    best = distance;
                    nearest = cut;
                }
            }

            if (nearest != null)
            {
                return new TimelineHit(TimelineHitKind.Cut, Cut: nearest);
            }
        }

        if (point.Y > rect.Bottom - KEYFRAME_STRIP)
        {
            foreach (var keyframe in timeline.Layout.Keyframes)
            {
                if (Math.Abs(XAt(keyframe.AtResultMs) - point.X) <= KEYFRAME_SIZE)
                {
                    return new TimelineHit(TimelineHitKind.Keyframe, KeyframeId: keyframe.AimId);
                }
            }
        }

        return null;
    }

    /// <summary>What part of <paramref name="clip"/> is under <paramref name="point"/>; null when it is beside it.</summary>
    private TimelineHit? HitOnClip(TimelineClipViewModel clip, Rect rect, Point point)
    {
        if (clip.CanFadeIn && Distance(FadeHandle(clip, ClipEdge.Start), point) <= HANDLE_REACH)
        {
            return new TimelineHit(TimelineHitKind.FadeIn, clip);
        }

        if (clip.CanFadeOut && Distance(FadeHandle(clip, ClipEdge.End), point) <= HANDLE_REACH)
        {
            return new TimelineHit(TimelineHitKind.FadeOut, clip);
        }

        // A narrow clip keeps a middle to take hold of: its edges reach in no further than a third of it.
        var reach = Math.Min(EDGE_REACH, rect.Width / 3);
        if (clip.CanTrim && Math.Abs(point.X - rect.Left) <= reach)
        {
            return new TimelineHit(TimelineHitKind.StartEdge, clip);
        }

        if (clip.CanTrim && Math.Abs(point.X - rect.Right) <= reach)
        {
            return new TimelineHit(TimelineHitKind.EndEdge, clip);
        }

        if (point.X < rect.Left || point.X > rect.Right)
        {
            return null;
        }

        if (clip.HasVolumeLine && Math.Abs(point.Y - GainY(clip, clip.Item.Gain)) <= LINE_REACH)
        {
            return new TimelineHit(TimelineHitKind.VolumeLine, clip);
        }

        return new TimelineHit(TimelineHitKind.Body, clip);
    }

    /// <summary>Where the cut is drawn across: its transition's overlap, or a line at a plain cut.</summary>
    private (double Left, double Right) CutSpan(SequenceCut cut)
    {
        var x = XAt(cut.AtResultMs);
        if (cut.Transition is not { } transition)
        {
            return (x, x);
        }

        var half = Math.Max(TRANSITION_MIN_WIDTH / 2, (XAt(cut.AtResultMs + (transition.LengthMs / 2.0)) - XAt(cut.AtResultMs - (transition.LengthMs / 2.0))) / 2);
        return (x - half, x + half);
    }

    /// <summary>The drag goes on at <paramref name="x"/>: also called by auto-scroll as the view moves under a still pointer.</summary>
    private void DragTo(double x)
    {
        if (Timeline is not { } timeline)
        {
            return;
        }

        var ms = MsAt(x);
        _moved |= Math.Abs(x - _pressPoint.X) >= 1;
        switch (_drag)
        {
            case DragMode.Scrub:
                timeline.SeekTo(ms);
                break;
            case DragMode.Move when _dragClip is { } clip:
                // Either end of the clip can land on a snap point; the nearer one does.
                var start = clip.StartMs + (ms - _pressMs);
                var end = start + clip.LengthMs;
                var snappedStart = Snap(start);
                var startSnap = _snapMs;
                var snappedEnd = Snap(end);
                var endSnap = _snapMs;
                if (startSnap != null && (endSnap == null || Math.Abs(snappedStart - start) <= Math.Abs(snappedEnd - end)))
                {
                    (_dragMs, _snapMs) = (snappedStart, startSnap);
                }
                else
                {
                    (_dragMs, _snapMs) = endSnap != null ? (snappedEnd - clip.LengthMs, endSnap) : (start, null);
                }

                break;
            case DragMode.TrimStart or DragMode.TrimEnd when _dragClip?.Part != null:
                // A part's edge dragged out past either end of the timeline brings back footage trimmed off there.
                _dragMs = Snap(MsAtX(x, Bounds.Width, timeline.Viewport, clamp: false));
                break;
            case DragMode.TrimStart or DragMode.TrimEnd or DragMode.FadeIn or DragMode.FadeOut:
                _dragMs = _drag is DragMode.FadeIn or DragMode.FadeOut ? ms : Snap(ms);
                break;
        }

        InvalidateVisual();
    }

    /// <summary><paramref name="ms"/> snapped, as the timeline snaps it, unless Alt is held; remembers where it snapped for the line.</summary>
    private double Snap(double ms)
    {
        if (Timeline is not { } timeline || !_snapOn)
        {
            _snapMs = null;
            return ms;
        }

        var snapped = timeline.Snap(ms, PixelsPerMs);
        _snapMs = snapped != ms ? snapped : null;
        return snapped;
    }

    private void ResetDrag()
    {
        _autoScroll.Stop();
        _drag = DragMode.None;
        _dragClip = null;
        _snapMs = null;
        _moved = false;
        InvalidateVisual();
    }

    private Cursor? CursorFor(TimelineHitKind kind) => kind switch
    {
        TimelineHitKind.StartEdge or TimelineHitKind.EndEdge or TimelineHitKind.FadeIn or TimelineHitKind.FadeOut => _resizeCursor,
        TimelineHitKind.VolumeLine => _volumeCursor,
        TimelineHitKind.Body when Timeline?.IsRazor == true => _razorCursor,
        TimelineHitKind.Ruler => _scrubCursor,
        _ => null
    };

    private static double Distance(Point a, Point b) => Math.Sqrt(((a.X - b.X) * (a.X - b.X)) + ((a.Y - b.Y) * (a.Y - b.Y)));
}
