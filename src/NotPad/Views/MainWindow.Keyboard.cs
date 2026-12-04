using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using NotPad.ViewModels;

namespace NotPad.Views;

public partial class MainWindow
{
    /// <summary>The window's KeyBindings, parked while the switcher is open; they fire even on handled keys.</summary>
    private KeyBinding[]? _parkedKeyBindings;

    private void OnWindowTunnelKeyDown(object? sender, KeyEventArgs e)
    {
        if (_viewModel == null || _viewModel.Switcher.IsOpen)
        {
            return;
        }

        if (e.KeyModifiers == KeyModifiers.Alt && (e.Key == Key.Left || e.Key == Key.Right))
        {
            // A text box keeps Alt+arrow for itself (word jump); everywhere else, the editor included, it is Back/Forward,
            // handled even with nowhere to go so the editor's caret never moves instead.
            if ((e.Source as Visual)?.FindAncestorOfType<TextBox>(includeSelf: true) != null)
            {
                return;
            }

            ExecuteHistoryStep(back: e.Key == Key.Left);
            e.Handled = true;
            return;
        }

        if (!e.KeyModifiers.HasFlag(KeyModifiers.Control) || e.KeyModifiers.HasFlag(KeyModifiers.Alt))
        {
            return;
        }

        var shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
        switch (e.Key)
        {
            case Key.Tab when shift:
            case Key.PageUp when !shift:
                _viewModel.SelectPreviousTabCommand.Execute(null);
                break;

            case Key.Tab:
            case Key.PageDown when !shift:
                _viewModel.SelectNextTabCommand.Execute(null);
                break;

            case >= Key.D1 and <= Key.D9 when !shift:
                _viewModel.SelectTabAtCommand.Execute(e.Key - Key.D0);
                break;

            case >= Key.NumPad1 and <= Key.NumPad9 when !shift:
                _viewModel.SelectTabAtCommand.Execute(e.Key - Key.NumPad0);
                break;

            default:
                return;
        }

        e.Handled = true;
    }

    private void OnWindowPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_viewModel == null || _viewModel.Switcher.IsOpen)
        {
            return;
        }

        var kind = e.GetCurrentPoint(this).Properties.PointerUpdateKind;
        if (kind == PointerUpdateKind.XButton1Pressed)
        {
            ExecuteHistoryStep(back: true);
            e.Handled = true;
        }
        else if (kind == PointerUpdateKind.XButton2Pressed)
        {
            ExecuteHistoryStep(back: false);
            e.Handled = true;
        }
    }

    private void ExecuteHistoryStep(bool back)
    {
        var command = back ? _viewModel?.GoBackCommand : _viewModel?.GoForwardCommand;
        if (command?.CanExecute(null) == true)
        {
            command.Execute(null);
        }
    }

    private void OnSwitcherCardKeyDown(object? sender, KeyEventArgs e)
    {
        var switcher = _viewModel?.Switcher;
        if (switcher == null)
        {
            return;
        }

        switch (e.Key)
        {
            case Key.Down:
                switcher.MoveSelection(1);
                break;

            case Key.Up:
                switcher.MoveSelection(-1);
                break;

            case Key.Enter:
                switcher.OpenSelectedCommand.Execute(null);
                break;

            case Key.Escape:
                switcher.CloseCommand.Execute(null);
                break;

            default:
                return;
        }

        e.Handled = true;
    }

    private void OnSwitcherResultDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (e.Source is Visual source && source.FindAncestorOfType<ListBoxItem>(includeSelf: true) != null)
        {
            _viewModel?.Switcher.OpenSelectedCommand.Execute(null);
        }
    }

    private void OnSwitcherBackdropPressed(object? sender, PointerPressedEventArgs e) =>
        _viewModel?.Switcher.CloseCommand.Execute(null);

    /// <summary>Whichever way the switcher opens or closes, focus follows it.</summary>
    private void OnSwitcherPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_viewModel == null || e.PropertyName != nameof(QuickSwitcherViewModel.IsOpen))
        {
            return;
        }

        if (_viewModel.Switcher.IsOpen)
        {
            ParkKeyBindings();
            Dispatcher.UIThread.Post(() => SwitcherQueryBox.Focus(), DispatcherPriority.Loaded);
        }
        else
        {
            RestoreKeyBindings();
            EditorHost.Invoke(EditorAction.Focus);
        }
    }

    /// <summary>Takes the window's key bindings away while the switcher owns the keyboard; parking twice is a no-op.</summary>
    private void ParkKeyBindings()
    {
        if (_parkedKeyBindings == null)
        {
            _parkedKeyBindings = [.. KeyBindings];
            KeyBindings.Clear();
        }
    }

    private void RestoreKeyBindings()
    {
        if (_parkedKeyBindings == null)
        {
            return;
        }

        KeyBindings.AddRange(_parkedKeyBindings);
        _parkedKeyBindings = null;
    }
}
