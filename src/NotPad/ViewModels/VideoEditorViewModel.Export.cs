using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace NotPad.ViewModels;

/// <summary>
/// The Export dialog, as every major editor has one: Export in the top corner opens it, with what the save will be made
/// for, its quality, size and sound in plain sight, and its own Export button that writes the new video.
/// </summary>
internal sealed partial class VideoEditorViewModel
{
    /// <summary>True while the Export dialog is open over the editor.</summary>
    [ObservableProperty]
    public partial bool IsExportOpen { get; set; }

    /// <summary>Export in the top bar or Ctrl+E: opens the dialog. Ctrl+S skips it and exports with the choices already made.</summary>
    [RelayCommand(CanExecute = nameof(HasRecording))]
    private void OpenExport()
    {
        FillExportName();
        IsExportOpen = true;
    }

    /// <summary>Cancel in the dialog, or Esc: closes it, nothing saved.</summary>
    [RelayCommand]
    private void CloseExport() => IsExportOpen = false;

    /// <summary>
    /// True on a window too narrow for the panels beside the picture: the media panel is a rail of icons whose pages open
    /// as flyouts, and the Inspector a drawer. Set by the window as it is sized.
    /// </summary>
    [ObservableProperty]
    public partial bool IsNarrowLayout { get; set; }

    /// <summary>Esc's first job: closes the Export dialog, then a flyout or drawer over the picture. False when none was open.</summary>
    private bool CloseOverlay()
    {
        if (IsExportOpen)
        {
            IsExportOpen = false;
            return true;
        }

        if (IsNarrowLayout && Media.IsFlyoutOpen)
        {
            Media.IsFlyoutOpen = false;
            return true;
        }

        if (IsNarrowLayout && Inspector.IsOpenOnNarrow)
        {
            Inspector.IsOpenOnNarrow = false;
            return true;
        }

        return false;
    }
}
