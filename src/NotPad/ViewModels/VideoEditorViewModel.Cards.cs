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
    private const string ADD_TITLE_CARD_TIP = "Open with a card of big words over the first seconds";
    private const string ADD_END_CARD_TIP = "Close with a card of big words over the last seconds";

    /// <summary>How long a card's words take to rise into place, and away again.</summary>
    private const long CARD_MOTION_MS = 600;

    /// <summary>How new words look: a caption on a dark box, or a headline with a second line on a panel.</summary>
    private static readonly IReadOnlyList<EditorChoice<CaptionCard>> _captionStyles =
    [
        new(CaptionCard.None, "Caption", "Words on a dark box, like subtitles"),
        new(CaptionCard.Headline, "Headline", "Big bold words with a smaller line under them, on a panel with a coloured bar"),
    ];

    private static readonly IReadOnlyList<EditorChoice<CaptionCard>> _cardStyles =
    [
        new(CaptionCard.Solid, "Plain", "Big words on a dark background"),
        new(CaptionCard.Blurred, "Blurred", "Big words over the picture, blurred and darkened"),
    ];

    /// <summary>How new words look: a caption, or a headline with a second line.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsNewHeadline))]
    public partial EditorChoice<CaptionCard> NewCaptionStyle { get; set; } = _captionStyles[0];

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
    public partial string SelectedCaptionSubtitle { get; set; } = string.Empty;

    public IReadOnlyList<EditorChoice<CaptionCard>> CardStyleChoices => _cardStyles;

    public bool IsSelectedCard => SelectedCaption?.IsCard == true;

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
            NewCardSubtitle);
        if (Apply(atEnd ? ADD_END_CARD_TITLE : ADD_TITLE_CARD_TITLE, current => current.WithLooks(current.Looks.WithCaption(caption))))
        {
            NewCaptionText = string.Empty;
            NewCardSubtitle = string.Empty;
            PictureMode = PictureEditMode.None;
            SelectedLookId = caption.Id;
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

    private static string CardStyleLabel(CaptionCard card) => _cardStyles.FirstOrDefault(choice => choice.Value == card)?.Label ?? string.Empty;

    private void RaiseCardsChanged()
    {
        OnPropertyChanged(nameof(IsSelectedCard));
        OnPropertyChanged(nameof(SelectedCaptionHasSubtitle));
        AddTitleCardCommand.NotifyCanExecuteChanged();
        AddEndCardCommand.NotifyCanExecuteChanged();
    }
}
