using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using NotPad.Core;
using NotPad.ViewModels;

namespace NotPad.Views;

/// <summary>A note's version history. All behaviour lives in <see cref="HistoryViewModel"/>; this only wires closing.</summary>
public partial class HistoryWindow : Window
{
    private HistoryViewModel? _viewModel;

    public HistoryWindow()
    {
        InitializeComponent();
        WindowIconLoader.Apply(this);
        DiffList.FontFamily = new FontFamily(AppConstants.DefaultEditorFontFamily);
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);

        if (_viewModel != null)
        {
            _viewModel.CloseRequested -= OnCloseRequested;
        }

        _viewModel = DataContext as HistoryViewModel;
        if (_viewModel != null)
        {
            _viewModel.CloseRequested += OnCloseRequested;
        }
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);

        if (!e.Handled && e.Key == Key.Escape)
        {
            e.Handled = true;
            Close();
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        base.OnClosed(e);

        var viewModel = _viewModel;
        DataContext = null;
        viewModel?.Dispose();
    }

    private void OnCloseRequested(object? sender, EventArgs e) => Close();
}
