using Avalonia.Controls;
using Avalonia.Interactivity;

namespace NotPad.Views.Dialogs;

/// <summary>A two-button yes/no prompt, returned as a <c>bool</c> from <c>ShowDialog</c>.</summary>
/// <remarks>
/// The destructive variant makes Cancel the keyboard default: a delete prompt is often reached with the Delete key,
/// and a following Enter must not confirm it. The confirm button is still the red one.
/// </remarks>
public partial class ConfirmDialog : Window
{
    private const string DESTRUCTIVE_BUTTON_CLASS = "destructive";

    public ConfirmDialog()
    {
        InitializeComponent();
    }

    public ConfirmDialog(string title, string message, string confirmText, string cancelText, bool destructive)
        : this()
    {
        Title = title;
        MessageText.Text = message;
        ConfirmButton.Content = confirmText;
        CancelButton.Content = cancelText;

        if (destructive)
        {
            ConfirmButton.Classes.Add(DESTRUCTIVE_BUTTON_CLASS);
            ConfirmButton.IsDefault = false;
            CancelButton.IsDefault = true;
        }
    }

    private void OnConfirmClick(object? sender, RoutedEventArgs e) => Close(true);

    private void OnCancelClick(object? sender, RoutedEventArgs e) => Close(false);
}
