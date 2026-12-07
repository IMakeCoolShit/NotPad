using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using NotPad.ViewModels;
using NotPad.Views.Controls;

namespace NotPad.Views;

/// <summary>
/// The recording editor: a preview, a timeline to mark and cut on, and a save that writes a new recording beside the
/// original. Closing with unsaved cuts, or mid-save, asks first.
/// </summary>
public partial class VideoEditorWindow : Window
{
    private VideoEditorViewModel? _editor;
    private bool _closeConfirmed;
    private bool _confirming;

    public VideoEditorWindow()
    {
        InitializeComponent();
        WindowIconLoader.Apply(this);

        // Tunnelling, so the editor's single keys win over whichever button last had focus (Space would press it).
        // The Ctrl shortcuts and Escape are the window's KeyBindings.
        AddHandler(KeyDownEvent, OnPreviewKeyDown, RoutingStrategies.Tunnel);
        Timeline.SeekStarted += OnSeekStarted;
        Timeline.SeekEnded += OnSeekEnded;
        Timeline.TrimRequested += OnTrimRequested;
    }

    /// <summary>Closes without asking, for when the app itself is shutting down.</summary>
    internal void CloseWithoutAsking()
    {
        _closeConfirmed = true;
        Close();
    }

    /// <summary>
    /// Centres the window on <paramref name="launcher"/>'s screen, shrunk to fit its working area, so it opens where the
    /// user clicked rather than on the primary monitor.
    /// </summary>
    internal void PlaceOnScreenOf(Window launcher)
    {
        var screen = launcher.Screens.ScreenFromWindow(launcher) ?? launcher.Screens.Primary;
        if (screen == null)
        {
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            return;
        }

        var area = screen.WorkingArea;
        var scaling = screen.Scaling;
        Width = Math.Max(MinWidth, Math.Min(Width, area.Width / scaling));
        Height = Math.Max(MinHeight, Math.Min(Height, area.Height / scaling));
        Position = new PixelPoint(
            area.X + Math.Max(0, (area.Width - (int)(Width * scaling)) / 2),
            area.Y + Math.Max(0, (area.Height - (int)(Height * scaling)) / 2));
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);

        if (_editor != null)
        {
            _editor.Saved -= OnSaved;
            _editor.CloseRequested -= OnCloseRequested;
        }

        _editor = DataContext as VideoEditorViewModel;
        if (_editor != null)
        {
            _editor.Saved += OnSaved;
            _editor.CloseRequested += OnCloseRequested;
        }
    }

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        _editor?.LoadCommand.Execute(null);
    }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        base.OnClosing(e);

        if (_closeConfirmed || _editor is not { NeedsCloseConfirmation: true } editor)
        {
            return;
        }

        e.Cancel = true;
        if (!_confirming)
        {
            _ = ConfirmThenCloseAsync(editor);
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        base.OnClosed(e);

        Timeline.SeekStarted -= OnSeekStarted;
        Timeline.SeekEnded -= OnSeekEnded;
        Timeline.TrimRequested -= OnTrimRequested;
        var editor = _editor;
        DataContext = null;
        editor?.Dispose();
    }

    private async Task ConfirmThenCloseAsync(VideoEditorViewModel editor)
    {
        _confirming = true;
        try
        {
            if (!await editor.ConfirmCloseAsync())
            {
                return;
            }
        }
        finally
        {
            _confirming = false;
        }

        _closeConfirmed = true;
        Close();
    }

    private void OnSaved(object? sender, EventArgs e)
    {
        _closeConfirmed = true;
        Close();
    }

    private void OnCloseRequested(object? sender, EventArgs e) => Close();

    private void OnSeekStarted(object? sender, EventArgs e) => _editor?.BeginSeek();

    private void OnSeekEnded(object? sender, EventArgs e) => _editor?.EndSeek();

    private void OnTrimRequested(object? sender, TrimRequestedEventArgs e) => _editor?.TrimEnds(e.Range.StartMs, e.Range.EndMs);

    private void OnCloseClick(object? sender, RoutedEventArgs e) => Close();

    private void OnPreviewKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Handled || _editor is not { } editor)
        {
            return;
        }

        // While saving the overlay owns the window: Escape (a key binding) asks to stop, everything else waits.
        if (editor.IsSaving)
        {
            e.Handled = e.Key != Key.Escape;
            return;
        }

        var command = MapKey(editor, e.Key, e.KeyModifiers);
        if (command != null)
        {
            e.Handled = true;
            if (command.CanExecute(null))
            {
                command.Execute(null);
            }

            return;
        }

        if (e.KeyModifiers != KeyModifiers.None)
        {
            return;
        }

        switch (e.Key)
        {
            case Key.Home:
                e.Handled = true;
                editor.SeekTo(0);
                break;

            case Key.End:
                e.Handled = true;
                editor.SeekTo(editor.DurationMs);
                break;

            default:
                break;
        }
    }

    private static ICommand? MapKey(VideoEditorViewModel editor, Key key, KeyModifiers modifiers) =>
        (key, modifiers) switch
        {
            (Key.Space, KeyModifiers.None) => editor.TogglePlayCommand,
            (Key.I, KeyModifiers.None) => editor.MarkInCommand,
            (Key.O, KeyModifiers.None) => editor.MarkOutCommand,
            (Key.T, KeyModifiers.None) => editor.TrimToSelectionCommand,
            (Key.Delete, KeyModifiers.None) or (Key.Back, KeyModifiers.None) => editor.CutSelectionCommand,
            (Key.Left, KeyModifiers.None) => editor.StepBackCommand,
            (Key.Right, KeyModifiers.None) => editor.StepForwardCommand,
            (Key.Left, KeyModifiers.Shift) => editor.JumpBackCommand,
            (Key.Right, KeyModifiers.Shift) => editor.JumpForwardCommand,
            (Key.Left, KeyModifiers.Control) or (Key.OemComma, KeyModifiers.None) => editor.PreviousEditPointCommand,
            (Key.Right, KeyModifiers.Control) or (Key.OemPeriod, KeyModifiers.None) => editor.NextEditPointCommand,
            (Key.OemPlus, KeyModifiers.None or KeyModifiers.Shift) or (Key.Add, KeyModifiers.None) => editor.ZoomInCommand,
            (Key.OemMinus, KeyModifiers.None) or (Key.Subtract, KeyModifiers.None) => editor.ZoomOutCommand,
            (Key.D0, KeyModifiers.None) or (Key.NumPad0, KeyModifiers.None) => editor.ZoomToFitCommand,
            _ => null
        };
}
