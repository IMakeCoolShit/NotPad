using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using NotPad.Core;

namespace NotPad.Views.Dialogs;

/// <summary>Asks for one line of text. Returns the trimmed value, or null when cancelled.</summary>
/// <remarks>
/// <para>
/// A blank value is refused by disabling the accept button rather than by showing a validation
/// message. This dialog only ever names something — a note or an attachment — and an empty name
/// is not a mistake worth a paragraph of explanation, it is just not a name.
/// </para>
/// </remarks>
public partial class TextPromptDialog : Window
{
    public TextPromptDialog()
    {
        InitializeComponent();

        // Assigned here rather than in the XAML so the cap is the same constant the services
        // enforce. It used to be a literal 200 in the markup, which meant this one dialog was the
        // only thing in the application that bounded a title at all.
        ValueBox.MaxLength = AppConstants.MAX_TITLE_LENGTH;
    }

    public TextPromptDialog(string title, string message, string initialValue)
        : this()
    {
        Title = title;
        MessageText.Text = message;
        ValueBox.Text = initialValue;
        AcceptButton.IsEnabled = !string.IsNullOrWhiteSpace(initialValue);
    }

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        ValueBox.SelectAll();
        ValueBox.Focus();
    }

    private void OnValueChanged(object? sender, TextChangedEventArgs e) =>
        AcceptButton.IsEnabled = !string.IsNullOrWhiteSpace(ValueBox.Text);

    private void OnValueKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && AcceptButton.IsEnabled)
        {
            e.Handled = true;
            Accept();
        }
    }

    private void OnAcceptClick(object? sender, RoutedEventArgs e) => Accept();

    private void OnCancelClick(object? sender, RoutedEventArgs e) => Close(null);

    private void Accept() => Close(ValueBox.Text?.Trim());
}
