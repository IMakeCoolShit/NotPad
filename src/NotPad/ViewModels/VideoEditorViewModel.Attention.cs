using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using NotPad.Core.Recording.Editing;

namespace NotPad.ViewModels;

/// <summary>
/// Drawing attention: arrows and box outlines drawn on the picture in a colour and thickness, and close-ups that ease
/// in on part of the picture and back out. Each is drawn by dragging on the picture, shown over the selection (or the
/// whole recording), moved and resized like a hidden area, listed in Changes with an × of its own, and undone like any
/// other edit.
/// </summary>
internal sealed partial class VideoEditorViewModel
{
    internal const string ARROW_TITLE = "Arrow";
    internal const string BOX_TITLE = "Box";
    internal const string ZOOM_TITLE = "Zoom in";
    internal const string MOVE_MARK_TITLE = "Move mark";
    internal const string MARK_COLOUR_TITLE = "Change mark colour";
    internal const string MARK_THICKNESS_TITLE = "Change mark thickness";
    internal const string MARK_TIMING_TITLE = "Change when the mark shows";
    internal const string MOVE_ZOOM_TITLE = "Move zoom";
    internal const string ZOOM_MOVES_TITLE = "Move the camera";
    internal const string ZOOM_STILL_TITLE = "Hold the camera still";
    internal const string ZOOM_END_HINT = "Drag a box where the camera should end up. While the zoom is on, it glides there from where it starts.";
    private const string ZOOM_END_MODE_TEXT = "Drag a box where the camera should end up";
    private const string ZOOM_MOVES_SUFFIX = " · camera moves";
    private const string ZOOM_MOVES_TEXT = "Glides to another place";
    private const string ZOOM_STILL_TEXT = "Holds still";
    internal const string ARROW_HINT = "Drag from where the arrow starts to what it points at.";
    internal const string BOX_HINT = "Drag a box around what you want to point out.";
    internal const string ZOOM_HINT = "Drag a box around what to zoom in on. The video glides in to it, then back out.";
    private const string ARROW_MODE_TEXT = "Drag from the start of the arrow to what it points at";
    private const string BOX_MODE_TEXT = "Drag a box around what to point out";
    private const string ZOOM_MODE_TEXT = "Drag a box around what to zoom in on";
    private const string HIDE_MODE_TEXT = "Drag a box over what you want to hide";
    private const string REMOVE_MARK_TIP = "Take this mark off the picture";
    private const string REMOVE_ZOOM_TIP = "Stop zooming in here";
    private const string DRAW_TIP = "Point something out: draw an arrow or a box on the picture";
    private const string ZOOM_TIP = "Zoom in on part of the picture for a while: drag a box around it. Select a part of the timeline first to zoom only there";
    private const string ZOOM_TIMES_FORMAT = "{0:0.#}x closer";

    private Guid? _zoomEndFor;

    private static readonly IReadOnlyList<EditorChoice<MarkColor>> _markColors =
    [
        new(MarkColor.Red, "Red", "Red: stands out on almost anything"),
        new(MarkColor.Yellow, "Yellow", "Yellow: bright, like a highlighter"),
        new(MarkColor.Green, "Green", "Green"),
        new(MarkColor.Blue, "Blue", "Blue"),
        new(MarkColor.White, "White", "White: for dark screens"),
    ];

    private static readonly IReadOnlyList<EditorChoice<MarkThickness>> _markThicknesses =
    [
        new(MarkThickness.Thin, "Thin", "A thin line"),
        new(MarkThickness.Medium, "Medium", "A medium line"),
        new(MarkThickness.Thick, "Thick", "A thick line, easy to see on a small screen"),
    ];

    /// <summary>The colour a new arrow or box is drawn in.</summary>
    [ObservableProperty]
    public partial EditorChoice<MarkColor> NewMarkColor { get; set; } = _markColors[0];

    /// <summary>How thick a new arrow or box is.</summary>
    [ObservableProperty]
    public partial EditorChoice<MarkThickness> NewMarkThickness { get; set; } = _markThicknesses[1];

    public IReadOnlyList<EditorChoice<MarkColor>> MarkColorChoices => _markColors;

    public IReadOnlyList<EditorChoice<MarkThickness>> MarkThicknessChoices => _markThicknesses;

    public IReadOnlyList<PictureMark> Marks => Edits?.Looks.Marks ?? [];

    public IReadOnlyList<PictureZoom> Zooms => Edits?.Looks.Zooms ?? [];

    public PictureMark? SelectedMark => SelectedLookId is { } id ? Marks.FirstOrDefault(mark => mark.Id == id) : null;

    public PictureZoom? SelectedZoom => SelectedLookId is { } id ? Zooms.FirstOrDefault(zoom => zoom.Id == id) : null;

    public bool HasSelectedMark => SelectedMark != null;

    public bool HasSelectedZoom => SelectedZoom != null;

    /// <summary>"Arrow" or "Box": the selected mark's name, for its strip.</summary>
    public string SelectedMarkTitle => SelectedMark?.Shape == MarkShape.Box ? BOX_TITLE : ARROW_TITLE;

    /// <summary>The selected mark's colour as a choice; picking another recolours it, one undo step.</summary>
    public EditorChoice<MarkColor>? SelectedMarkColorChoice
    {
        get => SelectedMark is { } mark ? _markColors.First(choice => choice.Value == mark.Color) : null;
        set
        {
            if (value != null && SelectedMark is { } mark && mark.Color != value.Value)
            {
                ChangeMark(mark with { Color = value.Value }, MARK_COLOUR_TITLE);
            }
        }
    }

    /// <summary>The selected mark's thickness as a choice; picking another changes it, one undo step.</summary>
    public EditorChoice<MarkThickness>? SelectedMarkThicknessChoice
    {
        get => SelectedMark is { } mark ? _markThicknesses.First(choice => choice.Value == mark.Thickness) : null;
        set
        {
            if (value != null && SelectedMark is { } mark && mark.Thickness != value.Value)
            {
                ChangeMark(mark with { Thickness = value.Value }, MARK_THICKNESS_TITLE);
            }
        }
    }

    /// <summary>"2.5x closer": how far the selected close-up zooms in.</summary>
    public string SelectedZoomText => SelectedZoom is { } zoom ? ZoomTimes(zoom) : string.Empty;

    /// <summary>"Glides to another place" or "Holds still": what the selected close-up's camera does.</summary>
    public string SelectedZoomMotionText => SelectedZoom is { } zoom ? zoom.Moves ? ZOOM_MOVES_TEXT : ZOOM_STILL_TEXT : string.Empty;

    /// <summary>True when the selected close-up's camera glides somewhere, so it can be held still again.</summary>
    public bool SelectedZoomMoves => SelectedZoom?.Moves == true;

    /// <summary>True while a drag on the picture chooses where a close-up's camera ends up, not a new close-up.</summary>
    public bool IsChoosingZoomEnd => _zoomEndFor != null && PictureMode == PictureEditMode.Zoom;

    public bool IsDrawingArrow => PictureMode == PictureEditMode.Arrow;

    public bool IsDrawingBox => PictureMode == PictureEditMode.Box;

    public bool IsZooming => PictureMode == PictureEditMode.Zoom;

    /// <summary>True in a mode where a drag draws something new: a hidden area, an arrow, a box or a close-up.</summary>
    public bool IsDrawing => PictureMode is PictureEditMode.Hide or PictureEditMode.Arrow or PictureEditMode.Box or PictureEditMode.Zoom;

    /// <summary>What to do in the drawing mode, said on the pill in place of the picture tools.</summary>
    public string DrawingModeText => IsChoosingZoomEnd ? ZOOM_END_MODE_TEXT : PictureMode switch
    {
        PictureEditMode.Arrow => ARROW_MODE_TEXT,
        PictureEditMode.Box => BOX_MODE_TEXT,
        PictureEditMode.Zoom => ZOOM_MODE_TEXT,
        _ => HIDE_MODE_TEXT
    };

    public string DrawToolTip => DRAW_TIP;

    public string ZoomToolTip => ZOOM_TIP;

    /// <summary>Arrow: the next drag on the picture draws one. Pressed again, it stops.</summary>
    [RelayCommand(CanExecute = nameof(CanUsePictureTools))]
    private void StartArrow() => ToggleMode(PictureEditMode.Arrow);

    /// <summary>Box: the next drag on the picture draws a box outline. Pressed again, it stops.</summary>
    [RelayCommand(CanExecute = nameof(CanUsePictureTools))]
    private void StartBox() => ToggleMode(PictureEditMode.Box);

    /// <summary>Zoom in: the next drag on the picture chooses what to zoom in on. Pressed again, it stops.</summary>
    [RelayCommand(CanExecute = nameof(CanUsePictureTools))]
    private void StartZoom() => ToggleMode(PictureEditMode.Zoom);

    /// <summary>
    /// A box dragged out on the picture in a drawing mode: hidden, marked or zoomed in on, over the selection or the
    /// whole recording. <paramref name="tip"/> is where an arrow points: the corner the drag ended at.
    /// </summary>
    public void AddDrawn(PictureRect area, ArrowTip tip)
    {
        switch (PictureMode)
        {
            case PictureEditMode.Hide:
                AddHiddenArea(area);
                break;
            case PictureEditMode.Arrow or PictureEditMode.Box:
                AddMark(area, PictureMode == PictureEditMode.Box ? MarkShape.Box : MarkShape.Arrow, tip);
                break;
            case PictureEditMode.Zoom when _zoomEndFor is { } id:
                SetZoomEnd(id, area);
                break;
            case PictureEditMode.Zoom:
                AddZoom(area);
                break;
        }
    }

    /// <summary>"Move the camera": the next drag on the picture chooses where the selected close-up glides to.</summary>
    [RelayCommand]
    private void ChooseZoomEnd()
    {
        if (SelectedZoom is not { } zoom || !CanUsePictureTools())
        {
            return;
        }

        SelectedLookId = null;
        _zoomEndFor = zoom.Id;
        PictureMode = PictureEditMode.Zoom;
        RaiseDrawingModeChanged();
        OnPropertyChanged(nameof(HintText));
    }

    /// <summary>"Hold still": the selected close-up stays on its area again.</summary>
    [RelayCommand]
    private void HoldZoomStill()
    {
        if (SelectedZoom is { Moves: true } zoom)
        {
            Apply(ZOOM_STILL_TITLE, edits => edits.WithLooks(edits.Looks.WithZoom(zoom with { EndArea = null })));
        }
    }

    /// <summary>Where the close-up <paramref name="id"/>'s camera glides to, kept to the picture's shape.</summary>
    public void SetZoomEnd(Guid id, PictureRect area)
    {
        _zoomEndFor = null;
        if (Edits is not { } current || current.Looks.Zooms.FirstOrDefault(zoom => zoom.Id == id) is not { } found)
        {
            PictureMode = PictureEditMode.None;
            return;
        }

        var end = PictureLooks.ZoomArea(area.Inside(), current.Looks.Crop);
        Apply(ZOOM_MOVES_TITLE, edits => edits.WithLooks(edits.Looks.WithZoom(found with { EndArea = end })));
        PictureMode = PictureEditMode.None;
        SelectedLookId = id;
    }

    /// <summary>An arrow or box drawn on the picture, in the colour and thickness chosen.</summary>
    public void AddMark(PictureRect area, MarkShape shape, ArrowTip tip)
    {
        PictureMark mark = new(Guid.NewGuid(), shape, area.Inside(), tip, NewMarkColor.Value, NewMarkThickness.Value, DefaultShown());
        if (Apply(shape == MarkShape.Box ? BOX_TITLE : ARROW_TITLE, edits => edits.WithLooks(edits.Looks.WithMark(mark))))
        {
            PictureMode = PictureEditMode.None;
            SelectedLookId = mark.Id;
        }
    }

    /// <summary>A close-up on <paramref name="area"/>, kept to the picture's shape, over the selection or the whole recording.</summary>
    public void AddZoom(PictureRect area)
    {
        if (Edits is not { } current)
        {
            return;
        }

        PictureZoom zoom = new(Guid.NewGuid(), PictureLooks.ZoomArea(area.Inside(), current.Looks.Crop), DefaultShown());
        if (Apply(ZOOM_TITLE, edits => edits.WithLooks(edits.Looks.WithZoom(zoom))))
        {
            PictureMode = PictureEditMode.None;
            SelectedLookId = zoom.Id;
        }
    }

    /// <summary>A hidden area, mark or close-up dragged to a new place or size on the picture: one undo step per drag.</summary>
    public void MoveLook(Guid id, PictureRect area)
    {
        if (IsLookLocked(id))
        {
            return;
        }

        if (HiddenAreas.Any(hidden => hidden.Id == id))
        {
            MoveHiddenArea(id, area);
        }
        else if (Marks.FirstOrDefault(mark => mark.Id == id) is { } mark && mark.Area != area.Inside())
        {
            ChangeMark(mark with { Area = area.Inside() }, MOVE_MARK_TITLE);
        }
        else if (Zooms.FirstOrDefault(zoom => zoom.Id == id) is { } zoom && Edits is { } edits)
        {
            var fitted = PictureLooks.ZoomArea(area.Inside(), edits.Looks.Crop);
            if (fitted != zoom.Area)
            {
                Apply(MOVE_ZOOM_TITLE, current => current.WithLooks(current.Looks.WithZoom(zoom with { Area = fitted })));
            }
        }
    }

    private void ToggleMode(PictureEditMode mode)
    {
        _zoomEndFor = null;
        SelectedLookId = null;
        PictureMode = PictureMode == mode ? PictureEditMode.None : mode;
    }

    private void ChangeMark(PictureMark mark, string title) => Apply(title, edits => edits.WithLooks(edits.Looks.WithMark(mark)));

    /// <summary>"2.5x closer": how many times bigger a close-up shows its part of the picture.</summary>
    private string ZoomTimes(PictureZoom zoom) =>
        string.Format(CultureInfo.CurrentCulture, ZOOM_TIMES_FORMAT, 1 / PictureLooks.ZoomTarget(zoom.Area, Edits?.Looks.Crop).Width);

    /// <summary>The marks and close-ups as Changes lists them.</summary>
    private static IEnumerable<EditorChange> ToAttentionChanges(EditDecisionList edits)
    {
        foreach (var mark in edits.Looks.Marks)
        {
            var colour = _markColors.First(choice => choice.Value == mark.Color).Label;
            yield return new EditorChange(
                mark.Shape == MarkShape.Box ? EditorChangeKind.Box : EditorChangeKind.Arrow,
                mark.Shown.StartMs,
                mark.Shown.EndMs,
                mark.Shape == MarkShape.Box ? BOX_TITLE : ARROW_TITLE,
                LookDetail(colour, mark.Shown, edits) + MotionSuffix(mark.Motion),
                REMOVE_MARK_TIP,
                mark.Id);
        }

        foreach (var zoom in edits.Looks.Zooms)
        {
            var times = string.Format(CultureInfo.CurrentCulture, ZOOM_TIMES_FORMAT, 1 / PictureLooks.ZoomTarget(zoom.Area, edits.Looks.Crop).Width);
            yield return new EditorChange(
                EditorChangeKind.Zoom,
                zoom.Shown.StartMs,
                zoom.Shown.EndMs,
                ZOOM_TITLE,
                LookDetail(times, zoom.Shown, edits) + (zoom.Moves ? ZOOM_MOVES_SUFFIX : string.Empty),
                REMOVE_ZOOM_TIP,
                zoom.Id);
        }
    }

    private void RaiseAttentionChanged()
    {
        OnPropertyChanged(nameof(Marks));
        OnPropertyChanged(nameof(Zooms));
        OnPropertyChanged(nameof(SelectedMark));
        OnPropertyChanged(nameof(SelectedZoom));
        OnPropertyChanged(nameof(HasSelectedMark));
        OnPropertyChanged(nameof(HasSelectedZoom));
        OnPropertyChanged(nameof(SelectedMarkTitle));
        OnPropertyChanged(nameof(SelectedMarkColorChoice));
        OnPropertyChanged(nameof(SelectedMarkThicknessChoice));
        OnPropertyChanged(nameof(SelectedZoomText));
        OnPropertyChanged(nameof(SelectedZoomMotionText));
        OnPropertyChanged(nameof(SelectedZoomMoves));
        StartArrowCommand.NotifyCanExecuteChanged();
        StartBoxCommand.NotifyCanExecuteChanged();
        StartZoomCommand.NotifyCanExecuteChanged();
    }

    private void RaiseDrawingModeChanged()
    {
        OnPropertyChanged(nameof(IsDrawingArrow));
        OnPropertyChanged(nameof(IsDrawingBox));
        OnPropertyChanged(nameof(IsZooming));
        OnPropertyChanged(nameof(IsDrawing));
        OnPropertyChanged(nameof(DrawingModeText));
        OnPropertyChanged(nameof(IsChoosingZoomEnd));
    }
}
