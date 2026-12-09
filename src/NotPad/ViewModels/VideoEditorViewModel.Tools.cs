using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace NotPad.ViewModels;

/// <summary>Which page of the Tools panel is showing.</summary>
internal enum EditorToolTab
{
    /// <summary>Split, delete, keep, join, bring back, speed up.</summary>
    Edit,

    /// <summary>Volume, sound fades, mute, clean up, quiet parts.</summary>
    Sound,

    /// <summary>Fades of the whole video, transitions between parts, text and drawings animated in and out.</summary>
    Effects,

    /// <summary>Words on the picture.</summary>
    Text,

    /// <summary>Hide, crop, zoom in, draw.</summary>
    Picture,

    /// <summary>Every change in effect now, each with an × to take it back.</summary>
    Changes,
}

/// <summary>
/// The Tools panel beside the picture: every tool in plain sight on a page of its own (Edit, Sound, Effects, Text,
/// Picture), with Changes as the last page. Open on a roomy window; on a narrow one it slides over the picture when
/// the Tools or Changes button asks for it.
/// </summary>
internal sealed partial class VideoEditorViewModel
{
    internal const string SELECTED_TEXT_HINT = "Words selected";
    internal const string SELECTED_HIDDEN_HINT = "Hidden area selected";
    internal const string SELECTED_ZOOM_HINT = "Zoom selected";
    private const string SELECTED_MARK_HINT_FORMAT = "{0} selected";

    private static readonly IReadOnlyList<EditorChoice<EditorToolTab>> _toolTabs =
    [
        new(EditorToolTab.Edit, "Edit", "Split the recording into parts, delete or keep parts, speed a part up"),
        new(EditorToolTab.Sound, "Sound", "Louder or quieter, fade the sound in and out, mute, clean up, find quiet parts"),
        new(EditorToolTab.Effects, "Effects", "Fade the video in and out, transitions between parts, animate text and drawings"),
        new(EditorToolTab.Text, "Text", "Put words on the picture"),
        new(EditorToolTab.Picture, "Picture", "Hide something private, crop, zoom in, draw arrows and boxes"),
        new(EditorToolTab.Changes, "Changes", "Everything you changed, each with an × to take it back"),
    ];

    private EditorToolTab _lastToolTab = EditorToolTab.Edit;

    /// <summary>The page of the Tools panel showing.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEditTab), nameof(IsSoundTab), nameof(IsEffectsTab), nameof(IsTextTab), nameof(IsPictureTab), nameof(IsChangesTab), nameof(ShowTextSafeArea))]
    [NotifyPropertyChangedFor(nameof(SelectedToolTabChoice), nameof(IsChangesShowing), nameof(IsToolsShowing))]
    public partial EditorToolTab SelectedToolTab { get; set; }

    /// <summary>The panel's pages, for its tab strip.</summary>
    public IReadOnlyList<EditorChoice<EditorToolTab>> ToolTabs => _toolTabs;

    /// <summary>The page showing, as a choice for the tab strip; picking one shows it.</summary>
    public EditorChoice<EditorToolTab> SelectedToolTabChoice
    {
        get => _toolTabs.First(choice => choice.Value == SelectedToolTab);
        set
        {
            if (value != null)
            {
                SelectedToolTab = value.Value;
            }
        }
    }

    public bool IsEditTab => SelectedToolTab == EditorToolTab.Edit;

    public bool IsSoundTab => SelectedToolTab == EditorToolTab.Sound;

    public bool IsEffectsTab => SelectedToolTab == EditorToolTab.Effects;

    public bool IsTextTab => SelectedToolTab == EditorToolTab.Text;

    /// <summary>The safe-area guide shows on the picture while words are being placed: the Text tab open, or words picked.</summary>
    public bool ShowTextSafeArea => IsTextTab || HasSelectedCaption;

    public bool IsPictureTab => SelectedToolTab == EditorToolTab.Picture;

    public bool IsChangesTab => SelectedToolTab == EditorToolTab.Changes;

    /// <summary>True while an arrow, box, hidden area or zoom is selected: the Picture page shows its card.</summary>
    public bool HasSelectedPictureLook => HasSelectedHiddenArea || HasSelectedMark || HasSelectedZoom;

    /// <summary>The page that changes the selected thing: words on Text, everything else drawn on the picture on Picture.</summary>
    public EditorToolTab? SelectedLookTab => HasSelectedCaption ? EditorToolTab.Text : HasSelectedPictureLook ? EditorToolTab.Picture : null;

    /// <summary>Above the picture while something on it is selected: what it is and how to move it.</summary>
    public string SelectedLookHintText =>
        HasSelectedCaption ? SELECTED_TEXT_HINT
        : HasSelectedHiddenArea ? SELECTED_HIDDEN_HINT
        : HasSelectedMark ? string.Format(CultureInfo.CurrentCulture, SELECTED_MARK_HINT_FORMAT, SelectedMarkTitle)
        : HasSelectedZoom ? SELECTED_ZOOM_HINT
        : string.Empty;

    /// <summary>The strip above the picture saying what is selected, in place of Preview as.</summary>
    public bool ShowSelectedLookStrip => HasSelectedLook && PictureMode == PictureEditMode.None;

    /// <summary>True while the panel shows Changes: the Changes button is lit.</summary>
    public bool IsChangesShowing => IsChangesOpen && IsChangesTab;

    /// <summary>True while the panel shows a tool page: the Tools button is lit.</summary>
    public bool IsToolsShowing => IsChangesOpen && !IsChangesTab;

    /// <summary>The Tools button: shows the tools (leaving Changes for the last tool page used), or puts the panel away.</summary>
    [RelayCommand]
    private void ToggleTools()
    {
        if (IsToolsShowing)
        {
            IsChangesOpen = false;
            return;
        }

        if (IsChangesTab)
        {
            SelectedToolTab = _lastToolTab;
        }

        IsChangesOpen = true;
    }

    /// <summary>Opens the panel on <paramref name="tab"/>.</summary>
    [RelayCommand]
    private void ShowToolTab(EditorToolTab tab)
    {
        SelectedToolTab = tab;
        IsChangesOpen = true;
    }

    /// <summary>
    /// Something picked on the picture or in Changes opens the Tools page that changes it, with its card on top: words
    /// on Text, a hidden area, arrow, box or zoom on Picture.
    /// </summary>
    private void ShowSelectedLookTab()
    {
        if (SelectedLookTab is { } tab)
        {
            ShowToolTab(tab);
        }
    }

    private void RaiseSelectedLookChanged()
    {
        OnPropertyChanged(nameof(HasSelectedPictureLook));
        OnPropertyChanged(nameof(SelectedLookTab));
        OnPropertyChanged(nameof(SelectedLookHintText));
        OnPropertyChanged(nameof(ShowSelectedLookStrip));
    }

    partial void OnSelectedToolTabChanged(EditorToolTab value)
    {
        if (value != EditorToolTab.Changes)
        {
            _lastToolTab = value;
        }
    }

    partial void OnIsChangesOpenChanged(bool value)
    {
        OnPropertyChanged(nameof(IsChangesShowing));
        OnPropertyChanged(nameof(IsToolsShowing));
    }
}
