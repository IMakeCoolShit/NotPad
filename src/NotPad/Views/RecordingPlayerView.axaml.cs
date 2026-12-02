using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using NotPad.ViewModels;

namespace NotPad.Views;

/// <summary>The frame surface and the transport bar for a recording.</summary>
/// <remarks>
/// <para>
/// The only code-behind is the scrub handshake. A slider bound two-way to a position that a
/// 16 ms timer is also writing fights itself: the thumb jumps back under the user's finger on
/// every tick. Telling the ViewModel when a drag starts and ends lets it stop the clock for the
/// duration, which is the only place that knowledge can live.
/// </para>
/// <para>
/// The handlers are attached in the tunnelling phase because the slider's own thumb handles the
/// pointer events and marks them handled before they bubble.
/// </para>
/// </remarks>
public partial class RecordingPlayerView : UserControl
{
    public RecordingPlayerView()
    {
        InitializeComponent();

        ScrubSlider.AddHandler(PointerPressedEvent, OnScrubPressed, RoutingStrategies.Tunnel);
        ScrubSlider.AddHandler(PointerReleasedEvent, OnScrubReleased, RoutingStrategies.Tunnel);
        ScrubSlider.AddHandler(PointerCaptureLostEvent, OnScrubCaptureLost, RoutingStrategies.Tunnel);
    }

    private void OnScrubPressed(object? sender, PointerPressedEventArgs e) =>
        (DataContext as RecordingPlayerViewModel)?.BeginSeek();

    private void OnScrubReleased(object? sender, PointerReleasedEventArgs e) =>
        (DataContext as RecordingPlayerViewModel)?.EndSeek();

    private void OnScrubCaptureLost(object? sender, PointerCaptureLostEventArgs e) =>
        (DataContext as RecordingPlayerViewModel)?.EndSeek();
}
