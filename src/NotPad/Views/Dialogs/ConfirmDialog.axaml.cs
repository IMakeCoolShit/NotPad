using Avalonia.Controls;
using Avalonia.Interactivity;

namespace NotPad.Views.Dialogs;

/// <summary>A two-button yes/no prompt, returned as a <c>bool</c> from <c>ShowDialog</c>.</summary>
/// <remarks>
/// <para>
/// Hand-rolled rather than pulled in from a message-box package. The application needs four
/// small dialogs in total and a dependency would have brought its own theming, its own window
/// chrome and its own opinion about the dispatcher for the sake of about sixty lines.
/// </para>
/// <para>
/// <b>The destructive variant moves the keyboard default onto Cancel.</b> A delete prompt can be
/// reached by pressing the Delete key on a focused tile, and if Enter then confirms it, one
/// mistimed keystroke destroys a note and every attachment on it. The product's central promise
/// is that data survives until the user deletes it deliberately, so the destructive path costs a
/// mouse click or a Tab. The confirm button is still the red one, so what will happen is never in
/// doubt.
/// </para>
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
