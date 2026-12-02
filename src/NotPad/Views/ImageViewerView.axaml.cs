using Avalonia;
using Avalonia.Controls;
using NotPad.ViewModels;

namespace NotPad.Views;

public partial class ImageViewerView : UserControl
{
    public ImageViewerView()
    {
        InitializeComponent();

        // Wired here, not in XAML: a CLR event on a custom control is invisible to the analyzers
        // when it is bound in markup, and the build treats the handler as dead code.
        Canvas.TextRequested += OnTextRequestedAsync;
    }

    /// <summary>The text tool's click: the view model asks for the words and places them.</summary>
    /// <remarks>Async void boundary: the view model owns the prompt and reports its own failures.</remarks>
    private async void OnTextRequestedAsync(object? sender, Point imagePoint)
    {
        if (DataContext is ImageViewerViewModel viewer)
        {
            await viewer.AddTextAsync(imagePoint, Canvas.EffectiveFontSize);
        }
    }
}
