using Avalonia.Controls;
using Avalonia.Interactivity;
using NotPad.ViewModels;

namespace NotPad.Views;

/// <summary>The settings dialog: appearance, spell check, captures and folder sync, opened from File &gt; Settings.</summary>
/// <remarks>
/// The sync section is re-read from the service each time the window opens, so it shows what is saved and the
/// latest pass rather than whatever was left unapplied last time.
/// </remarks>
public partial class SettingsWindow : Window
{
    public SettingsWindow()
    {
        InitializeComponent();
        CloseButton.Click += OnCloseClick;
        Opened += OnOpened;
    }

    private void OnOpened(object? sender, EventArgs e)
    {
        if (DataContext is SettingsViewModel settings)
        {
            _ = settings.Sync.LoadAsync();
            _ = settings.Capture.RefreshMicrophonesAsync();
        }
    }

    private void OnCloseClick(object? sender, RoutedEventArgs e) => Close();
}