using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using NotPad.Converters;
using NotPad.Core.Recording.Editing;

namespace NotPad.ViewModels;

/// <summary>What a drag on the picture does.</summary>
internal enum PictureEditMode
{
    /// <summary>Clicks select a hidden area or caption; a selected area is moved and resized.</summary>
    None,

    /// <summary>A drag draws a new hidden area.</summary>
    Hide,

    /// <summary>The whole picture shows, with the crop's frame on it to drag.</summary>
    Crop,

    /// <summary>A drag draws an arrow, pointing where the drag ends.</summary>
    Arrow,

    /// <summary>A drag draws an outline round something.</summary>
    Box,

    /// <summary>A drag chooses an area to zoom in on.</summary>
    Zoom,
}

/// <summary>
/// The picture tools above the picture, for screen recordings: hide something private (a blurred or covered box), crop,
/// add words, fade in and out. Each is drawn and adjusted with the mouse on the picture itself, shown in the preview as
/// it will be saved, listed in Changes with an × of its own, and undone like any other edit.
/// </summary>
internal sealed partial class VideoEditorViewModel
{
    /// <summary>The moment a picture not in the result (a cut part, while trimming) is painted at: no Text or Effects item shows.</summary>
    private const long NOT_IN_RESULT_MS = -1;

    internal const string HIDE_TITLE = "Hide an area";
    internal const string MOVE_HIDDEN_TITLE = "Move hidden area";
    internal const string CROP_TITLE = "Crop";
    internal const string REMOVE_CROP_TITLE = "Remove crop";
    internal const string ADD_TEXT_TITLE = "Add text";
    internal const string CHANGE_TEXT_TITLE = "Change text";
    internal const string TEXT_POSITION_TITLE = "Change text position";
    internal const string TEXT_SIZE_TITLE = "Change text size";
    internal const string TEXT_FONT_TITLE = "Change text font";
    internal const string TEXT_COLOUR_TITLE = "Change text colour";
    internal const string TEXT_TIMING_TITLE = "Change when text shows";
    internal const string HIDE_STYLE_TITLE = "Change how the area is hidden";
    internal const string HIDDEN_TIMING_TITLE = "Change when the area is hidden";
    internal const string ZOOM_TIMING_TITLE = "Change when the zoom shows";
    internal const string TYPE_TEXT_TITLE = "Type words";
    internal const string FADE_IN_TITLE = "Fade in";
    internal const string FADE_OUT_TITLE = "Fade out";
    internal const string HIDDEN_TITLE = "Hidden area";
    internal const string TEXT_TITLE_FORMAT = "Text “{0}”";
    internal const string HIDE_HINT = "Drag a box over what you want to hide. It is blurred in the saved video.";
    internal const string CROP_HINT = "Drag the frame, or its edges and corners, to choose what to keep. Then press Done.";
    private const string REMOVE_HIDDEN_TIP = "Show this part of the picture again";
    private const string REMOVE_CROP_TIP = "Keep the whole picture again";
    private const string REMOVE_TEXT_TIP = "Take these words off the picture";
    private const string REMOVE_FADE_IN_TIP = "Start without fading in";
    private const string REMOVE_FADE_OUT_TIP = "End without fading out";
    private const string WHOLE_SHOWN_TEXT = "whole recording";
    private const string CROP_PART_TEXT = "Part of the picture";
    private const string BLUR_TEXT = "Blurred";
    private const string SOLID_TEXT = "Covered";
    private const string LOOK_DETAIL_FORMAT = "{0} · {1}";
    private const string FADE_IN_DETAIL_FORMAT = "{0} from black";
    private const string FADE_OUT_DETAIL_FORMAT = "{0} to black";
    private const string HIDE_TIP = "Blur or cover something private, like a password or an email address: drag a box over it on the picture";
    private const string CROP_TIP = "Keep only part of the picture: drag a frame around what to keep";
    private const string TEXT_TIP = "Put words on the picture, like a title or a note";
    private const string FADE_TIP = "Fade in from black at the start, or out to black at the end";
    private const string SHOWN_FORMAT = "Shown {0}";

    /// <summary>Said of a caption or effect running past the video's end, where the result goes on black under it.</summary>
    internal const string PAST_VIDEO_END_SUFFIX = " · runs past the video, on black";
    private const string SHOWN_WHOLE_TEXT = "Shown for the whole recording";
    private const string NEW_TEXT_WHEN_SELECTION_FORMAT = "Shown over the selection, {0}.";
    private const string NEW_TEXT_WHEN_WHOLE = "Shown for the whole recording. Select a part first to show it only there.";
    private const string USE_SELECTION_TIP = "Show it only over the selected part of the timeline";
    private const string NO_SELECTION_FOR_LOOK_TIP = "Select a part of the timeline first (click a part, or use Mark start and Mark end)";
    private const string ADD_TEXT_TIP = "Put these words on the picture";
    private const string NO_TEXT_TIP = "Type the words to show first";

    private static readonly IReadOnlyList<EditorChoice<CaptionPlacement>> _placementChoices =
    [
        new(CaptionPlacement.Top, "Top", "Across the top"),
        new(CaptionPlacement.Middle, "Middle", "In the middle"),
        new(CaptionPlacement.Bottom, "Bottom", "Across the bottom, like subtitles"),
    ];

    private static readonly IReadOnlyList<EditorChoice<CaptionSize>> _captionSizeChoices =
    [
        new(CaptionSize.Small, "Small", "Small words"),
        new(CaptionSize.Medium, "Medium", "Medium words"),
        new(CaptionSize.Large, "Large", "Large words"),
    ];

    private static readonly IReadOnlyList<EditorChoice<HideStyle>> _hideStyles =
    [
        new(HideStyle.Blur, "Blur", "Blurred past reading; the colours stay"),
        new(HideStyle.Solid, "Black box", "Covered with a solid black box"),
    ];

    /// <summary>The crop's shapes, width over height; 0 is any shape.</summary>
    private static readonly IReadOnlyList<EditorChoice<double>> _cropShapes =
    [
        new(0, "Free", "Any shape"),
        new(16d / 9, "16:9", "Widescreen, like most videos"),
        new(4d / 3, "4:3", "A classic screen"),
        new(1, "1:1", "A square, for social posts"),
    ];

    private double _pictureAspect = 16d / 9;
    private (int Width, int Height) _pictureSize;

    /// <summary>What a drag on the picture does: draw a box to hide, move the crop's frame, or select and adjust.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsHiding), nameof(IsCropping), nameof(IsPictureModeOn), nameof(PictureRegion), nameof(HintText), nameof(ShowPictureTools))]
    [NotifyCanExecuteChangedFor(nameof(StartArrowCommand), nameof(StartBoxCommand), nameof(StartZoomCommand))]
    public partial PictureEditMode PictureMode { get; set; }

    /// <summary>The hidden area or caption selected on the picture or in Changes, or null.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SelectedHiddenArea), nameof(SelectedCaption), nameof(HasSelectedHiddenArea), nameof(HasSelectedCaption), nameof(HasSelectedLook), nameof(ShowTextSafeArea))]
    [NotifyPropertyChangedFor(nameof(SelectedLookShownText), nameof(IsSelectedBlur), nameof(IsSelectedSolid))]
    [NotifyPropertyChangedFor(nameof(SelectedHideStyleChoice), nameof(SelectedCaptionPlacementChoice), nameof(SelectedCaptionSizeChoice))]
    [NotifyPropertyChangedFor(nameof(SelectedCaptionFontChoice), nameof(SelectedCaptionColorChoice))]
    [NotifyPropertyChangedFor(nameof(SelectedCaptionOutlined), nameof(SelectedCaptionShadow), nameof(CanOutlineSelectedCaption), nameof(CanShadowSelectedCaption))]
    [NotifyPropertyChangedFor(nameof(SelectedMark), nameof(SelectedZoom), nameof(HasSelectedMark), nameof(HasSelectedZoom), nameof(SelectedMarkTitle))]
    [NotifyPropertyChangedFor(nameof(SelectedMarkColorChoice), nameof(SelectedMarkThicknessChoice), nameof(SelectedZoomText), nameof(ShowPictureTools))]
    [NotifyCanExecuteChangedFor(nameof(RemoveSelectedLookCommand))]
    public partial Guid? SelectedLookId { get; set; }

    /// <summary>The words typed for a new caption.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AddCaptionToolTip))]
    [NotifyCanExecuteChangedFor(nameof(AddCaptionCommand))]
    public partial string NewCaptionText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial EditorChoice<CaptionPlacement> NewCaptionPlacement { get; set; } = _placementChoices[2];

    [ObservableProperty]
    public partial EditorChoice<CaptionSize> NewCaptionSize { get; set; } = _captionSizeChoices[1];

    /// <summary>The selected caption's words as being typed; applied with Update or Enter.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(UpdateCaptionTextCommand))]
    [NotifyPropertyChangedFor(nameof(HasUnshownCaptionText))]
    public partial string SelectedCaptionText { get; set; } = string.Empty;

    /// <summary>The crop's shape: any, or kept to a ratio while its frame is dragged.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CropRatio))]
    public partial EditorChoice<double> SelectedCropShape { get; set; } = _cropShapes[0];

    public IReadOnlyList<EditorChoice<CaptionPlacement>> CaptionPlacementChoices => _placementChoices;

    public IReadOnlyList<EditorChoice<CaptionSize>> CaptionSizeChoices => _captionSizeChoices;

    public IReadOnlyList<EditorChoice<double>> CropShapes => _cropShapes;

    public IReadOnlyList<EditorChoice<HideStyle>> HideStyleChoices => _hideStyles;

    /// <summary>The selected hidden area's style as a choice; picking another changes it, one undo step.</summary>
    public EditorChoice<HideStyle>? SelectedHideStyleChoice
    {
        get => SelectedHiddenArea is { } area ? _hideStyles.First(choice => choice.Value == area.Style) : null;
        set
        {
            if (value != null)
            {
                SetHideStyle(value.Value);
            }
        }
    }

    /// <summary>The selected caption's place as a choice; picking another moves it, one undo step.</summary>
    public EditorChoice<CaptionPlacement>? SelectedCaptionPlacementChoice
    {
        get => SelectedCaption is { } caption ? _placementChoices.First(choice => choice.Value == caption.Placement) : null;
        set
        {
            if (value != null)
            {
                SetCaptionPlacement(value.Value);
            }
        }
    }

    /// <summary>The selected caption's size as a choice; picking another resizes it, one undo step.</summary>
    public EditorChoice<CaptionSize>? SelectedCaptionSizeChoice
    {
        get => SelectedCaption is { } caption ? _captionSizeChoices.First(choice => choice.Value == caption.Size) : null;
        set
        {
            if (value != null)
            {
                SetCaptionSize(value.Value);
            }
        }
    }

    public bool IsHiding => PictureMode == PictureEditMode.Hide;

    public bool IsCropping => PictureMode == PictureEditMode.Crop;

    public bool IsPictureModeOn => PictureMode != PictureEditMode.None;

    /// <summary>The picture tools' buttons, in place of which a mode shows what to do and how to finish.</summary>
    public bool ShowPictureTools => HasRecording && PictureMode == PictureEditMode.None && !HasSelectedLook;

    public IReadOnlyList<HiddenArea> HiddenAreas => Edits?.Looks.Hidden ?? [];

    public IReadOnlyList<Caption> Captions => Edits?.Looks.Captions ?? [];

    /// <summary>The hidden areas the picture shows and lets be picked: none while the Effects track is hidden.</summary>
    public IReadOnlyList<HiddenArea> ShownHiddenAreas => OutputEdits?.Looks.Hidden ?? [];

    /// <summary>The captions the picture shows and lets be picked: none while the Text track is hidden.</summary>
    public IReadOnlyList<Caption> ShownCaptions => OutputEdits?.Looks.Captions ?? [];

    /// <summary>The arrows and boxes the picture shows and lets be picked: none while the Effects track is hidden.</summary>
    public IReadOnlyList<PictureMark> ShownMarks => OutputEdits?.Looks.Marks ?? [];

    /// <summary>The close-ups the picture shows and lets be picked: none while the Effects track is hidden.</summary>
    public IReadOnlyList<PictureZoom> ShownZooms => OutputEdits?.Looks.Zooms ?? [];

    /// <summary>The crop's frame: the crop, or the whole picture without one.</summary>
    public PictureRect CropRect => Edits?.Looks.Crop ?? PictureRect.Whole;

    public bool HasCrop => Edits?.Looks.Crop != null;

    /// <summary>The part of the source picture the preview shows: the crop, except while it is being changed.</summary>
    public PictureRect PictureRegion => PictureMode != PictureEditMode.Crop && Edits?.Looks.Crop is { } crop ? crop : PictureRect.Whole;

    /// <summary>The recording's own width over its height.</summary>
    public double PictureAspect => _pictureAspect;

    /// <summary>The crop's kept shape in pixels, or null for any.</summary>
    public double? CropRatio => SelectedCropShape.Value > 0 ? SelectedCropShape.Value : null;

    public HiddenArea? SelectedHiddenArea => SelectedLookId is { } id ? HiddenAreas.FirstOrDefault(area => area.Id == id) : null;

    public Caption? SelectedCaption => SelectedLookId is { } id ? Captions.FirstOrDefault(caption => caption.Id == id) : null;

    public bool HasSelectedHiddenArea => SelectedHiddenArea != null;

    public bool HasSelectedCaption => SelectedCaption != null;

    public bool HasSelectedLook => HasSelectedHiddenArea || HasSelectedCaption || HasSelectedMark || HasSelectedZoom;

    public bool IsSelectedBlur => SelectedHiddenArea?.Style == HideStyle.Blur;

    public bool IsSelectedSolid => SelectedHiddenArea?.Style == HideStyle.Solid;

    /// <summary>"Shown 0:02.0 – 0:05.0", or for the whole recording.</summary>
    public string SelectedLookShownText => (SelectedHiddenArea?.Shown ?? SelectedCaption?.Shown ?? SelectedMark?.Shown ?? SelectedZoom?.Shown) is { } shown ? ShownText(shown) : string.Empty;

    /// <summary>Says when a new caption will show: over the selection, or the whole recording.</summary>
    public string NewCaptionWhenText => HasSelection
        ? string.Format(CultureInfo.CurrentCulture, NEW_TEXT_WHEN_SELECTION_FORMAT, Range(Edits, SelectionRange!.Value.StartMs, SelectionRange!.Value.EndMs))
        : NEW_TEXT_WHEN_WHOLE;

    public string AddCaptionToolTip => PictureLooks.CleanCaption(NewCaptionText).Length > 0 ? ADD_TEXT_TIP : NO_TEXT_TIP;

    public string UseSelectionToolTip => HasSelection ? USE_SELECTION_TIP : NO_SELECTION_FOR_LOOK_TIP;

    public string HideToolTip => HIDE_TIP;

    public string CropToolTip => CROP_TIP;

    public string TextToolTip => TEXT_TIP;

    public string FadeToolTip => FADE_TIP;

    /// <summary>Fade in from black at the start of the result, picture and sound; one undo step either way.</summary>
    public bool FadeIn
    {
        get => Edits?.Looks.FadeIn ?? false;
        set => SetFades(value, FadeOut, FADE_IN_TITLE);
    }

    /// <summary>Fade out to black at the end of the result, picture and sound; one undo step either way.</summary>
    public bool FadeOut
    {
        get => Edits?.Looks.FadeOut ?? false;
        set => SetFades(FadeIn, value, FADE_OUT_TITLE);
    }

    /// <summary>Hide area: the next drag on the picture draws the box. Pressed again, it stops.</summary>
    [RelayCommand(CanExecute = nameof(CanUsePictureTools))]
    private void StartHiding()
    {
        SelectedLookId = null;
        PictureMode = PictureMode == PictureEditMode.Hide ? PictureEditMode.None : PictureEditMode.Hide;
    }

    /// <summary>Crop: the whole picture shows with the crop's frame on it, to drag. Pressed again, it stops.</summary>
    [RelayCommand(CanExecute = nameof(CanUsePictureTools))]
    private void StartCrop()
    {
        SelectedLookId = null;
        PictureMode = PictureMode == PictureEditMode.Crop ? PictureEditMode.None : PictureEditMode.Crop;
    }

    /// <summary>Done, or Cancel: back to watching. What was drawn stays; nothing is half-applied.</summary>
    [RelayCommand]
    private void FinishPictureMode() => PictureMode = PictureEditMode.None;

    /// <summary>No crop: the whole picture again, one undo step.</summary>
    [RelayCommand]
    private void RemoveCrop() => Apply(REMOVE_CROP_TITLE, edits => edits.WithLooks(edits.Looks.WithCrop(null)));

    [RelayCommand(CanExecute = nameof(CanAddCaption))]
    private void AddCaption()
    {
        var caption = new Caption(
            Guid.NewGuid(),
            NewCaptionText,
            NewCaptionPlacement.Value,
            NewCaptionSize.Value,
            DefaultShown(),
            default,
            NewCaptionStyle.Value,
            NewStyleHasSecondLine ? NewCaptionSubtitle : string.Empty,
            NewCaptionColor.Value,
            NewCaptionOutlined,
            NewCaptionFont.Value);
        if (Apply(ADD_TEXT_TITLE, edits => edits.WithLooks(edits.Looks.WithCaption(caption))))
        {
            NewCaptionText = string.Empty;
            NewCaptionSubtitle = string.Empty;
            PictureMode = PictureEditMode.None;
            SelectedLookId = caption.Id;
        }
    }

    /// <summary>The caption whose words were typed last, so a burst of typing in it is one undo step; null after anything else.</summary>
    private Guid? _typedCaptionId;

    /// <summary>True while the boxes are filled from the selected caption, which is not typing.</summary>
    private bool _fillingCaptionText;

    partial void OnSelectedCaptionTextChanged(string value) => ShowTypedWords();

    partial void OnSelectedCaptionSubtitleChanged(string value) => ShowTypedWords();

    /// <summary>
    /// The picture shows the selected caption's words as they are typed, as in CapCut and Premiere: no button to press.
    /// A burst of typing in one caption is one undo step; blank words are not shown, the last ones stay.
    /// </summary>
    private void ShowTypedWords()
    {
        if (_fillingCaptionText || IsSaving || !CanUpdateCaptionText() || SelectedCaption is not { } caption)
        {
            return;
        }

        var typed = caption with { Text = SelectedCaptionText, Subtitle = caption.HasSubtitle ? SelectedCaptionSubtitle : caption.Subtitle };
        // No note over the picture for it: the words being typed are what the picture shows, and a note there would cover them.
        if (Apply(TYPE_TEXT_TITLE, edits => edits.WithLooks(edits.Looks.WithCaption(typed)), mergeWithLast: _typedCaptionId == caption.Id, toast: false))
        {
            _typedCaptionId = caption.Id;
        }
    }

    /// <summary>
    /// After an undo, a redo or any change but typing, the boxes say what the picture shows again, unless they are blank
    /// (someone is about to type new words).
    /// </summary>
    private void FillCaptionTextFromPicture()
    {
        if (SelectedCaption is not { } caption || PictureLooks.CleanCaption(SelectedCaptionText).Length == 0 || !CanUpdateCaptionText())
        {
            return;
        }

        _typedCaptionId = null;
        _fillingCaptionText = true;
        try
        {
            SelectedCaptionText = caption.Text;
            SelectedCaptionSubtitle = caption.Subtitle;
        }
        finally
        {
            _fillingCaptionText = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanUpdateCaptionText))]
    private void UpdateCaptionText()
    {
        if (SelectedCaption is { } caption)
        {
            ChangeCaption(caption with { Text = SelectedCaptionText, Subtitle = caption.HasSubtitle ? SelectedCaptionSubtitle : caption.Subtitle });
        }
    }

    [RelayCommand]
    private void SetCaptionPlacement(CaptionPlacement placement)
    {
        if (SelectedCaption is { } caption)
        {
            ChangeCaption(caption with { Placement = placement }, TEXT_POSITION_TITLE);
        }
    }

    [RelayCommand]
    private void SetCaptionSize(CaptionSize size)
    {
        if (SelectedCaption is { } caption)
        {
            ChangeCaption(caption with { Size = size }, TEXT_SIZE_TITLE);
        }
    }

    [RelayCommand]
    private void SetCaptionFont(CaptionFont font)
    {
        if (SelectedCaption is { } caption)
        {
            ChangeCaption(caption with { Font = font }, TEXT_FONT_TITLE);
        }
    }

    [RelayCommand]
    private void SetCaptionColor(CaptionColor color)
    {
        if (SelectedCaption is { } caption)
        {
            ChangeCaption(caption with { Color = color }, TEXT_COLOUR_TITLE);
        }
    }

    /// <summary>Blur or cover the selected hidden area.</summary>
    [RelayCommand]
    private void SetHideStyle(HideStyle style)
    {
        if (SelectedHiddenArea is { } area && area.Style != style)
        {
            Apply(HIDE_STYLE_TITLE, edits => edits.WithLooks(edits.Looks.WithHidden(area with { Style = style })));
        }
    }

    /// <summary>Shows the selected hidden area or caption only over the timeline's selection.</summary>
    [RelayCommand]
    private void ShowSelectedOverSelection()
    {
        if (SelectionOnTimeline() is { } shown)
        {
            ChangeSelectedShown(shown);
        }
    }

    /// <summary>Shows the selected hidden area or caption for the whole recording.</summary>
    [RelayCommand]
    private void ShowSelectedOverWhole()
    {
        if (Edits is { } edits)
        {
            ChangeSelectedShown(new TimeRange(0, SelectedCaption != null ? edits.ResultDurationMs : edits.VideoDurationMs));
        }
    }

    [RelayCommand(CanExecute = nameof(HasSelectedLook))]
    private void RemoveSelectedLook()
    {
        if (SelectedHiddenArea is { } area)
        {
            Apply(Removing(HIDDEN_TITLE), edits => edits.WithLooks(edits.Looks.WithoutHidden(area.Id)));
        }
        else if (SelectedCaption is { } caption)
        {
            Apply(Removing(TextTitle(caption)), edits => edits.WithLooks(edits.Looks.WithoutCaption(caption.Id)));
        }
        else if (SelectedMark is { } mark)
        {
            Apply(Removing(mark.Shape == MarkShape.Box ? BOX_TITLE : ARROW_TITLE), edits => edits.WithLooks(edits.Looks.WithoutMark(mark.Id)));
        }
        else if (SelectedZoom is { } zoom)
        {
            Apply(Removing(ZOOM_TITLE), edits => edits.WithLooks(edits.Looks.WithoutZoom(zoom.Id)));
        }

        SelectedLookId = null;
    }

    [RelayCommand]
    private void DeselectLook() => SelectedLookId = null;

    /// <summary>A box drawn on the picture in Hide mode: hidden (blurred) over the selection, or the whole recording.</summary>
    public void AddHiddenArea(PictureRect area)
    {
        HiddenArea hidden = new(Guid.NewGuid(), area.Inside(), NextHideStyle(), DefaultEffectShown());
        if (Apply(HIDE_TITLE, edits => edits.WithLooks(edits.Looks.WithHidden(hidden))))
        {
            PictureMode = PictureEditMode.None;
            SelectedLookId = hidden.Id;
        }
    }

    /// <summary>A hidden area dragged to a new place or size on the picture: one undo step per drag.</summary>
    public void MoveHiddenArea(Guid id, PictureRect area)
    {
        if (HiddenAreas.FirstOrDefault(item => item.Id == id) is { } hidden && hidden.Area != area.Inside())
        {
            Apply(MOVE_HIDDEN_TITLE, edits => edits.WithLooks(edits.Looks.WithHidden(hidden with { Area = area.Inside() })));
        }
    }

    /// <summary>The crop's frame dragged in Crop mode: one undo step per drag.</summary>
    public void SetCrop(PictureRect crop) => Apply(CROP_TITLE, edits => edits.WithLooks(edits.Looks.WithCrop(crop.Inside())));

    /// <summary>
    /// True while the selected words' boxes say something the picture does not yet show: Show these words is offered
    /// then, and otherwise the card says the words are on the picture.
    /// </summary>
    public bool HasUnshownCaptionText => CanUpdateCaptionText();

    /// <summary>A click on the picture: selects the hidden area or caption there, or nothing; one on a locked track can't be.</summary>
    public void SelectLook(Guid? id)
    {
        if (id is { } look && IsLookLocked(look))
        {
            return;
        }

        SelectedLookId = id;
    }

    private bool CanUsePictureTools() => HasRecording && !IsSaving;

    private bool CanAddCaption() => !IsSaving && HasRecording && PictureLooks.CleanCaption(NewCaptionText).Length > 0;

    private bool CanUpdateCaptionText() =>
        SelectedCaption is { } caption && PictureLooks.CleanCaption(SelectedCaptionText) is { Length: > 0 } text
        && (text != caption.Text || (caption.HasSubtitle && PictureLooks.CleanCaption(SelectedCaptionSubtitle) != caption.Subtitle));

    /// <summary>
    /// Where a new caption or drawing goes on the timeline: where it was dropped, else over the selection, else the whole
    /// video as it is now.
    /// </summary>
    private TimeRange DefaultShown() => _drawOver ?? SelectionOnTimeline() ?? new TimeRange(0, Edits?.ResultDurationMs ?? 0);

    /// <summary>
    /// <see cref="DefaultShown"/> for a new hidden area, mark or close-up: kept within the video, so adding one never
    /// makes the result longer (only captions run on past the video's end).
    /// </summary>
    private TimeRange DefaultEffectShown()
    {
        var shown = DefaultShown();
        var end = Edits?.VideoDurationMs ?? shown.EndMs;
        return shown.EndMs <= end ? shown : new TimeRange(Math.Min(shown.StartMs, Math.Max(0, end - 1)), end);
    }

    /// <summary>
    /// The selection as a stretch of the timeline: the selected part where it plays, else the marked stretch from where
    /// its first kept moment plays to where its last ends; null without a selection, or one that plays nowhere.
    /// </summary>
    private TimeRange? SelectionOnTimeline()
    {
        if (Edits is not { } edits || SelectionRange is not { } selection)
        {
            return null;
        }

        if (SelectedPart is { } part && edits.ResultRangeOfPart(part) is { LengthMs: > 0 } played)
        {
            return played;
        }

        var stretches = edits.InResult(selection);
        return stretches.Count == 0 ? null : new TimeRange(stretches[0].StartMs, stretches[^1].EndMs);
    }

    /// <summary>A Text or Effects item's time on the timeline, by id; null when <paramref name="id"/> is none of them.</summary>
    internal static TimeRange? LookShown(PictureLooks looks, Guid id) =>
        looks.Captions.FirstOrDefault(item => item.Id == id)?.Shown
        ?? looks.Hidden.FirstOrDefault(item => item.Id == id)?.Shown
        ?? looks.Marks.FirstOrDefault(item => item.Id == id)?.Shown
        ?? looks.Zooms.FirstOrDefault(item => item.Id == id)?.Shown;

    private void ChangeCaption(Caption caption, string title = CHANGE_TEXT_TITLE)
    {
        if (SelectedCaption is { } current && current != caption)
        {
            Apply(title, edits => edits.WithLooks(edits.Looks.WithCaption(caption)));
        }
    }

    private void ChangeSelectedShown(TimeRange shown)
    {
        if (SelectedHiddenArea is { } area && area.Shown != shown)
        {
            Apply(HIDDEN_TIMING_TITLE, edits => edits.WithLooks(edits.Looks.WithHidden(area with { Shown = shown })));
        }
        else if (SelectedCaption is { } caption)
        {
            ChangeCaption(caption with { Shown = shown }, TEXT_TIMING_TITLE);
        }
        else if (SelectedMark is { } mark && mark.Shown != shown)
        {
            ChangeMark(mark with { Shown = shown }, MARK_TIMING_TITLE);
        }
        else if (SelectedZoom is { } zoom && zoom.Shown != shown)
        {
            Apply(ZOOM_TIMING_TITLE, edits => edits.WithLooks(edits.Looks.WithZoom(zoom with { Shown = shown })));
        }
    }

    private void SetFades(bool fadeIn, bool fadeOut, string title)
    {
        if (Edits is { } edits && (edits.Looks.FadeIn != fadeIn || edits.Looks.FadeOut != fadeOut))
        {
            var changed = fadeIn != edits.Looks.FadeIn ? fadeIn : fadeOut;
            Apply(changed ? title : Removing(title), current => current.WithLooks(current.Looks.WithFades(fadeIn, fadeOut)));
        }

        // A refused change (while saving) must put the box back as it was.
        OnPropertyChanged(nameof(FadeIn));
        OnPropertyChanged(nameof(FadeOut));
    }

    /// <summary>The moment's looks as the preview shows them; the last moment shows what the one before it does.</summary>
    private PictureMoment PreviewMoment(EditDecisionList edits, long sourceMs)
    {
        var at = Math.Clamp(sourceMs, 0, Math.Max(0, edits.SourceDurationMs - 1));
        var resultMs = _tailMs is { } tail ? (long)Math.Round(tail) : edits.ToResultMs(at);
        var level = Math.Min(edits.Looks.LevelAt(resultMs, edits.ResultDurationMs), DipLevelAt(edits, at));

        // A close-up is seen as it will be saved while watching; while drawing or adjusting, the whole picture shows.
        var zoom = PictureMode == PictureEditMode.None && SelectedLookId == null ? edits.Looks.ZoomWindowAt(resultMs, edits) : null;
        var poses = PictureMode == PictureEditMode.None && SelectedLookId == null ? LookPoses.For(edits, resultMs) : null;
        var cards = PictureMode == PictureEditMode.None && SelectedLookId == null ? LookPoses.CardLevels(edits, resultMs) : null;
        return new PictureMoment(
            resultMs is { } on ? edits.LooksAt(on) : edits.Looks, resultMs ?? NOT_IN_RESULT_MS, level, ApplyCrop: PictureMode != PictureEditMode.Crop, ZoomWindow: zoom, Poses: poses, CardLevels: cards, Shape: PreviewShape(edits, resultMs ?? 0));
    }

    /// <summary>What the preview draws at a moment, as one number: when it differs, the picture is drawn again.</summary>
    private int LooksKeyAt(long sourceMs)
    {
        if (OutputEdits is not { } edits || !PaintsPicture(edits))
        {
            return 0;
        }

        var moment = PreviewMoment(edits, sourceMs);
        HashCode key = new();
        key.Add(edits.Looks);
        key.Add(moment.ApplyCrop);
        key.Add((int)Math.Round(moment.Level * 64));
        foreach (var area in moment.Looks.HiddenAt(moment.ResultMs))
        {
            key.Add(area.Id);
        }

        foreach (var caption in moment.Looks.CaptionsAt(moment.ResultMs))
        {
            key.Add(caption.Id);
            key.Add(PoseKey(moment, caption.Id));
            key.Add((int)Math.Round((moment.CardLevels?.Invoke(caption.Id) ?? 1) * POSE_STEPS));
        }

        foreach (var mark in moment.Looks.MarksAt(moment.ResultMs))
        {
            key.Add(mark.Id);
            key.Add(PoseKey(moment, mark.Id));
        }

        key.Add(moment.ZoomWindow);
        key.Add(moment.Shape);
        key.Add(SelectedLookId);

        return key.ToHashCode();
    }

    /// <summary>An animated look's pose, coarsely, so the preview redraws as it moves but not for every millisecond.</summary>
    private static int PoseKey(PictureMoment moment, Guid id)
    {
        var pose = moment.Poses?.Invoke(id) ?? LookPose.Still;
        return HashCode.Combine(
            (int)Math.Round(pose.Alpha * POSE_STEPS), (int)Math.Round(pose.Rise / LookMotion.RISE * POSE_STEPS), (int)Math.Round(pose.Scale * POSE_STEPS));
    }

    private void RaisePictureChanged()
    {
        if (SelectedLookId is { } id && !HiddenAreas.Any(area => area.Id == id) && !Captions.Any(caption => caption.Id == id)
            && !Marks.Any(mark => mark.Id == id) && !Zooms.Any(zoom => zoom.Id == id))
        {
            SelectedLookId = null;
        }

        FillCaptionTextFromPicture();

        OnPropertyChanged(nameof(HiddenAreas));
        OnPropertyChanged(nameof(Captions));
        OnPropertyChanged(nameof(ShownHiddenAreas));
        OnPropertyChanged(nameof(ShownCaptions));
        OnPropertyChanged(nameof(ShownMarks));
        OnPropertyChanged(nameof(ShownZooms));
        OnPropertyChanged(nameof(CropRect));
        OnPropertyChanged(nameof(HasCrop));
        OnPropertyChanged(nameof(PictureRegion));
        OnPropertyChanged(nameof(FadeIn));
        OnPropertyChanged(nameof(FadeOut));
        OnPropertyChanged(nameof(SelectedHiddenArea));
        OnPropertyChanged(nameof(SelectedCaption));
        OnPropertyChanged(nameof(HasSelectedHiddenArea));
        OnPropertyChanged(nameof(HasSelectedCaption));
        OnPropertyChanged(nameof(ShowTextSafeArea));
        OnPropertyChanged(nameof(HasSelectedLook));
        OnPropertyChanged(nameof(SelectedLookShownText));
        OnPropertyChanged(nameof(IsSelectedBlur));
        OnPropertyChanged(nameof(IsSelectedSolid));
        OnPropertyChanged(nameof(SelectedHideStyleChoice));
        OnPropertyChanged(nameof(SelectedCaptionPlacementChoice));
        OnPropertyChanged(nameof(SelectedCaptionSizeChoice));
        OnPropertyChanged(nameof(SelectedCaptionFontChoice));
        OnPropertyChanged(nameof(SelectedCaptionColorChoice));
        OnPropertyChanged(nameof(SelectedCaptionOutlined));
        OnPropertyChanged(nameof(SelectedCaptionShadow));
        OnPropertyChanged(nameof(CanOutlineSelectedCaption));
        OnPropertyChanged(nameof(CanShadowSelectedCaption));
        OnPropertyChanged(nameof(ShowPictureTools));
        RaiseSelectedLookChanged();
        RemoveSelectedLookCommand.NotifyCanExecuteChanged();
        UpdateCaptionTextCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(HasUnshownCaptionText));
        StartHidingCommand.NotifyCanExecuteChanged();
        StartCropCommand.NotifyCanExecuteChanged();
        AddCaptionCommand.NotifyCanExecuteChanged();
        RaiseCardsChanged();
        RaiseAttentionChanged();
        RedrawPreview();
    }

    /// <summary>The still picture drawn again with the looks as they are now; playing, the next frame shows them.</summary>
    private void RedrawPreview()
    {
        if (!IsStreaming && _frames != null)
        {
            _preview.Request(PositionMs);
        }
    }

    partial void OnPictureModeChanged(PictureEditMode value)
    {
        if (value == PictureEditMode.None)
        {
            _drawOver = null;
        }

        if (value != PictureEditMode.Zoom)
        {
            _zoomEndFor = null;
        }

        if (value != PictureEditMode.Hide)
        {
            _newHideStyle = HideStyle.Blur;
        }

        // The guide sits over the picture; once a picture tool is picked it would only be in the way.
        if (value != PictureEditMode.None && ShowGuide)
        {
            DismissGuide();
        }

        OnPropertyChanged(nameof(ShowSelectedLookStrip));
        RaiseDrawingModeChanged();
        RedrawPreview();
        RaiseShapePreviewChanged();
    }

    partial void OnSelectedLookIdChanged(Guid? value)
    {
        _typedCaptionId = null;
        _fillingCaptionText = true;
        try
        {
            SelectedCaptionText = SelectedCaption?.Text ?? string.Empty;
            SelectedCaptionSubtitle = SelectedCaption?.Subtitle ?? string.Empty;
        }
        finally
        {
            _fillingCaptionText = false;
        }

        OnPropertyChanged(nameof(IsSelectedCard));
        OnPropertyChanged(nameof(SelectedCaptionHasSubtitle));
        OnPropertyChanged(nameof(SelectedCaptionTitle));
        OnPropertyChanged(nameof(AnimationTargetText));
        RaiseSelectedLookChanged();

        // A selected close-up shows the whole picture with its box on it, so the picture is drawn again.
        RedrawPreview();
        RaiseShapePreviewChanged();
    }

    partial void OnSelectedCropShapeChanged(EditorChoice<double> value)
    {
        if (value == null)
        {
            SelectedCropShape = _cropShapes[0];
            return;
        }

        // Picking a shape fits the largest frame of it into the current one, at once.
        if (value.Value > 0 && Edits != null && IsCropping)
        {
            SetCrop(CropRect.FitRatio(value.Value, _pictureAspect));
        }
    }

    private string ShownText(TimeRange shown) =>
        Edits is { } edits && IsWholeVideo(edits, shown)
            ? SHOWN_WHOLE_TEXT
            : string.Format(CultureInfo.CurrentCulture, SHOWN_FORMAT, TimelineRange(shown));

    /// <summary>
    /// "Blurred · whole recording", "Bottom · 0:02.0 – 0:05.0": how and when (on the timeline, where the item is), for a
    /// row in Changes; one running past the video's end, on black, says so.
    /// </summary>
    private static string LookDetail(string how, TimeRange shown, EditDecisionList edits) =>
        string.Format(CultureInfo.CurrentCulture, LOOK_DETAIL_FORMAT, how, IsWholeVideo(edits, shown) ? WHOLE_SHOWN_TEXT : TimelineRange(shown))
        + (shown.EndMs > edits.VideoDurationMs ? PAST_VIDEO_END_SUFFIX : string.Empty);

    /// <summary>True when an item over <paramref name="shown"/> covers the whole video.</summary>
    private static bool IsWholeVideo(EditDecisionList edits, TimeRange shown) => shown.StartMs <= 0 && shown.EndMs >= edits.VideoDurationMs;

    /// <summary>"0:02.0 – 0:05.0": a stretch already in timeline time.</summary>
    private static string TimelineRange(TimeRange shown) =>
        DurationConverter.FormatTenths(shown.StartMs) + RANGE_SEPARATOR + DurationConverter.FormatTenths(shown.EndMs);

    /// <summary>
    /// A Text or Effects item as a row in Changes: placed (for its order and the jump to it) where it starts playing in
    /// the recording; past the video's end, at the end.
    /// </summary>
    private static EditorChange LookChange(EditDecisionList edits, EditorChangeKind kind, TimeRange shown, string title, string detail, string tip, Guid id)
    {
        var inResult = kind == EditorChangeKind.Text ? edits.TextInResult(shown) : edits.EffectInResult(shown);
        var (startMs, endMs) = inResult is { } played
            ? (edits.ToSourceMs(played.StartMs), edits.ToSourceMs(played.EndMs))
            : (edits.SourceDurationMs, edits.SourceDurationMs);
        return new EditorChange(kind, startMs, Math.Max(startMs, endMs), title, detail, tip, id);
    }

    private static string TextTitle(Caption caption) => string.Format(CultureInfo.CurrentCulture, TEXT_TITLE_FORMAT, caption.Text);

    private static string Removing(string title) => string.Format(CultureInfo.CurrentCulture, REMOVE_CHANGE_FORMAT, title);

    /// <summary>The picture's changes as Changes lists them: hidden areas, the crop, captions and the fades.</summary>
    private static IEnumerable<EditorChange> ToPictureChanges(EditDecisionList edits, (int Width, int Height) pictureSize)
    {
        var looks = edits.Looks;
        foreach (var area in looks.Hidden)
        {
            yield return LookChange(
                edits,
                EditorChangeKind.HiddenArea,
                area.Shown,
                HIDDEN_TITLE,
                LookDetail(area.Style == HideStyle.Solid ? SOLID_TEXT : BLUR_TEXT, area.Shown, edits),
                REMOVE_HIDDEN_TIP,
                area.Id);
        }

        if (looks.Crop is { } crop)
        {
            var (_, _, width, height) = crop.ToPixels(Math.Max(1, pictureSize.Width), Math.Max(1, pictureSize.Height), even: false);
            var detail = pictureSize is { Width: > 0, Height: > 0 } ? VideoSaveOptions.Dimensions(width, height) : CROP_PART_TEXT;
            yield return new EditorChange(EditorChangeKind.Crop, 0, edits.SourceDurationMs, CROP_TITLE, detail, REMOVE_CROP_TIP);
        }

        foreach (var caption in looks.Captions)
        {
            var where = caption.IsCard ? CardStyleLabel(caption.Card) : _placementChoices.First(choice => choice.Value == caption.Placement).Label;
            yield return LookChange(
                edits,
                EditorChangeKind.Text,
                caption.Shown,
                caption.IsCard ? CardChangeTitle(caption) : caption.IsHeadline ? HeadlineChangeTitle(caption) : caption.Card != CaptionCard.None ? StyledChangeTitle(caption) : TextTitle(caption),
                LookDetail(where, caption.Shown, edits) + MotionSuffix(caption.Motion),
                REMOVE_TEXT_TIP,
                caption.Id);
        }

        foreach (var change in ToAttentionChanges(edits))
        {
            yield return change;
        }

        var fadeMs = PictureLooks.FadeLengthMs(edits.ResultDurationMs, edits.Looks.FadeMs);
        if (looks.FadeIn)
        {
            var start = edits.Runs[0].StartMs;
            yield return new EditorChange(
                EditorChangeKind.FadeIn,
                start,
                edits.ToSourceMs(fadeMs),
                FADE_IN_TITLE,
                string.Format(CultureInfo.CurrentCulture, FADE_IN_DETAIL_FORMAT, FormatLength(fadeMs)),
                REMOVE_FADE_IN_TIP);
        }

        if (looks.FadeOut)
        {
            yield return new EditorChange(
                EditorChangeKind.FadeOut,
                edits.ToSourceMs(edits.ResultDurationMs - fadeMs),
                edits.Runs[^1].EndMs,
                FADE_OUT_TITLE,
                string.Format(CultureInfo.CurrentCulture, FADE_OUT_DETAIL_FORMAT, FormatLength(fadeMs)),
                REMOVE_FADE_OUT_TIP);
        }
    }

    /// <summary>Takes back one picture change from Changes, or returns false when <paramref name="change"/> is not one.</summary>
    private bool RemovePictureChange(EditorChange change)
    {
        var title = Removing(change.Title);
        Func<EditDecisionList, EditDecisionList>? operation = change.Kind switch
        {
            EditorChangeKind.HiddenArea when change.LookId is { } id => edits => edits.WithLooks(edits.Looks.WithoutHidden(id)),
            EditorChangeKind.Text when change.LookId is { } id => edits => edits.WithLooks(edits.Looks.WithoutCaption(id)),
            EditorChangeKind.Crop => edits => edits.WithLooks(edits.Looks.WithCrop(null)),
            EditorChangeKind.FadeIn => edits => edits.WithLooks(edits.Looks.WithFades(false, edits.Looks.FadeOut)),
            EditorChangeKind.FadeOut => edits => edits.WithLooks(edits.Looks.WithFades(edits.Looks.FadeIn, false)),
            EditorChangeKind.Arrow or EditorChangeKind.Box when change.LookId is { } id => edits => edits.WithLooks(edits.Looks.WithoutMark(id)),
            EditorChangeKind.Zoom when change.LookId is { } id => edits => edits.WithLooks(edits.Looks.WithoutZoom(id)),
            EditorChangeKind.FrameAim when change.LookId is { } id => edits => edits.WithLooks(edits.Looks.WithoutAim(id)),
            _ => null
        };
        if (operation == null)
        {
            return false;
        }

        Apply(title, operation);
        return true;
    }

    /// <summary>A click on a picture change in Changes: selects it on the picture (the crop opens Crop).</summary>
    private void FocusPictureChange(EditorChange change)
    {
        switch (change.Kind)
        {
            case EditorChangeKind.HiddenArea or EditorChangeKind.Text or EditorChangeKind.Arrow or EditorChangeKind.Box or EditorChangeKind.Zoom:
                PictureMode = PictureEditMode.None;
                SelectedLookId = change.LookId;
                break;
            case EditorChangeKind.Crop:
                SelectedLookId = null;
                PictureMode = PictureEditMode.Crop;
                break;
            case EditorChangeKind.FrameAim:
                // An aim only shows in a phone's or a square's shape: the picture is shown in one.
                PictureMode = PictureEditMode.None;
                SelectedLookId = null;
                if (SelectedShape.Value is not (SaveShape.Tall or SaveShape.Square))
                {
                    SelectedPreviewShape = _previewShapeChoices.First(choice => choice.Value == SaveShape.Tall);
                }

                break;
        }
    }

    /// <summary>Takes in the picture's size once the recording is open: crop shapes and sizes are measured against it.</summary>
    private void SetPictureSize(int width, int height)
    {
        _pictureSize = (width, height);
        _pictureAspect = width > 0 && height > 0 ? (double)width / height : _pictureAspect;
        OnPropertyChanged(nameof(PictureAspect));
        RaiseShapePreviewChanged();
    }
}
