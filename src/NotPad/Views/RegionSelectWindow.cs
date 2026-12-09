using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using NotPad.Core.Capture;
using NotPad.ViewModels;
using NotPad.Views.Controls;

namespace NotPad.Views;

/// <summary>
/// The capture overlay: a translucent sheet over every monitor. A click takes the whole screen,
/// a drag takes the rectangle, Escape takes nothing.
/// </summary>
/// <remarks>
/// Built in code rather than XAML because it has no data context and three children. Positions
/// are converted from the window's logical units to screen pixels with the window's own render
/// scaling, which is what the capture backends measure in.
/// </remarks>
internal sealed partial class RegionSelectWindow : Window
{
    private IntPtr _previousForeground;
    private const double SHEET_OPACITY = 0.22;
    private const double CLICK_TOLERANCE = 4;
    private const double STROKE = 2;

    private readonly TaskCompletionSource<RegionSelection> _result = new();
    private readonly Border _selection;
    private readonly TextBlock _hint;
    private Point? _pressPoint;
    private PixelRect _union;

    public RegionSelectWindow()
    {
        WindowDecorations = WindowDecorations.None;
        Topmost = true;
        ShowInTaskbar = false;
        CanResize = false;
        ShowActivated = true;
        TransparencyLevelHint = [WindowTransparencyLevel.Transparent];
        Background = new SolidColorBrush(Colors.White, SHEET_OPACITY);
        Cursor = StandardCursors.Get(StandardCursorType.Cross);

        _selection = new Border
        {
            BorderBrush = new SolidColorBrush(Color.FromRgb(0x5E, 0xA0, 0xFF)),
            BorderThickness = new Thickness(STROKE),
            Background = new SolidColorBrush(Colors.Black, 0.10),
            IsVisible = false
        };

        _hint = new TextBlock
        {
            Text = "Click for the whole screen  \u00b7  drag to select an area  \u00b7  Esc to cancel",
            Foreground = new SolidColorBrush(Color.FromRgb(0x12, 0x13, 0x17)),
            Background = new SolidColorBrush(Colors.White, 0.85),
            Padding = new Thickness(14, 8),
            FontSize = 13,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 24, 0, 0)
        };

        var canvas = new Canvas();
        canvas.Children.Add(_selection);

        Content = new Panel { Children = { canvas, _hint } };

        PointerPressed += OnPointerPressed;
        PointerMoved += OnPointerMoved;
        PointerReleased += OnPointerReleased;
        KeyDown += OnKeyDown;
        Closed += (_, _) => _result.TrySetResult(RegionSelection.CancelledSelection);
    }

    /// <summary>Covers every monitor, shows, and resolves when the user has decided.</summary>
    public Task<RegionSelection> SelectAsync(Window owner)
    {
        var union = default(PixelRect);
        var first = true;
        foreach (var screen in owner.Screens.All)
        {
            union = first ? screen.Bounds : union.Union(screen.Bounds);
            first = false;
        }

        _union = union;
        Position = union.Position;
        ApplyLogicalSize(owner.Screens.Primary?.Scaling ?? 1.0);

        if (OperatingSystem.IsWindows())
        {
            _previousForeground = GetForegroundWindow();
        }

        Show();

        // The window takes the scaling of the monitor it mostly lands on, not the primary's; with
        // mixed DPI the first guess leaves part of the desktop uncovered, so size again from its own.
        ApplyLogicalSize(RenderScaling);
        ScalingChanged += (_, _) => ApplyLogicalSize(RenderScaling);

        Activate();
        Focus();

        return _result.Task;
    }

    /// <summary>The logical size that covers <paramref name="union"/> exactly at <paramref name="scaling"/>.</summary>
    internal static Size LogicalSizeFor(PixelRect union, double scaling) =>
        new(union.Width / scaling, union.Height / scaling);

    private void ApplyLogicalSize(double scaling)
    {
        var size = LogicalSizeFor(_union, scaling);
        Width = size.Width;
        Height = size.Height;
    }

    private void OnPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            return;
        }

        _pressPoint = e.GetPosition(this);
        _hint.IsVisible = false;
        e.Pointer.Capture(this);
    }

    private void OnPointerMoved(object? sender, PointerEventArgs e)
    {
        if (_pressPoint is not { } start)
        {
            return;
        }

        var current = e.GetPosition(this);
        var rect = new Rect(start, current).Normalize();
        Canvas.SetLeft(_selection, rect.X);
        Canvas.SetTop(_selection, rect.Y);
        _selection.Width = rect.Width;
        _selection.Height = rect.Height;
        _selection.IsVisible = rect.Width > CLICK_TOLERANCE || rect.Height > CLICK_TOLERANCE;
    }

    private void OnPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_pressPoint is not { } start)
        {
            return;
        }

        e.Pointer.Capture(null);
        var end = e.GetPosition(this);
        var rect = new Rect(start, end).Normalize();
        _pressPoint = null;

        if (rect.Width <= CLICK_TOLERANCE && rect.Height <= CLICK_TOLERANCE)
        {
            Finish(RegionSelection.WholeScreen);
            return;
        }

        var scaling = RenderScaling;
        var region = new CaptureRegion(
            Position.X + (int)Math.Round(rect.X * scaling),
            Position.Y + (int)Math.Round(rect.Y * scaling),
            Math.Max(1, (int)Math.Round(rect.Width * scaling)),
            Math.Max(1, (int)Math.Round(rect.Height * scaling)));

        Finish(new RegionSelection(false, region));
    }

    private void OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            Finish(RegionSelection.CancelledSelection);
        }
    }

    private void Finish(RegionSelection selection)
    {
        _result.TrySetResult(selection);
        Close();

        // Closing an active window hands activation to the next window of the same process, which
        // would pull the shell in front of the application being captured. Give the focus back.
        if (OperatingSystem.IsWindows() && _previousForeground != IntPtr.Zero)
        {
            SetForegroundWindow(_previousForeground);
        }
    }

    [SupportedOSPlatform("windows")]
    [LibraryImport("user32.dll")]
    private static partial IntPtr GetForegroundWindow();

    [SupportedOSPlatform("windows")]
    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetForegroundWindow(IntPtr hwnd);
}
