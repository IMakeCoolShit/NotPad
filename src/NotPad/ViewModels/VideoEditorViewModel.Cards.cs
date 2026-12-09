using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using NotPad.Core.Recording.Editing;

namespace NotPad.ViewModels;

/// <summary>
/// Title and end cards in the Text tab: big words filling the picture for the first or last few seconds of the result,
/// on a plain dark background or the picture blurred. A card is words like any other, so it is clicked on the picture to
/// change, listed in Changes with an × of its own, and undone like any other edit.
/// </summary>
internal sealed partial class VideoEditorViewModel
{
    internal const string ADD_TITLE_CARD_TITLE = "Add title card";
    internal const string ADD_END_CARD_TITLE = "Add end card";
    internal const string DEFAULT_TITLE_CARD_TEXT = "Your title";
    internal const string DEFAULT_END_CARD_TEXT = "Thanks for watching";
    private const string CARD_CHANGE_TITLE_FORMAT = "Card “{0}”";
    private const string HEADLINE_CHANGE_TITLE_FORMAT = "Headline “{0}”";
    private const string STYLED_CHANGE_TITLE_FORMAT = "{0} “{1}”";
    private const string SELECTED_CARD_TITLE = "Title or end card";
    internal const string OUTLINE_ON_TITLE = "Outline text";
    internal const string OUTLINE_OFF_TITLE = "Remove text outline";
    internal const string SHADOW_ON_TITLE = "Shadow under text";
    internal const string SHADOW_OFF_TITLE = "Remove text shadow";
    private const string SECOND_LINE_PLACEHOLDER = "Second line (optional)";
    private const string ROLE_PLACEHOLDER = "What they do, like Founder of NotPad (optional)";
    private const string NAME_PLACEHOLDER = "Their name, like Alex Morgan";
    private const string NEW_CAPTION_PLACEHOLDER = "Type the words to show";
    private const string ADD_TITLE_CARD_TIP = "Open with a card of big words over the first seconds";
    private const string ADD_END_CARD_TIP = "Close with a card of big words over the last seconds";

    /// <summary>How long a card's words take to rise into place, and away again.</summary>
    private const long CARD_MOTION_MS = 600;

    /// <summary>How new words look: a caption on a dark box, or a headline with a second line on a panel.</summary>
    private static readonly IReadOnlyList<EditorChoice<CaptionCard>> _captionStyles =
    [
        new(CaptionCard.None, "Caption", "Words on a dark box"),
        new(CaptionCard.Headline, "Headline", "Big bold words with a smaller line under them, on a panel with a coloured bar"),
        new(CaptionCard.LowerThird, "Lower third", "Someone's name with what they do under it, low on the left, as on TV"),
        new(CaptionCard.Subtitle, "Subtitle", "Outlined words low across the picture, like film subtitles; long ones take two lines"),
        new(CaptionCard.Statement, "Big statement", "Huge outlined words across the middle, for the one thing to remember"),
        new(CaptionCard.Label, "Label", "A small coloured tag in capitals, such as NEW or STEP 2"),
    ];

    /// <summary>The colours words can take; on a styled caption, its bar and panels.</summary>
    private static readonly IReadOnlyList<EditorChoice<CaptionColor>> _captionColors =
    [
        new(CaptionColor.White, "White", "White words, with the editor's blue bars"),
        new(CaptionColor.Yellow, "Yellow", "Yellow: stands out on almost anything"),
        new(CaptionColor.Blue, "Blue", "Blue"),
        new(CaptionColor.Green, "Green", "Green"),
        new(CaptionColor.Pink, "Pink", "Pink"),
    ];

    /// <summary>The letterings words can be set in.</summary>
    private static readonly IReadOnlyList<EditorChoice<CaptionFont>> _captionFonts =
    [
        new(CaptionFont.Clean, "Clean", "Plain bold letters, clear at any size"),
        new(CaptionFont.Poster, "Poster", "Heavy, tall letters, like a poster or a video thumbnail"),
        new(CaptionFont.Classic, "Classic", "Bold letters with serifs, like a magazine title"),
        new(CaptionFont.Typewriter, "Typewriter", "Every letter the same width, like code on a screen"),
        new(CaptionFont.Friendly, "Friendly", "Soft, rounded letters"),
    ];

    private static readonly IReadOnlyList<EditorChoice<CaptionCard>> _cardStyles =
    [
        new(CaptionCard.Solid, "Plain", "Big words on a dark background"),
        new(CaptionCard.Blurred, "Blurred", "Big words over the picture, blurred and darkened"),
    ];

    /// <summary>How new words look: a caption, or a headline with a second line.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsNewHeadline), nameof(NewStyleHasSecondLine), nameof(NewCaptionPlaceholder), nameof(NewSecondLinePlaceholder))]
    public partial EditorChoice<CaptionCard> NewCaptionStyle { get; set; } = _captionStyles[0];

    /// <summary>The colour new words take.</summary>
    [ObservableProperty]
    public partial EditorChoice<CaptionColor> NewCaptionColor { get; set; } = _captionColors[0];

    /// <summary>New words outlined with a shadow instead of on a box (on a styled caption, a shadow under its panels).</summary>
    [ObservableProperty]
    public partial bool NewCaptionOutlined { get; set; }

    public IReadOnlyList<EditorChoice<CaptionColor>> CaptionColorChoices => _captionColors;

    /// <summary>The lettering new words (and cards) are set in.</summary>
    [ObservableProperty]
    public partial EditorChoice<CaptionFont> NewCaptionFont { get; set; } = _captionFonts[0];

    public IReadOnlyList<EditorChoice<CaptionFont>> CaptionFontChoices => _captionFonts;

    /// <summary>The selected words' lettering as a choice; picking another sets them in it, one undo step.</summary>
    public EditorChoice<CaptionFont>? SelectedCaptionFontChoice
    {
        get => SelectedCaption is { } caption ? _captionFonts.First(choice => choice.Value == caption.Font) : null;
        set
        {
            if (value != null)
            {
                SetCaptionFont(value.Value);
            }
        }
    }

    /// <summary>The selected words' colour as a choice; picking another recolours them, one undo step.</summary>
    public EditorChoice<CaptionColor>? SelectedCaptionColorChoice
    {
        get => SelectedCaption is { } caption ? _captionColors.First(choice => choice.Value == caption.Color) : null;
        set
        {
            if (value != null)
            {
                SetCaptionColor(value.Value);
            }
        }
    }

    /// <summary>
    /// The selected words' Outline box: plain words with a dark edge round every letter instead of on a box. One undo
    /// step; the shadow stays as it was.
    /// </summary>
    public bool SelectedCaptionOutlined
    {
        get => SelectedCaption?.Outlined == true;
        set
        {
            if (CanOutlineSelectedCaption && SelectedCaption is { } caption && caption.Outlined != value)
            {
                Apply(value ? OUTLINE_ON_TITLE : OUTLINE_OFF_TITLE, edits => edits.WithLooks(edits.Looks.WithCaption(caption with { Outlined = value, Shadow = caption.CastsShadow })));
            }

            // A refused change (a style without an outline, or saving) must put the box back as it was.
            OnPropertyChanged(nameof(SelectedCaptionOutlined));
        }
    }

    /// <summary>The selected words' Shadow box: a soft shadow under the words or their panels. One undo step.</summary>
    public bool SelectedCaptionShadow
    {
        get => SelectedCaption?.CastsShadow == true;
        set
        {
            if (CanShadowSelectedCaption && SelectedCaption is { } caption && caption.CastsShadow != value)
            {
                Apply(value ? SHADOW_ON_TITLE : SHADOW_OFF_TITLE, edits => edits.WithLooks(edits.Looks.WithCaption(caption with { Shadow = value })));
            }

            OnPropertyChanged(nameof(SelectedCaptionShadow));
        }
    }

    /// <summary>Outline is offered for plain words; the other styles have their own panels or outlines.</summary>
    public bool CanOutlineSelectedCaption => !IsSaving && SelectedCaption is { CanOutline: true };

    /// <summary>Shadow is offered for every caption but a title or end card, which fills the picture.</summary>
    public bool CanShadowSelectedCaption => !IsSaving && SelectedCaption is { IsCard: false };

    /// <summary>True when the style chosen for new words has a second line to type.</summary>
    public bool NewStyleHasSecondLine => new Caption(Guid.Empty, string.Empty, default, default, default, Card: NewCaptionStyle.Value).HasSubtitle;

    /// <summary>What the words box asks for: a name for a lower third, else the words.</summary>
    public string NewCaptionPlaceholder => NewCaptionStyle.Value == CaptionCard.LowerThird ? NAME_PLACEHOLDER : NEW_CAPTION_PLACEHOLDER;

    public string NewSecondLinePlaceholder => NewCaptionStyle.Value == CaptionCard.LowerThird ? ROLE_PLACEHOLDER : SECOND_LINE_PLACEHOLDER;

    /// <summary>A new headline's smaller second line, or empty.</summary>
    [ObservableProperty]
    public partial string NewCaptionSubtitle { get; set; } = string.Empty;

    public IReadOnlyList<EditorChoice<CaptionCard>> CaptionStyleChoices => _captionStyles;

    public bool IsNewHeadline => NewCaptionStyle.Value == CaptionCard.Headline;

    /// <summary>True when the selected words have a second line to change: a card or a headline.</summary>
    public bool SelectedCaptionHasSubtitle => SelectedCaption?.HasSubtitle == true;

    /// <summary>What is behind a new card's words.</summary>
    [ObservableProperty]
    public partial EditorChoice<CaptionCard> NewCardStyle { get; set; } = _cardStyles[0];

    /// <summary>A new card's smaller second line, or empty.</summary>
    [ObservableProperty]
    public partial string NewCardSubtitle { get; set; } = string.Empty;

    /// <summary>The selected card's second line as being typed; applied with Update or Enter, with its words.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(UpdateCaptionTextCommand))]
    [NotifyPropertyChangedFor(nameof(HasUnshownCaptionText))]
    public partial string SelectedCaptionSubtitle { get; set; } = string.Empty;

    public IReadOnlyList<EditorChoice<CaptionCard>> CardStyleChoices => _cardStyles;

    public bool IsSelectedCard => SelectedCaption?.IsCard == true;

    /// <summary>What the selected words are, to head their card: "Card", "Lower third", "Caption"…</summary>
    public string SelectedCaptionTitle => SelectedCaption is not { } caption ? string.Empty
        : caption.IsCard ? SELECTED_CARD_TITLE
        : _captionStyles.FirstOrDefault(choice => choice.Value == caption.Card)?.Label ?? _captionStyles[0].Label;

    public string AddTitleCardToolTip => ADD_TITLE_CARD_TIP;

    public string AddEndCardToolTip => ADD_END_CARD_TIP;

    /// <summary>A card over the first seconds of the result, with the words typed (or a placeholder to change).</summary>
    [RelayCommand(CanExecute = nameof(CanAddCard))]
    private void AddTitleCard() => AddCard(atEnd: false);

    /// <summary>A card over the last seconds of the result, with the words typed (or a placeholder to change).</summary>
    [RelayCommand(CanExecute = nameof(CanAddCard))]
    private void AddEndCard() => AddCard(atEnd: true);

    private bool CanAddCard() => !IsSaving && Edits is { ResultDurationMs: > 0 };

    private void AddCard(bool atEnd)
    {
        if (Edits is not { ResultDurationMs: > 0 } edits)
        {
            return;
        }

        var caption = new Caption(
            Guid.NewGuid(),
            PictureLooks.CleanCaption(NewCaptionText) is { Length: > 0 } typed ? typed : atEnd ? DEFAULT_END_CARD_TEXT : DEFAULT_TITLE_CARD_TEXT,
            CaptionPlacement.Middle,
            CaptionSize.Large,
            CardShown(edits, atEnd),
            new LookMotion(LookAnimation.SlideUp, CARD_MOTION_MS),
            NewCardStyle.Value,
            NewCardSubtitle,
            Font: NewCaptionFont.Value);
        if (Apply(atEnd ? ADD_END_CARD_TITLE : ADD_TITLE_CARD_TITLE, current => current.WithLooks(current.Looks.WithCaption(caption))))
        {
            NewCaptionText = string.Empty;
            NewCardSubtitle = string.Empty;
            PictureMode = PictureEditMode.None;
            SelectedLookId = caption.Id;

            // The playhead goes to the card, once it has risen into place, so the picture shows what was just added.
            JumpTo(Math.Min(caption.Shown.StartMs + CARD_MOTION_MS, caption.Shown.EndMs - 1));
        }
    }

    /// <summary>The first or last <see cref="PictureLooks.CARD_MS"/> of the result (all of a shorter one), in source time.</summary>
    internal static TimeRange CardShown(EditDecisionList edits, bool atEnd)
    {
        var length = Math.Min(PictureLooks.CARD_MS, edits.ResultDurationMs);
        var startMs = edits.ToSourceMs(atEnd ? edits.ResultDurationMs - length : 0);
        var endMs = atEnd ? edits.ToSourceMs(edits.ResultDurationMs) : edits.ToSourceMs(length);
        return new TimeRange(startMs, Math.Max(startMs + 1, endMs));
    }

    private static string CardChangeTitle(Caption caption) => string.Format(CultureInfo.CurrentCulture, CARD_CHANGE_TITLE_FORMAT, caption.Text);

    private static string HeadlineChangeTitle(Caption caption) => string.Format(CultureInfo.CurrentCulture, HEADLINE_CHANGE_TITLE_FORMAT, caption.Text);

    /// <summary>"Lower third “Alex”": a styled caption by its style's name.</summary>
    private static string StyledChangeTitle(Caption caption) => string.Format(
        CultureInfo.CurrentCulture, STYLED_CHANGE_TITLE_FORMAT, _captionStyles.First(choice => choice.Value == caption.Card).Label, caption.Text);

    private static string CardStyleLabel(CaptionCard card) => _cardStyles.FirstOrDefault(choice => choice.Value == card)?.Label ?? string.Empty;

    private void RaiseCardsChanged()
    {
        OnPropertyChanged(nameof(IsSelectedCard));
        OnPropertyChanged(nameof(SelectedCaptionHasSubtitle));
        OnPropertyChanged(nameof(SelectedCaptionTitle));
        AddTitleCardCommand.NotifyCanExecuteChanged();
        AddEndCardCommand.NotifyCanExecuteChanged();
    }
}
