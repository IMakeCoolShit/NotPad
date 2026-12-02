using Avalonia.Controls;
using Avalonia.Interactivity;
using NotPad.Services;

namespace NotPad.Views.Dialogs;

/// <summary>The three-way Save / Don't save / Cancel prompt for a modified linked file.</summary>
/// <remarks>
/// <para>
/// <b>This is never shown for a note.</b> Notes autosave into the database and cannot be lost.
/// It appears only when a tab is bound to a file on disk whose buffer has diverged from what
/// was last written there, so "Don't save" discards the write, not the text.
/// </para>
/// <para>
/// Closing the window with the title-bar X returns <see cref="SaveChangesResult.Cancel"/>,
/// because dismissing a question is not an answer to it and must not throw away a write.
/// </para>
/// </remarks>
public partial class SaveChangesDialog : Window
{
    public SaveChangesDialog()
    {
        InitializeComponent();
    }

    public SaveChangesDialog(string displayName)
        : this()
    {
        MessageText.Text =
            $"The file \"{displayName}\" has changes that were not written to disk. "
            + "The note itself is already saved either way.";
    }

    private void OnSaveClick(object? sender, RoutedEventArgs e) => Close(SaveChangesResult.Save);

    private void OnDiscardClick(object? sender, RoutedEventArgs e) => Close(SaveChangesResult.Discard);

    private void OnCancelClick(object? sender, RoutedEventArgs e) => Close(SaveChangesResult.Cancel);
}
