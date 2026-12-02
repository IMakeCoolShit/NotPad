using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using NotPad.ViewModels;

namespace NotPad.Views;

/// <summary>
/// The floating REC pill at the top of the screen while a recording runs: pulse, elapsed time,
/// and a Stop button. It stays on top of everything so the user always knows they are live.
/// </summary>
/// <remarks>
/// <para>
/// On Windows the window is excluded from screen capture, so it is visible to the user and
/// absent from the recording. Other platforms have no such switch and it will appear in the
/// frames, small and at the top edge.
/// </para>
/// <para>
/// <b>Stop is one click per recording.</b> The button disables itself before calling back, and
/// stays disabled while the file is saved. It used to call the panel's toggle: a second click
/// during a slow save found no live session and started a new recording.
/// </para>
/// </remarks>
internal sealed partial class RecordingIndicatorWindow : Window
{
    private const int PILL_WIDTH = 190;
    private const int PILL_HEIGHT = 38;
    private const int TOP_MARGIN = 10;
    private const uint WDA_EXCLUDEFROMCAPTURE = 0x11;
    private const string SAVING_TEXT = "Saving…";
    private const string LAGGING_TOOLTIP = "Recording is falling behind — see the log";
    private const string PULSE_CLASS = "recPulse";

    private static readonly IBrush _background = new SolidColorBrush(Color.FromRgb(0x19, 0x1B, 0x20));
    private static readonly IBrush _recordingBorder = new SolidColorBrush(Color.FromRgb(0xFF, 0x4D, 0x57));
    private static readonly IBrush _laggingBorder = new SolidColorBrush(Color.FromRgb(0xF5, 0xA6, 0x23));

    private readonly Func<Task> _stopAsync;
    private readonly Action<Exception> _onError;
    private readonly TextBlock _elapsed;
    private readonly Ellipse _dot;
    private readonly Border _frame;

    public RecordingIndicatorWindow(Func<Task> stopAsync, Action<Exception> onError)
    {
        _stopAsync = stopAsync;
        _onError = onError;

        WindowDecorations = WindowDecorations.None;
        Topmost = true;
        ShowInTaskbar = false;
        CanResize = false;
        ShowActivated = false;
        Width = PILL_WIDTH;
        Height = PILL_HEIGHT;
        TransparencyLevelHint = [WindowTransparencyLevel.Transparent];
        Background = Brushes.Transparent;

        _dot = new Ellipse { Classes = { PULSE_CLASS }, VerticalAlignment = VerticalAlignment.Center };
        _elapsed = new TextBlock
        {
            Text = "0:00",
            Classes = { "recText" },
            FontSize = 13,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(8, 0, 10, 0)
        };

        StopButton = new Button
        {
            Content = "Stop",
            Classes = { "destructive" },
            Padding = new Thickness(10, 2),
            FontSize = 11.5,
            VerticalAlignment = VerticalAlignment.Center
        };
        StopButton.Click += OnStopClickAsync;

        _frame = new Border
        {
            Background = _background,
            BorderBrush = _recordingBorder,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(PILL_HEIGHT / 2.0),
            Padding = new Thickness(14, 0, 6, 0),
            Child = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                VerticalAlignment = VerticalAlignment.Center,
                Children = { _dot, _elapsed, StopButton }
            }
        };
        Content = _frame;

        Opened += OnOpened;
    }

    internal Button StopButton { get; }

    internal string? ElapsedText => _elapsed.Text;

    public void Apply(RecordingIndicatorState state)
    {
        var saving = state.Mode == RecordingIndicatorMode.Saving;
        _elapsed.Text = saving ? SAVING_TEXT : state.ElapsedText;
        StopButton.IsEnabled = !saving;
        _dot.Classes.Set(PULSE_CLASS, !saving);

        var lagging = state.Mode == RecordingIndicatorMode.Lagging;
        _frame.BorderBrush = lagging ? _laggingBorder : _recordingBorder;
        ToolTip.SetTip(_frame, lagging ? LAGGING_TOOLTIP : null);
    }

    /// <summary>Top centre of the primary monitor, above everything.</summary>
    public void ShowAtTop(Window owner)
    {
        var screen = owner.Screens.Primary ?? owner.Screens.All.FirstOrDefault();
        if (screen != null)
        {
            var area = screen.WorkingArea;
            var widthPx = (int)Math.Round(PILL_WIDTH * screen.Scaling);
            Position = new PixelPoint(area.X + (area.Width - widthPx) / 2, area.Y + TOP_MARGIN);
        }

        Show();
    }

    /// <summary>An event handler, so <c>async void</c>; the one try/catch is its boundary.</summary>
    private async void OnStopClickAsync(object? sender, RoutedEventArgs e)
    {
        if (!StopButton.IsEnabled)
        {
            return;
        }

        StopButton.IsEnabled = false;
        try
        {
            await _stopAsync();
        }
        catch (Exception exception)
        {
            _onError(exception);
        }
    }

    private void OnOpened(object? sender, EventArgs e)
    {
        if (OperatingSystem.IsWindows() && TryGetPlatformHandle() is { } handle)
        {
            SetWindowDisplayAffinity(handle.Handle, WDA_EXCLUDEFROMCAPTURE);
        }
    }

    [SupportedOSPlatform("windows")]
    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetWindowDisplayAffinity(IntPtr hwnd, uint affinity);
}
