using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using NotPad.Core;

namespace NotPad.Views.Dialogs;

/// <summary>Reports a failure, with the technical detail folded away behind an expander.</summary>
/// <remarks>
/// <para>
/// The two-tier shape is deliberate. The message says what happened in the user's terms and what
/// the consequence is; the expander carries the exception text, which is what the user pastes
/// into a bug report about the bug-reporting tool. Hiding the detail entirely would make failures
/// unreportable, and showing it inline would make an ordinary "the file is read-only" look like a
/// crash.
/// </para>
/// </remarks>
public partial class ErrorDialog : Window
{
    public ErrorDialog()
    {
        InitializeComponent();
        DetailsText.FontFamily = new FontFamily(AppConstants.DefaultEditorFontFamily);
    }

    public ErrorDialog(string title, string message, string? details)
        : this()
    {
        Title = title;
        MessageText.Text = message;

        if (!string.IsNullOrWhiteSpace(details))
        {
            DetailsText.Text = details;
            DetailsExpander.IsVisible = true;
        }
    }

    private void OnCloseClick(object? sender, RoutedEventArgs e) => Close();
}
