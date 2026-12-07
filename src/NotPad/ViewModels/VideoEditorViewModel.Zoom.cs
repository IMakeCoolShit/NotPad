using CommunityToolkit.Mvvm.Input;
using NotPad.Converters;

namespace NotPad.ViewModels;

/// <summary>
/// Zooming the editor's lanes: one <see cref="TimelineViewport"/> the timeline and the sound lane both draw from, the
/// zoom buttons, and keeping the playhead in sight while playing or stepping.
/// </summary>
internal sealed partial class VideoEditorViewModel
{
    private const string WHOLE_RECORDING_TEXT = "Whole recording";
    private const string SHOWN_RANGE_SEPARATOR = " – ";

    /// <summary>The part of the recording the timeline and the sound lane show.</summary>
    public TimelineViewport Viewport { get; } = new();

    /// <summary>What the lanes show: the whole recording, or the stretch zoomed in on.</summary>
    public string ZoomText => Viewport.IsZoomed
        ? DurationConverter.FormatTenths((long)Viewport.StartMs) + SHOWN_RANGE_SEPARATOR + DurationConverter.FormatTenths((long)Viewport.EndMs)
        : WHOLE_RECORDING_TEXT;

    [RelayCommand(CanExecute = nameof(CanZoomIn))]
    private void ZoomIn() => Viewport.ZoomBy(TimelineViewport.ZOOM_STEP, ZoomAnchorMs());

    [RelayCommand(CanExecute = nameof(IsZoomed))]
    private void ZoomOut() => Viewport.ZoomBy(1 / TimelineViewport.ZOOM_STEP, ZoomAnchorMs());

    [RelayCommand(CanExecute = nameof(IsZoomed))]
    private void ZoomToFit() => Viewport.Fit();

    private bool CanZoomIn() => Viewport.CanZoomIn;

    private bool IsZoomed() => Viewport.IsZoomed;

    /// <summary>The buttons zoom about the playhead when it is in sight, so it stays put; otherwise about the middle.</summary>
    private double ZoomAnchorMs() =>
        PositionMs >= Viewport.StartMs && PositionMs <= Viewport.EndMs ? PositionMs : Viewport.StartMs + (Viewport.LengthMs / 2);

    /// <summary>Wires the viewport to the buttons and the zoom text; called once, from the constructor.</summary>
    private void WatchViewport() => Viewport.Changed += OnViewportChanged;

    private void OnViewportChanged(object? sender, EventArgs e)
    {
        OnPropertyChanged(nameof(ZoomText));
        ZoomInCommand.NotifyCanExecuteChanged();
        ZoomOutCommand.NotifyCanExecuteChanged();
        ZoomToFitCommand.NotifyCanExecuteChanged();
    }
}
