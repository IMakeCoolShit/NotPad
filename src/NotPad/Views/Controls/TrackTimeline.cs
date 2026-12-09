using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using NotPad.Core.Recording.Editing.Sequence;
using NotPad.Core.Recording.Editing.Sound;
using NotPad.ViewModels;
using NotPad.ViewModels.Timeline;

namespace NotPad.Views.Controls;

/// <summary>
/// The editor's timeline as every major editor has it: a time ruler over tracks of clips, all in result time, so what
/// was cut is gone and the video track closes up. V3 Text and V2 Effects &amp; drawings above, V1 Video with its pictures,
/// then A1 the recording's sound, A2 Music and A3 Voice-over, each clip drawn where it plays.
/// </summary>
/// <remarks>
/// <para>
/// Drawn by hand, one control for the ruler and every track, so the clips, the cuts and the playhead share one scale
/// with no layout pass between them; the tracks' headers sit beside it, as tall as its rows
/// (<see cref="TimelineMetrics"/>). Everything it draws comes from <see cref="Timeline"/>'s layout, and every gesture
/// goes back to it in result time (<see cref="TimelineViewModel"/>), which turns it into one undo step.
/// </para>
/// <para>
/// Gestures: a click or drag on the ruler moves the playhead; a click on a clip selects just that clip; dragging it
/// moves it (V1 clips change places, closing up behind them), dragging its ends trims it, its round corner handles fade
/// it, and the line across a sound clip sets its volume. A click on a cut selects it, for its transition. With the
/// Razor tool a click on V1 splits there. A double-click opens the clip's properties; a right-click selects what is
/// under the pointer and opens the menu for it. Dragged moments snap to cuts, clip edges and the playhead (hold Alt
/// to drag freely). Ctrl+wheel zooms about the pointer, the wheel scrolls a zoomed view, and a drag taken to either
/// edge scrolls on (<see cref="LaneAutoScroll"/>).
/// </para>
/// </remarks>
internal sealed partial class TrackTimeline : Control
{
    public static readonly StyledProperty<TimelineViewModel?> TimelineProperty =
        AvaloniaProperty.Register<TrackTimeline, TimelineViewModel?>(nameof(Timeline));

    public static readonly StyledProperty<EditorFilmstrip?> FilmstripProperty =
        AvaloniaProperty.Register<TrackTimeline, EditorFilmstrip?>(nameof(Filmstrip));

    public static readonly StyledProperty<AudioPeaks?> SoundPeaksProperty =
        AvaloniaProperty.Register<TrackTimeline, AudioPeaks?>(nameof(SoundPeaks));

    public static readonly StyledProperty<AudioPeaks?> MusicPeaksProperty =
        AvaloniaProperty.Register<TrackTimeline, AudioPeaks?>(nameof(MusicPeaks));

    public static readonly StyledProperty<IReadOnlyDictionary<string, AudioPeaks>?> VoicePeaksProperty =
        AvaloniaProperty.Register<TrackTimeline, IReadOnlyDictionary<string, AudioPeaks>?>(nameof(VoicePeaks));

    public static readonly StyledProperty<string?> SoundStatusProperty =
        AvaloniaProperty.Register<TrackTimeline, string?>(nameof(SoundStatus));

    private readonly LaneAutoScroll _autoScroll;
    private readonly PlayheadLayer _playheadLayer;
    private TimelineViewModel? _watched;

    static TrackTimeline()
    {
        AffectsRender<TrackTimeline>(SoundPeaksProperty, MusicPeaksProperty, VoicePeaksProperty, SoundStatusProperty);
        AffectsMeasure<TrackTimeline>(TimelineProperty);
        FocusableProperty.OverrideDefaultValue<TrackTimeline>(true);
    }

    /// <summary>Redraws in the new theme's colours: everything cached from the old theme is dropped.</summary>
    /// <remarks>The cursors are made here, not in the static constructor, which can run before the platform exists.</remarks>
    public TrackTimeline()
    {
        _autoScroll = new LaneAutoScroll(() => Timeline?.Viewport, DragTo);
        ClipToBounds = true;
        _playheadLayer = new PlayheadLayer(this);
        VisualChildren.Add(_playheadLayer);
        ActualThemeVariantChanged += (_, _) =>
        {
            _palette = null;
            _ruler.Clear();
            InvalidateVisual();
            _playheadLayer.InvalidateVisual();
        };

        // Ahead of the menu's own handler, which is added once the window sets the menu: it opens knowing for what.
        ContextRequested += OnContextRequested;
    }

    /// <summary>Raised once a right-click has selected what is under it and made the menu ready, before it opens.</summary>
    public event EventHandler? MenuRequested;

    /// <summary>The timeline drawn and edited.</summary>
    public TimelineViewModel? Timeline
    {
        get => GetValue(TimelineProperty);
        set => SetValue(TimelineProperty, value);
    }

    /// <summary>The recording's pictures, for V1.</summary>
    public EditorFilmstrip? Filmstrip
    {
        get => GetValue(FilmstripProperty);
        set => SetValue(FilmstripProperty, value);
    }

    /// <summary>The recording's sound, for A1.</summary>
    public AudioPeaks? SoundPeaks
    {
        get => GetValue(SoundPeaksProperty);
        set => SetValue(SoundPeaksProperty, value);
    }

    /// <summary>The music's sound, for A2.</summary>
    public AudioPeaks? MusicPeaks
    {
        get => GetValue(MusicPeaksProperty);
        set => SetValue(MusicPeaksProperty, value);
    }

    /// <summary>Each voice-over's sound by its file, for A3.</summary>
    public IReadOnlyDictionary<string, AudioPeaks>? VoicePeaks
    {
        get => GetValue(VoicePeaksProperty);
        set => SetValue(VoicePeaksProperty, value);
    }

    /// <summary>Why A1 shows no waveform ("No sound", "Loading the sound…"), written across its clips; empty once it shows.</summary>
    public string? SoundStatus
    {
        get => GetValue(SoundStatusProperty);
        set => SetValue(SoundStatusProperty, value);
    }

    /// <summary>True when A1 draws the recording's waveform; for tests.</summary>
    internal bool IsShowingWaveform => SoundPeaks != null;

    /// <summary>Scrolls a zoomed timeline while something is dragged to its edge; for tests.</summary>
    internal LaneAutoScroll AutoScroll => _autoScroll;

    /// <summary>True while the tracks are compact, on a short window.</summary>
    internal bool IsCompact => Timeline?.IsCompactTracks == true;

    /// <summary>How tall the ruler is.</summary>
    internal double RulerHeight => TimelineMetrics.RulerHeight(IsCompact);

    /// <summary>How tall the ruler and every track are, gaps included.</summary>
    internal double ContentHeight =>
        RulerHeight + (Timeline?.Tracks.Sum(track => TimelineMetrics.TrackHeight(track.Kind, track.Rows, track.IsEmpty, IsCompact, Growth)) ?? 0);

    /// <summary>How much taller the tracks are drawn to fill a tall timeline.</summary>
    internal double Growth => Timeline?.TrackGrowth ?? 1;

    /// <summary>How tall one row of the track <paramref name="kind"/> is drawn.</summary>
    internal double RowHeightOf(SequenceTrackKind kind) => TimelineMetrics.RowHeight(kind, Timeline?.TrackOf(kind).IsEmpty ?? false, IsCompact, Growth);

    /// <summary>Where <paramref name="resultMs"/> of the result is drawn, clamped to the track.</summary>
    internal double XAt(double resultMs) => XAtMs(resultMs, Bounds.Width, Timeline?.Viewport);

    /// <summary>The moment of the result under <paramref name="x"/>, clamped to what is shown.</summary>
    internal double MsAt(double x) => MsAtX(x, Bounds.Width, Timeline?.Viewport);

    /// <summary>Where <paramref name="resultMs"/> is drawn in a timeline <paramref name="width"/> wide showing <paramref name="viewport"/>.</summary>
    internal static double XAtMs(double resultMs, double width, TimelineViewport? viewport)
    {
        var usable = Math.Max(0, width - (2 * TimelineMetrics.TRACK_PADDING));
        if (viewport is not { LengthMs: > 0 } shown)
        {
            return TimelineMetrics.TRACK_PADDING;
        }

        return TimelineMetrics.TRACK_PADDING + ((resultMs - shown.StartMs) / shown.LengthMs * usable);
    }

    /// <summary>
    /// The moment under <paramref name="x"/> in a timeline <paramref name="width"/> wide showing <paramref name="viewport"/>;
    /// past either end of what is shown when <paramref name="clamp"/> is false, as a trim dragged out past the ends is.
    /// </summary>
    internal static double MsAtX(double x, double width, TimelineViewport? viewport, bool clamp = true)
    {
        var usable = width - (2 * TimelineMetrics.TRACK_PADDING);
        if (usable <= 0 || viewport is not { LengthMs: > 0 } shown)
        {
            return 0;
        }

        var fraction = (x - TimelineMetrics.TRACK_PADDING) / usable;
        return shown.StartMs + ((clamp ? Math.Clamp(fraction, 0, 1) : fraction) * shown.LengthMs);
    }

    /// <summary>Where the track <paramref name="kind"/> is drawn, every row of it, across the whole width.</summary>
    internal Rect TrackRect(SequenceTrackKind kind)
    {
        var top = RulerHeight;
        foreach (var track in Timeline?.Tracks ?? [])
        {
            var height = TimelineMetrics.RowHeight(track.Kind, track.IsEmpty, IsCompact, Growth) * Math.Max(1, track.Rows);
            if (track.Kind == kind)
            {
                return new Rect(0, top, Bounds.Width, height);
            }

            top += height + TimelineMetrics.TRACK_GAP;
        }

        return default;
    }

    /// <summary>Where <paramref name="clip"/> is drawn: its row of its track, from its start to its end.</summary>
    internal Rect ClipRect(TimelineClipViewModel clip)
    {
        var track = TrackRect(clip.Item.Track);
        var rowHeight = RowHeightOf(clip.Item.Track);
        var left = XAt(clip.StartMs);
        var right = XAt(clip.EndMs);
        return new Rect(left, track.Top + (clip.Row * rowHeight) + 1, Math.Max(1, right - left), rowHeight - 2);
    }

    /// <summary>The middle of the track <paramref name="kind"/>'s first row at <paramref name="resultMs"/>; for tests and the menu.</summary>
    internal Point PointAt(SequenceTrackKind kind, double resultMs)
    {
        var track = TrackRect(kind);
        return new Point(XAt(resultMs), track.Top + (RowHeightOf(kind) / 2));
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        _playheadLayer.Measure(availableSize);
        return new Size(double.IsInfinity(availableSize.Width) ? 0 : availableSize.Width, ContentHeight);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        _playheadLayer.Arrange(new Rect(finalSize));
        return finalSize;
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == IsFocusedProperty)
        {
            InvalidateVisual();
        }
        else if (change.Property == TimelineProperty)
        {
            Watch(VisualRoot != null ? change.NewValue as TimelineViewModel : null);
            ResetDrag();
        }
        else if (change.Property == FilmstripProperty)
        {
            if (change.OldValue is EditorFilmstrip old)
            {
                old.Changed -= OnRedrawNeeded;
            }

            if (change.NewValue is EditorFilmstrip filmstrip && VisualRoot != null)
            {
                filmstrip.Changed += OnRedrawNeeded;
            }

            _wantedThumbnails.Clear();
            InvalidateVisual();
        }
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Watch(Timeline);
        if (Filmstrip is { } filmstrip)
        {
            filmstrip.Changed -= OnRedrawNeeded;
            filmstrip.Changed += OnRedrawNeeded;
        }
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _autoScroll.Stop();
        Watch(null);
        if (Filmstrip is { } filmstrip)
        {
            filmstrip.Changed -= OnRedrawNeeded;
        }
    }

    /// <summary>Follows <paramref name="timeline"/>: its layout, its viewport, its playhead and its selection redraw.</summary>
    private void Watch(TimelineViewModel? timeline)
    {
        if (_watched != null)
        {
            _watched.LayoutChanged -= OnLayoutChanged;
            _watched.PropertyChanged -= OnTimelineChanged;
            _watched.Viewport.Changed -= OnViewportChanged;
            _watched.Editor.PropertyChanged -= OnEditorChanged;
        }

        _watched = timeline;
        if (timeline != null)
        {
            timeline.LayoutChanged += OnLayoutChanged;
            timeline.PropertyChanged += OnTimelineChanged;
            timeline.Viewport.Changed += OnViewportChanged;
            timeline.Editor.PropertyChanged += OnEditorChanged;
        }

        InvalidateMeasure();
        InvalidateVisual();
        _playheadLayer.InvalidateVisual();
    }

    private void OnLayoutChanged(object? sender, EventArgs e)
    {
        InvalidateMeasure();
        InvalidateVisual();
        _playheadLayer.InvalidateVisual();
    }

    private void OnRedrawNeeded(object? sender, EventArgs e) => InvalidateVisual();

    private void OnViewportChanged(object? sender, EventArgs e)
    {
        InvalidateVisual();
        _playheadLayer.InvalidateVisual();
    }

    private void OnTimelineChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(TimelineViewModel.PlayheadMs):
                // Only the line moves: the tracks under it, waveforms and all, are not drawn again.
                _playheadLayer.InvalidateVisual();
                break;
            case nameof(TimelineViewModel.SelectedClip):
            case nameof(TimelineViewModel.SelectedCut):
            case nameof(TimelineViewModel.SelectedKeyframeId):
            case nameof(TimelineViewModel.Tool):
            case nameof(TimelineViewModel.DropPreview):
                InvalidateVisual();
                break;
            case nameof(TimelineViewModel.IsCompactTracks):
            case nameof(TimelineViewModel.TrackGrowth):
                _ruler.Clear();
                InvalidateMeasure();
                InvalidateVisual();
                break;
        }
    }

    /// <summary>The marks are drawn on the ruler too: moving one redraws.</summary>
    private void OnEditorChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(VideoEditorViewModel.InMs):
            case nameof(VideoEditorViewModel.OutMs):
                InvalidateVisual();
                break;
        }
    }

    private void OnContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (Timeline is not { } timeline)
        {
            e.Handled = true;
            return;
        }

        // From the keyboard (Shift+F10 or the menu key) there is no pointer: the menu is for the selected clip, else for
        // V1 at the playhead.
        var point = e.TryGetPosition(this, out var at) ? at
            : timeline.SelectedClip is { } selected ? ClipRect(selected).Center
            : PointAt(SequenceTrackKind.Video, timeline.PlayheadMs);
        var hit = HitTest(point);
        if (!timeline.OpenMenu(hit.Clip, hit.Cut, MsAt(point.X), MARKER_REACH_PIXELS / Math.Max(PixelsPerMs, double.Epsilon)))
        {
            e.Handled = true;
            return;
        }

        MenuRequested?.Invoke(this, EventArgs.Empty);
    }
}
