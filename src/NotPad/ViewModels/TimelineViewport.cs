using CommunityToolkit.Mvvm.ComponentModel;

namespace NotPad.ViewModels;

/// <summary>
/// The part of the recording the editor's lanes show: one start and length shared by the timeline and the sound lane,
/// so the two zoom and scroll together and a sound always sits under its moment.
/// </summary>
/// <remarks>
/// Fit (the whole recording) until zoomed. Zooming keeps the moment under the pointer, or the playhead, where it is on
/// screen; the shown part never runs off either end of the recording and is never shorter than
/// <see cref="MIN_VISIBLE_MS"/>. While playing, <see cref="Reveal"/> pages on when the playhead nears the right edge,
/// so it stays in sight without the lanes sliding under it every frame.
/// </remarks>
internal sealed class TimelineViewport : ObservableObject
{
    /// <summary>The shortest stretch the lanes zoom in to: a second, where single frames are far apart.</summary>
    internal const double MIN_VISIBLE_MS = 1_000;

    /// <summary>How much one zoom button press, or one wheel notch, zooms by.</summary>
    internal const double ZOOM_STEP = 2;

    /// <summary>Where the playhead lands, as a share of the shown length, when the lanes page on to keep it in sight.</summary>
    internal const double FOLLOW_LEAD = 0.1;

    /// <summary>How near the right edge, as a share of the shown length, the playhead may get before the lanes page on.</summary>
    private const double FOLLOW_EDGE = 0.95;

    /// <summary>How far one scroll-wheel notch moves a zoomed view, as a share of the shown length.</summary>
    private const double WHEEL_SCROLL_SHARE = 0.1;

    /// <summary>A length within this of the whole recording counts as fit: rounding must not leave it "zoomed".</summary>
    private const double FIT_TOLERANCE_MS = 0.5;

    private double _startMs;

    /// <summary>Raised once per change of the shown part, after its properties; the lanes redraw on it.</summary>
    public event EventHandler? Changed;

    /// <summary>The whole recording's length; zero before it is open.</summary>
    public double DurationMs { get; private set; }

    /// <summary>The first moment shown. Setting it scrolls, within the recording.</summary>
    public double StartMs
    {
        get => _startMs;
        set => Show(value, LengthMs);
    }

    /// <summary>How much is shown; the whole recording when not zoomed.</summary>
    public double LengthMs { get; private set; }

    public double EndMs => StartMs + LengthMs;

    /// <summary>How far <see cref="StartMs"/> can scroll: the scroll bar's maximum.</summary>
    public double MaxStartMs => Math.Max(0, DurationMs - LengthMs);

    public bool IsZoomed => DurationMs > 0 && LengthMs < DurationMs - FIT_TOLERANCE_MS;

    public bool CanZoomIn => DurationMs > 0 && LengthMs > ShortestMs + FIT_TOLERANCE_MS;

    /// <summary>The shortest the shown part can be: a second, or the whole recording if that is shorter.</summary>
    private double ShortestMs => Math.Min(MIN_VISIBLE_MS, DurationMs);

    /// <summary>Shows the whole of a recording <paramref name="durationMs"/> long.</summary>
    public void Reset(double durationMs)
    {
        DurationMs = Math.Max(0, durationMs);
        OnPropertyChanged(nameof(DurationMs));
        Show(0, DurationMs, force: true);
    }

    /// <summary>
    /// The length shown over changed to <paramref name="durationMs"/> (an edit made the result shorter or longer): a
    /// view showing everything goes on showing everything, a zoomed one keeps its zoom and start, kept within the new
    /// length, so the timeline does not jump under the pointer on every edit.
    /// </summary>
    public void Rebase(double durationMs)
    {
        var wasZoomed = IsZoomed;
        DurationMs = Math.Max(0, durationMs);
        OnPropertyChanged(nameof(DurationMs));
        if (wasZoomed)
        {
            Show(StartMs, LengthMs, force: true);
        }
        else
        {
            Show(0, DurationMs, force: true);
        }
    }

    /// <summary>Shows the whole recording again.</summary>
    public void Fit() => Show(0, DurationMs);

    /// <summary>
    /// Zooms in (<paramref name="factor"/> above 1) or out, keeping <paramref name="anchorMs"/> where it is on screen.
    /// </summary>
    public void ZoomBy(double factor, double anchorMs)
    {
        if (DurationMs <= 0 || factor <= 0 || LengthMs <= 0)
        {
            return;
        }

        var length = Math.Clamp(LengthMs / factor, ShortestMs, DurationMs);
        var anchor = Math.Clamp(anchorMs, StartMs, EndMs);
        var share = (anchor - StartMs) / LengthMs;
        Show(anchor - (share * length), length);
    }

    /// <summary>
    /// Shows from <paramref name="startMs"/> to <paramref name="endMs"/>, kept within the recording and never shorter
    /// than <see cref="MIN_VISIBLE_MS"/> (a shorter span is shown in the middle of a second).
    /// </summary>
    public void ShowRange(double startMs, double endMs)
    {
        if (DurationMs <= 0 || endMs <= startMs)
        {
            return;
        }

        var length = Math.Clamp(endMs - startMs, ShortestMs, DurationMs);
        Show(((startMs + endMs) / 2) - (length / 2), length);
    }

    /// <summary>Moves the shown part by <paramref name="deltaMs"/>, within the recording.</summary>
    public void ScrollBy(double deltaMs) => Show(StartMs + deltaMs, LengthMs);

    /// <summary>
    /// A mouse wheel over a lane: with Ctrl it zooms about <paramref name="anchorMs"/>, otherwise it scrolls a zoomed
    /// view (the sideways wheel too). False when it did nothing, so the wheel can go on to whatever is behind.
    /// </summary>
    public bool Wheel(double deltaX, double deltaY, bool zoom, double anchorMs)
    {
        if (DurationMs <= 0)
        {
            return false;
        }

        if (zoom)
        {
            if (deltaY == 0)
            {
                return false;
            }

            ZoomBy(Math.Pow(ZOOM_STEP, Math.Clamp(deltaY, -1, 1)), anchorMs);
            return true;
        }

        var notches = deltaX != 0 ? deltaX : deltaY;
        if (!IsZoomed || notches == 0)
        {
            return false;
        }

        // Wheel up or left goes back in time, as a horizontal scroll bar does.
        ScrollBy(-notches * LengthMs * WHEEL_SCROLL_SHARE);
        return true;
    }

    /// <summary>
    /// Keeps <paramref name="positionMs"/> in sight. While <paramref name="playing"/>, the lanes page on once the playhead
    /// nears the right edge; otherwise a playhead moved out of sight (a step, Home or End) is brought back to the middle.
    /// </summary>
    public void Reveal(double positionMs, bool playing)
    {
        if (!IsZoomed)
        {
            return;
        }

        if (playing)
        {
            if (positionMs < StartMs || positionMs > StartMs + (LengthMs * FOLLOW_EDGE))
            {
                Show(positionMs - (LengthMs * FOLLOW_LEAD), LengthMs);
            }

            return;
        }

        if (positionMs < StartMs || positionMs > EndMs)
        {
            Show(positionMs - (LengthMs / 2), LengthMs);
        }
    }

    private void Show(double startMs, double lengthMs, bool force = false)
    {
        var length = DurationMs <= 0 ? 0 : Math.Clamp(lengthMs, ShortestMs, DurationMs);
        var start = Math.Clamp(startMs, 0, Math.Max(0, DurationMs - length));
        if (!force && start == StartMs && length == LengthMs)
        {
            return;
        }

        var lengthChanged = length != LengthMs;
        _startMs = start;
        LengthMs = length;
        OnPropertyChanged(nameof(StartMs));
        OnPropertyChanged(nameof(EndMs));
        if (lengthChanged || force)
        {
            OnPropertyChanged(nameof(LengthMs));
            OnPropertyChanged(nameof(MaxStartMs));
            OnPropertyChanged(nameof(IsZoomed));
            OnPropertyChanged(nameof(CanZoomIn));
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }
}
