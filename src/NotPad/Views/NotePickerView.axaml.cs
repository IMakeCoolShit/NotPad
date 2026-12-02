using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using NotPad.ViewModels;

namespace NotPad.Views;

/// <summary>The quick-note box's target picker: a search box over a short list. Behaviour lives in its ViewModel.</summary>
/// <remarks>
/// Keys are taken on the tunnel, before the search box sees them, so Up, Down, Enter and Escape drive the list while
/// the caret stays in the query; nothing else is intercepted, so typing is untouched.
/// </remarks>
public partial class NotePickerView : UserControl
{
    public NotePickerView()
    {
        InitializeComponent();
        AddHandler(KeyDownEvent, OnPreviewKeyDown, RoutingStrategies.Tunnel);
        Results.DoubleTapped += OnResultsDoubleTapped;
    }

    /// <summary>Puts the caret in the search box once layout has run, so the first keystroke is never lost.</summary>
    public void FocusQuery() => Dispatcher.UIThread.Post(() => QueryBox.Focus(), DispatcherPriority.Loaded);

    private void OnPreviewKeyDown(object? sender, KeyEventArgs e)
    {
        if (DataContext is not NotePickerViewModel picker || e.KeyModifiers != KeyModifiers.None)
        {
            return;
        }

        switch (e.Key)
        {
            case Key.Down:
                picker.MoveSelection(1);
                e.Handled = true;
                break;
            case Key.Up:
                picker.MoveSelection(-1);
                e.Handled = true;
                break;
            case Key.Enter:
                picker.PickSelectedCommand.Execute(null);
                e.Handled = true;
                break;
            case Key.Escape:
                picker.CancelCommand.Execute(null);
                e.Handled = true;
                break;
        }
    }

    private void OnResultsDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (DataContext is NotePickerViewModel picker && picker.SelectedItem != null)
        {
            picker.PickSelectedCommand.Execute(null);
            e.Handled = true;
        }
    }
}
