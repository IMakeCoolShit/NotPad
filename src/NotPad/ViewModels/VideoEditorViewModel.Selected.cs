using System.ComponentModel;
using System.Globalization;
using NotPad.ViewModels.Media;

namespace NotPad.ViewModels;

/// <summary>
/// What is selected on the picture, said over it while it is (words, a hidden area, an arrow, a box or a zoom), and the
/// text-safe guide while words are being placed. Its settings are in the Inspector, beside the picture.
/// </summary>
internal sealed partial class VideoEditorViewModel
{
    internal const string SELECTED_TEXT_HINT = "Words selected";
    internal const string SELECTED_HIDDEN_HINT = "Hidden area selected";
    internal const string SELECTED_ZOOM_HINT = "Zoom selected";
    private const string SELECTED_MARK_HINT_FORMAT = "{0} selected";

    /// <summary>The safe-area guide shows on the picture while words are being placed: the Text tiles showing, or words picked.</summary>
    public bool ShowTextSafeArea => HasSelectedCaption || Media.SelectedTab == MediaTab.Text;

    /// <summary>True while an arrow, box, hidden area or zoom is selected.</summary>
    public bool HasSelectedPictureLook => HasSelectedHiddenArea || HasSelectedMark || HasSelectedZoom;

    /// <summary>Above the picture while something on it is selected: what it is and how to move it.</summary>
    public string SelectedLookHintText =>
        HasSelectedCaption ? SELECTED_TEXT_HINT
        : HasSelectedHiddenArea ? SELECTED_HIDDEN_HINT
        : HasSelectedMark ? string.Format(CultureInfo.CurrentCulture, SELECTED_MARK_HINT_FORMAT, SelectedMarkTitle)
        : HasSelectedZoom ? SELECTED_ZOOM_HINT
        : string.Empty;

    /// <summary>The strip above the picture saying what is selected, in place of the picture tools.</summary>
    public bool ShowSelectedLookStrip => HasSelectedLook && PictureMode == PictureEditMode.None;

    private void RaiseSelectedLookChanged()
    {
        OnPropertyChanged(nameof(HasSelectedPictureLook));
        OnPropertyChanged(nameof(SelectedLookHintText));
        OnPropertyChanged(nameof(ShowSelectedLookStrip));
    }

    /// <summary>The Text tiles showing or not: the picture's text-safe guide follows.</summary>
    private void OnMediaChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MediaPanelViewModel.SelectedTab))
        {
            OnPropertyChanged(nameof(ShowTextSafeArea));
        }
    }
}
