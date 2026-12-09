using System.Globalization;
using CommunityToolkit.Mvvm.Input;
using NotPad.Converters;
using NotPad.Core.Recording.Editing;

namespace NotPad.ViewModels;

/// <summary>
/// "Preview as": the picture shown as the save will make it, wide, for a phone (9:16) or square, with the words laid out
/// for that shape. A phone's or square's frame, filled by a window across the picture, can be aimed: dragged across
/// the picture for the part under the playhead, or aimed from the playhead on ("Aim here"), the frame holding still
/// between two aims in one part and gliding over just before the second. Each aim is a change of its own in Changes, and undoable.
/// </summary>
/// <remarks>
/// The preview works the window out with the same <see cref="Reframe"/> track a save does, and draws the shape with the
/// same rules (<see cref="PictureLooksPainter"/>), so what it shows is what is saved. While a picture tool is in use or
/// a look is selected, the whole picture shows instead, as it does for a close-up.
/// </remarks>
internal sealed partial class VideoEditorViewModel
{
    internal const string AIM_TITLE = "Aim the frame";
    internal const string MOVE_AIM_TITLE = "Move the frame";
    internal const string AIM_CHANGE_TITLE = "Frame aimed";
    private const string AIM_DETAIL_FORMAT = "From {0} · {1} · phone and square";
    private const string AIM_LEFT_TEXT = "left side";
    private const string AIM_MIDDLE_TEXT = "middle";
    private const string AIM_RIGHT_TEXT = "right side";
    private const string REMOVE_AIM_TIP = "Let the frame follow what you point at again";
    private const string AIM_HERE_TIP = "Keep the frame where it is from the playhead on; aim it again later and it stays put until just before then, and glides over";
    private const string AIM_IN_CUT_TIP = "Move the playhead onto a kept part to aim the frame there";
    private const string AIM_HINT_TEXT = "Drag the bright frame left or right to aim it";
    private const string FIT_HINT_TEXT = "The whole picture sits on a blurred copy. Turn on Fill the frame to aim it";

    /// <summary>Where an aim counts as left or right of the middle, in shares of the picture's width.</summary>
    private const double AIM_SIDE = 0.4;

    private static readonly IReadOnlyList<EditorChoice<SaveShape>> _previewShapeChoices =
    [
        new(SaveShape.Original, "16:9", "See the video wide, as it is: YouTube and computers"),
        new(SaveShape.Tall, "Phone 9:16", "See the video as a phone shows it: Shorts, Reels, TikTok"),
        new(SaveShape.Square, "Square", "See the video as a square post"),
    ];

    /// <summary>The track the frame's window follows, worked out once per edit and window width.</summary>
    private (EditDecisionList Edits, double Share, IReadOnlyList<(long Ms, double X)> Track)? _aimTrack;

    /// <summary>Where the window is being dragged to, before it is let go; null when no drag is under way.</summary>
    private double? _aimDraft;

    /// <summary>Where the window was when the drag started.</summary>
    private double _aimDragFrom;

    public IReadOnlyList<EditorChoice<SaveShape>> PreviewShapeChoices => _previewShapeChoices;

    /// <summary>
    /// The shape the picture is shown in: the same choice as Save's. Picking a phone or a square fills the frame, which
    /// can then be aimed; picking 16:9 keeps a wide save, or a GIF, as it was.
    /// </summary>
    public EditorChoice<SaveShape> SelectedPreviewShape
    {
        get => _previewShapeChoices.FirstOrDefault(choice => choice.Value == SelectedShape.Value) ?? _previewShapeChoices[0];
        set
        {
            if (value == null || value.Value == SelectedPreviewShape.Value)
            {
                return;
            }

            if (value.Value is SaveShape.Tall or SaveShape.Square)
            {
                FillFrame = true;
            }

            SelectedShape = _shapeChoices.First(choice => choice.Value == value.Value);
        }
    }

    /// <summary>The shape switch shows for a video that can be saved in another shape.</summary>
    public bool ShowPreviewShapes => HasRecording && IsVideoSource;

    /// <summary>The shape switch and its aiming, above the picture while nothing is being drawn or adjusted there.</summary>
    public bool ShowShapeBar => ShowPreviewShapes && PictureMode == PictureEditMode.None && SelectedLookId == null;

    /// <summary>True when the picture is drawn in a phone's or square's shape rather than its own.</summary>
    public bool IsShapePreview => ShapeCanvas() != null && PictureMode == PictureEditMode.None && SelectedLookId == null;

    /// <summary>True when the phone's or square's frame is filled by a window that can be aimed.</summary>
    public bool CanDragAim => IsShapePreview && AimShare() != null;

    /// <summary>True when the phone's safe area is drawn over the picture: what the app's own buttons and words may cover.</summary>
    public bool ShowPhoneSafeArea => IsShapePreview && SelectedShape.Value == SaveShape.Tall;

    /// <summary>The line beside the shape switch: how to aim, or why it cannot be.</summary>
    public string ShapeHintText => !IsShapePreview || SelectedShape.Value is not (SaveShape.Tall or SaveShape.Square)
        ? string.Empty
        : CanDragAim ? AIM_HINT_TEXT : FIT_HINT_TEXT;

    public bool HasShapeHint => ShapeHintText.Length > 0;

    /// <summary>Fill the frame beside the shape switch, for a phone or square.</summary>
    public bool ShowShapeFill => IsShapePreview && ShowFillFrame;

    public bool CanAimHere => CanDragAim && !IsSaving && Edits is { } edits && PartAt(edits, (long)PositionMs) != null;

    public string AimHereToolTip => CanDragAim && !CanAimHere ? AIM_IN_CUT_TIP : AIM_HERE_TIP;

    /// <summary>"Aim here": keeps the frame where it shows now from the playhead on, as an aim of its own.</summary>
    [RelayCommand(CanExecute = nameof(CanAimHere))]
    private void AimHere()
    {
        if (!CanAimHere || Edits is not { } edits || AimShare() is not { } share)
        {
            return;
        }

        var at = (long)PositionMs;
        var x = WindowXAt(edits, at, share);
        var existing = edits.Looks.Aims.FirstOrDefault(aim => aim.AtMs == at);
        Apply(AIM_TITLE, current => current.WithLooks(current.Looks.WithAim(new FrameAim(existing?.Id ?? Guid.NewGuid(), at, x))));
    }

    /// <summary>
    /// The frame dragged <paramref name="pictureShare"/> of the picture's width across (right is positive), following
    /// the pointer. Shown at once; nothing changes until it is let go.
    /// </summary>
    public void DragAim(double pictureShare)
    {
        if (!CanDragAim || Edits is not { } edits || AimShare() is not { } share || !double.IsFinite(pictureShare))
        {
            return;
        }

        if (_aimDraft == null)
        {
            Pause();
            _aimDragFrom = WindowXAt(edits, (long)PositionMs, share);
        }

        _aimDraft = Math.Clamp(_aimDragFrom + pictureShare, share / 2, 1 - (share / 2));
        OnPropertyChanged(nameof(AimWindow));
        RedrawPreview();
    }

    /// <summary>
    /// Where the phone's or square's frame lies on the picture now, as fractions of it, while the rest of the picture is
    /// shown darkened round it; null when it is not.
    /// </summary>
    public PictureRect? AimWindow
    {
        get
        {
            if (!CanDragAim || Edits is not { } edits || AimShare() is not { } share)
            {
                return null;
            }

            var x = _aimDraft ?? WindowXAt(edits, (long)PositionMs, share);
            return new PictureRect(Reframe.LeftOf(x, share), 0, share, 1);
        }
    }

    /// <summary>
    /// The drag let go: the aim in force in the part under the playhead moves there, or, in a part not aimed yet, the
    /// whole part is aimed there. One undoable step.
    /// </summary>
    public void DropAim()
    {
        if (_aimDraft is not { } x)
        {
            return;
        }

        _aimDraft = null;
        if (Edits is not { } edits || PartAt(edits, (long)PositionMs) is not { } part || Math.Abs(x - _aimDragFrom) < 0.0005)
        {
            OnPropertyChanged(nameof(AimWindow));
            RedrawPreview();
            return;
        }

        if (Reframe.AimInForce(edits, (long)PositionMs) is { } aim)
        {
            Apply(MOVE_AIM_TITLE, current => current.WithLooks(current.Looks.WithAim(aim with { X = x })));
        }
        else
        {
            Apply(AIM_TITLE, current => current.WithLooks(current.Looks.WithAim(new FrameAim(Guid.NewGuid(), part.StartMs, x))));
        }

        RedrawPreview();
    }

    /// <summary>A drag that ended without being let go over the picture: nothing changes.</summary>
    public void CancelAim()
    {
        if (_aimDraft != null)
        {
            _aimDraft = null;
            OnPropertyChanged(nameof(AimWindow));
            RedrawPreview();
        }
    }

    /// <summary>The shape the preview draws at <paramref name="resultMs"/>, or null for the picture's own.</summary>
    private PictureShape? PreviewShape(EditDecisionList edits, long resultMs)
    {
        if (!IsShapePreview || ShapeCanvas() is not { } canvas)
        {
            return null;
        }

        if (AimShare() is not { } share)
        {
            return new PictureShape(canvas.Width, canvas.Height, null);
        }

        var x = _aimDraft ?? Reframe.ValueAt(AimTrack(edits, share), resultMs);
        return new PictureShape(canvas.Width, canvas.Height, x, Around: true);
    }

    /// <summary>The window's middle at <paramref name="sourceMs"/>, as a save would put it.</summary>
    private double WindowXAt(EditDecisionList edits, long sourceMs, double share) =>
        Reframe.ValueAt(AimTrack(edits, share), edits.ToResultMs(sourceMs) ?? edits.ToResultMs(edits.NextKeptMs(sourceMs) ?? 0) ?? 0);

    /// <summary>The shape a save makes (and the preview shows), or null for the picture's own (and a GIF, which keeps it).</summary>
    private (int Width, int Height)? ShapeCanvas() => HasRecording && IsVideoSource ? SaveOptions.Canvas : null;

    /// <summary>The window's width as a share of the picture's when the shape is filled; null when it is fitted inside.</summary>
    private double? AimShare()
    {
        if (!SaveOptions.FillFrame || ShapeCanvas() is not { } canvas || Edits is not { } edits || _pictureSize is not { Width: > 0, Height: > 0 })
        {
            return null;
        }

        return Reframe.WindowShare(canvas, PictureLooksPainter.CroppedSize(_pictureSize.Width, _pictureSize.Height, edits.Looks, even: true));
    }

    private IReadOnlyList<(long Ms, double X)> AimTrack(EditDecisionList edits, double share)
    {
        if (_aimTrack is { } kept && ReferenceEquals(kept.Edits, edits) && kept.Share == share)
        {
            return kept.Track;
        }

        var track = Reframe.FocusTrack(edits, share);
        _aimTrack = (edits, share, track);
        return track;
    }

    /// <summary>The part (between splits and cuts) under <paramref name="sourceMs"/>, or null in a cut.</summary>
    private static TimeRange? PartAt(EditDecisionList edits, long sourceMs) =>
        edits.Segments.FirstOrDefault(segment => segment.Contains(sourceMs)) is { LengthMs: > 0 } part ? part : null;

    private void RaiseShapePreviewChanged()
    {
        OnPropertyChanged(nameof(SelectedPreviewShape));
        OnPropertyChanged(nameof(ShowPreviewShapes));
        OnPropertyChanged(nameof(ShowShapeBar));
        OnPropertyChanged(nameof(IsShapePreview));
        OnPropertyChanged(nameof(CanDragAim));
        OnPropertyChanged(nameof(ShowPhoneSafeArea));
        OnPropertyChanged(nameof(ShapeHintText));
        OnPropertyChanged(nameof(HasShapeHint));
        OnPropertyChanged(nameof(ShowShapeFill));
        RaiseAimHereChanged();
        RedrawPreview();
    }

    private void RaiseAimHereChanged()
    {
        OnPropertyChanged(nameof(AimWindow));
        OnPropertyChanged(nameof(CanAimHere));
        OnPropertyChanged(nameof(AimHereToolTip));
        AimHereCommand.NotifyCanExecuteChanged();
    }

    /// <summary>The aims as Changes lists them: when each starts, and where it holds the frame.</summary>
    private static IEnumerable<EditorChange> ToAimChanges(EditDecisionList edits)
    {
        foreach (var aim in edits.Looks.Aims)
        {
            var where = aim.X < AIM_SIDE ? AIM_LEFT_TEXT : aim.X > 1 - AIM_SIDE ? AIM_RIGHT_TEXT : AIM_MIDDLE_TEXT;
            var part = PartAt(edits, aim.AtMs);
            var detail = string.Format(CultureInfo.CurrentCulture, AIM_DETAIL_FORMAT, DurationConverter.FormatTenths(aim.AtMs), where)
                + (part == null || edits.ToResultMs(aim.AtMs) == null ? IN_REMOVED_PART_SUFFIX : string.Empty);
            yield return new EditorChange(
                EditorChangeKind.FrameAim, aim.AtMs, part?.EndMs ?? aim.AtMs, AIM_CHANGE_TITLE, detail, REMOVE_AIM_TIP, aim.Id);
        }
    }
}
