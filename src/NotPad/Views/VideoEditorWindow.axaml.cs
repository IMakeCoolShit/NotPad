using System.Windows.Input;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using NotPad.ViewModels;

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

        // Tunnelling, so the editor's keys win over whichever button last had focus (Space would press it).
        AddHandler(KeyDownEvent, OnPreviewKeyDown, RoutingStrategies.Tunnel);
        Timeline.SeekStarted += OnSeekStarted;
        Timeline.SeekEnded += OnSeekEnded;
    }

    /// <summary>Closes without asking, for when the app itself is shutting down.</summary>
    internal void CloseWithoutAsking()
    {
        _closeConfirmed = true;
        Close();
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);

        if (_editor != null)
        {
            _editor.Saved -= OnSaved;
        }

        _editor = DataContext as VideoEditorViewModel;
        if (_editor != null)
        {
            _editor.Saved += OnSaved;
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

        if (_closeConfirmed || _editor is not { } editor || !(editor.IsSaving || editor.HasUnsavedEdits))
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

    private void OnSeekStarted(object? sender, EventArgs e) => _editor?.BeginSeek();

    private void OnSeekEnded(object? sender, EventArgs e) => _editor?.EndSeek();

    private void OnCancelClick(object? sender, RoutedEventArgs e) => Close();

    private void OnPreviewKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Handled || _editor is not { } editor)
        {
            return;
        }

        // While saving the overlay owns the window: Escape asks to stop, everything else waits.
        if (editor.IsSaving)
        {
            if (e.Key == Key.Escape)
            {
                e.Handled = true;
                Close();
            }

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

            case Key.Escape:
                e.Handled = true;
                if (editor.InMs.HasValue || editor.OutMs.HasValue)
                {
                    editor.ClearMarksCommand.Execute(null);
                }
                else
                {
                    Close();
                }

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
            (Key.Z, KeyModifiers.Control) => editor.UndoCommand,
            (Key.Y, KeyModifiers.Control) or (Key.Z, KeyModifiers.Control | KeyModifiers.Shift) => editor.RedoCommand,
            (Key.S, KeyModifiers.Control) => editor.SaveCommand,
            _ => null
        };
}
