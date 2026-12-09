using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using NotPad.Core.Recording.Editing;

namespace NotPad.ViewModels;

/// <summary>
/// The choices beside Save as new: quality, picture size, and leaving the sound out, each in plain words, with a guess
/// at how big the file will be. Untouched, saving does what it always did. A .nxrec keeps every frame as captured, so
/// it is offered nothing to choose, only the guess.
/// </summary>
internal sealed partial class VideoEditorViewModel
{
    private const string ESTIMATE_FORMAT = "Estimated size: {0}";
    private const string ORIGINAL_SIZE_DESCRIPTION_FORMAT = "As recorded, {0}";
    private const string SMALLER_SIZE_DESCRIPTION_FORMAT = "{0}. Smaller, and fine on most screens";
    private const string SAVE_OPTIONS_TIP = "Choose the quality, the size and whether to keep the sound";
    private const string SAVE_OPTIONS_CHANGED_FORMAT = "Saving as: {0}";
    private const string OPTION_JOINER = ", ";
    private const string WITHOUT_SOUND_SUMMARY = "without sound";
    private const string FILL_FRAME_SUMMARY = "filling the frame";
    private const string SIZE_SUMMARY_FORMAT = "{0} size";
    private const string QUALITY_SUMMARY_FORMAT = "{0} quality";

    /// <summary>The quality choices, Balanced (what saving always did) in the middle.</summary>
    private static readonly IReadOnlyList<EditorChoice<SaveQuality>> _qualityChoices =
    [
        new(SaveQuality.Smaller, "Smaller file", "A smaller file, a little softer. Good for sending to someone"),
        new(SaveQuality.Balanced, "Balanced", "Looks like the original (recommended)"),
        new(SaveQuality.Best, "Best", "The sharpest picture and the biggest file. Takes longer to save"),
    ];

    /// <summary>What the video is made for: its own shape first (what saving always did), then the usual places.</summary>
    private static readonly IReadOnlyList<EditorChoice<SaveShape>> _shapeChoices =
    [
        new(SaveShape.Original, "As it is", "The picture's own shape and size"),
        new(SaveShape.Wide, "YouTube and computers", "Wide, 16:9, 1920 × 1080"),
        new(SaveShape.Tall, "Phones", "Tall, 9:16, 1080 × 1920: Shorts, Reels, TikTok. The picture sits on a blurred copy of itself, or fills the frame"),
        new(SaveShape.Square, "Square posts", "1:1, 1080 × 1080, on a blurred copy of itself"),
        new(SaveShape.Gif, "GIF", "A moving picture without sound, for chats and web pages. Saved beside your pictures"),
    ];

    private IReadOnlyList<EditorChoice<SaveSize>> _sizeChoices = [new(SaveSize.Original, "Original", "As recorded")];
    private int _sourceHeight;

    [ObservableProperty]
    public partial EditorChoice<SaveQuality> SelectedQuality { get; set; } = _qualityChoices[1];

    [ObservableProperty]
    public partial EditorChoice<SaveShape> SelectedShape { get; set; } = _shapeChoices[0];

    public IReadOnlyList<EditorChoice<SaveShape>> ShapeChoices => _shapeChoices;

    [ObservableProperty]
    public partial EditorChoice<SaveSize> SelectedSize { get; set; } = new(SaveSize.Original, "Original", "As recorded");

    /// <summary>"Without sound": the saved video has no sound at all.</summary>
    [ObservableProperty]
    public partial bool WithoutSound { get; set; }

    /// <summary>"Fill the frame": a phone or square video filled by a window following what matters, not the whole picture fitted in.</summary>
    [ObservableProperty]
    public partial bool FillFrame { get; set; }

    /// <summary>Fill the frame is offered for the shapes narrower than a wide picture.</summary>
    public bool ShowFillFrame => IsVideoSource && SelectedShape.Value is SaveShape.Tall or SaveShape.Square;

    public IReadOnlyList<EditorChoice<SaveQuality>> QualityChoices => _qualityChoices;

    /// <summary>The original size, and each common size smaller than it; nothing bigger is offered.</summary>
    public IReadOnlyList<EditorChoice<SaveSize>> SizeChoices => _sizeChoices;

    /// <summary>What Save as new will use: the choices made here.</summary>
    public VideoSaveOptions SaveOptions => IsVideoSource
        ? new VideoSaveOptions(
            SelectedQuality.Value,
            SelectedShape.Value == SaveShape.Original ? SelectedSize.Value : SaveSize.Original,
            WithoutSound && HasSoundToEdit && SelectedShape.Value != SaveShape.Gif,
            SelectedShape.Value,
            FillFrame && SelectedShape.Value is SaveShape.Tall or SaveShape.Square)
        : VideoSaveOptions.Default;

    /// <summary>
    /// True for an MP4, which is encoded again and so has choices, and for any edit with clips (or a .nxrec with music),
    /// which is saved as one; false for a .nxrec alone.
    /// </summary>
    public bool IsVideoSource => RecordingEditService.NeedsFfmpeg(_source) || (Edits is { } edits && UsesWorkingVideo(edits));

    /// <summary>Quality is offered for an MP4, not a GIF.</summary>
    public bool ShowQualityChoices => IsVideoSource && SelectedShape.Value != SaveShape.Gif;

    /// <summary>A .nxrec's note in place of the choices.</summary>
    public bool ShowRecordingSaveNote => !IsVideoSource;

    /// <summary>Only offered when there is a smaller size to pick.</summary>
    public bool ShowSizeChoices => IsVideoSource && _sizeChoices.Count > 1 && SelectedShape.Value == SaveShape.Original;

    /// <summary>Only offered when there is sound to leave out, and a GIF has none anyway.</summary>
    public bool ShowWithoutSound => IsVideoSource && HasSoundToEdit && SelectedShape.Value != SaveShape.Gif;

    /// <summary>"Estimated size: about 14 MB": a guess from the original's size, the part kept and the choices.</summary>
    public string EstimatedSizeText => OutputEdits is not { } edits
        ? string.Empty
        : string.Format(CultureInfo.CurrentCulture, ESTIMATE_FORMAT, SaveSizeEstimate.Describe(EstimateBytes(edits)));

    /// <summary>The options button's tooltip: what it is for, and what has been picked when it is not the usual.</summary>
    public string SaveOptionsToolTip => SaveOptions.IsDefault
        ? SAVE_OPTIONS_TIP
        : string.Format(CultureInfo.CurrentCulture, SAVE_OPTIONS_CHANGED_FORMAT, DescribeOptions(SaveOptions));

    /// <summary>True when a choice differs from the usual, so the options button can show it.</summary>
    public bool HasCustomSaveOptions => !SaveOptions.IsDefault;

    private long EstimateBytes(EditDecisionList edits)
    {
        var sourceBytes = _source.ByteSize;
        return IsVideoSource
            ? SaveSizeEstimate.ForMp4(sourceBytes, edits.SourceDurationMs, edits.ResultDurationMs, _sourceHeight, HasSoundToEdit, SaveOptions)
            : SaveSizeEstimate.ForNxrec(sourceBytes, edits.SourceDurationMs, edits.ResultDurationMs);
    }

    /// <summary>Offers the sizes smaller than the recording, once its size is known.</summary>
    private void OfferSizesFor(int width, int height)
    {
        _sourceHeight = height;
        List<EditorChoice<SaveSize>> choices = [];
        foreach (var size in VideoSaveOptions.SizesFor(height))
        {
            choices.Add(VideoSaveOptions.HeightOf(size) is { } target
                ? new EditorChoice<SaveSize>(
                    size,
                    string.Create(CultureInfo.InvariantCulture, $"{target}p"),
                    string.Format(CultureInfo.CurrentCulture, SMALLER_SIZE_DESCRIPTION_FORMAT,
                        VideoSaveOptions.Dimensions(VideoSaveOptions.ScaledWidth(width, height, target), target)))
                : new EditorChoice<SaveSize>(
                    size, "Original", string.Format(CultureInfo.CurrentCulture, ORIGINAL_SIZE_DESCRIPTION_FORMAT, VideoSaveOptions.Dimensions(width, height))));
        }

        _sizeChoices = choices;
        OnPropertyChanged(nameof(SizeChoices));
        OnPropertyChanged(nameof(ShowSizeChoices));
        SelectedSize = choices[0];
    }

    private static string DescribeOptions(VideoSaveOptions options)
    {
        List<string> parts = [];
        if (options.Shape != SaveShape.Original)
        {
            parts.Add(_shapeChoices.First(choice => choice.Value == options.Shape).Label);
        }

        if (options.Quality != SaveQuality.Balanced && !options.IsGif)
        {
            parts.Add(string.Format(CultureInfo.CurrentCulture, QUALITY_SUMMARY_FORMAT, _qualityChoices.First(choice => choice.Value == options.Quality).Label));
        }

        if (VideoSaveOptions.HeightOf(options.Size) is { } height)
        {
            parts.Add(string.Format(CultureInfo.CurrentCulture, SIZE_SUMMARY_FORMAT, string.Create(CultureInfo.InvariantCulture, $"{height}p")));
        }

        if (options.WithoutSound)
        {
            parts.Add(WITHOUT_SOUND_SUMMARY);
        }

        if (options.FillFrame)
        {
            parts.Add(FILL_FRAME_SUMMARY);
        }

        return string.Join(OPTION_JOINER, parts);
    }

    private void RaiseSaveOptionsChanged()
    {
        OnPropertyChanged(nameof(SaveOptions));
        OnPropertyChanged(nameof(EstimatedSizeText));
        OnPropertyChanged(nameof(SaveOptionsToolTip));
        OnPropertyChanged(nameof(HasCustomSaveOptions));
        OnPropertyChanged(nameof(CanSave));
        OnPropertyChanged(nameof(SaveToolTip));
        SaveCommand.NotifyCanExecuteChanged();
        RaiseShapePreviewChanged();
    }

    partial void OnSelectedQualityChanged(EditorChoice<SaveQuality> value)
    {
        // A list clearing its selection must not leave the save without a quality.
        if (value == null)
        {
            SelectedQuality = _qualityChoices[1];
            return;
        }

        RaiseSaveOptionsChanged();
    }

    partial void OnSelectedSizeChanged(EditorChoice<SaveSize> value)
    {
        if (value == null)
        {
            SelectedSize = _sizeChoices[0];
            return;
        }

        RaiseSaveOptionsChanged();
    }

    partial void OnWithoutSoundChanged(bool value) => RaiseSaveOptionsChanged();

    partial void OnFillFrameChanged(bool value) => RaiseSaveOptionsChanged();

    partial void OnSelectedShapeChanged(EditorChoice<SaveShape> value)
    {
        if (value == null)
        {
            SelectedShape = _shapeChoices[0];
            return;
        }

        RaiseSaveOptionsChanged();
        RaiseSaveChoicesShown();
    }

    /// <summary>Which choices the options show follows what the video is made for, and whether it has clips.</summary>
    private void RaiseSaveChoicesShown()
    {
        OnPropertyChanged(nameof(IsVideoSource));
        OnPropertyChanged(nameof(ShowRecordingSaveNote));
        OnPropertyChanged(nameof(ShowQualityChoices));
        OnPropertyChanged(nameof(ShowSizeChoices));
        OnPropertyChanged(nameof(ShowWithoutSound));
        OnPropertyChanged(nameof(ShowFillFrame));
    }
}

/// <summary>One choice in the save options, as the list shows it: its name, and a line saying what it means.</summary>
internal abstract record EditorChoice(string Label, string Description)
{
    /// <summary>The value it stands for, for a list item that hands it to a command or a converter.</summary>
    public abstract object? Choice { get; }
}

/// <summary>One choice in the save options, with the value it stands for.</summary>
internal sealed record EditorChoice<T>(T Value, string Label, string Description) : EditorChoice(Label, Description)
{
    public override object? Choice => Value;
}
