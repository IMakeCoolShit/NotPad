using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using NotPad.Converters;
using NotPad.Core.Recording.Editing;

namespace NotPad.ViewModels;

/// <summary>One join between kept parts, as the Effects page lists it: where it is and how the result passes through it.</summary>
/// <param name="AtMs">The start of the part after the join, in source time.</param>
/// <param name="Label">"Join 1 at 0:12.0 · Crossfade".</param>
internal sealed record EditorJoin(long AtMs, string Label);

/// <summary>
/// The Effects page: how long the whole-video fades take, transitions at the joins (an MP4 only), and how words and
/// drawings come on and go off. Each is one undo step and shows in Changes.
/// </summary>
internal sealed partial class VideoEditorViewModel
{
    internal const string FADE_LENGTH_TITLE = "Fade length";
    internal const string TRANSITION_TITLE_FORMAT = "{0} at a join";
    internal const string TRANSITION_LENGTH_TITLE = "Transition length";
    internal const string ALL_TRANSITIONS_TITLE_FORMAT = "{0} at every join";
    internal const string ANIMATE_TITLE = "Animated";
    private const string JOIN_LABEL_FORMAT = "Join {0} at {1} · {2}";
    private const string TRANSITION_DETAIL_FORMAT = "at {0} · {1}";
    private const string REMOVE_TRANSITION_TIP = "Make this join a plain cut again";
    private const string NO_JOINS_TEXT = "There are no joins yet. Press Split on the Edit page, or delete a part from the middle, to make one.";
    private const string RECORDING_JOINS_TEXT = "Transitions need a video (MP4). A screen recording is joined with plain cuts.";
    private const string JOINS_TEXT = "Pick a join, then how the picture passes through it.";
    private const string ANIMATE_SELECTED_TEXT = "The selected words or drawing.";
    private const string ANIMATE_ALL_TEXT = "All words and drawings. Click one on the picture to animate just that one.";
    private const string ANIMATE_NOTHING_TEXT = "Add words (Text) or a drawing (Picture) first.";
    private const double MS_PER_SECOND = 1_000;
    private const int POSE_STEPS = 32;

    private static readonly IReadOnlyList<EditorChoice<TransitionKind>> _transitionChoices =
    [
        new(TransitionKind.None, "Cut", "Straight from one part to the next"),
        new(TransitionKind.Crossfade, "Crossfade", "The one picture melts into the next"),
        new(TransitionKind.DipToBlack, "Dip to black", "Down to black, then up on the next part"),
        new(TransitionKind.Slide, "Slide", "The next part slides in from the right"),
    ];

    private static readonly IReadOnlyList<EditorChoice<LookAnimation>> _animationChoices =
    [
        new(LookAnimation.None, "None", "On and off at once"),
        new(LookAnimation.Fade, "Fade", "Fades in and out"),
        new(LookAnimation.SlideUp, "Slide up", "Rises into place, sinks away"),
        new(LookAnimation.Pop, "Pop", "Grows into place, shrinks away"),
    ];

    private IReadOnlyList<EditorJoin> _joins = [];

    /// <summary>The join the transition buttons act on.</summary>
    [ObservableProperty]
    public partial EditorJoin? SelectedJoin { get; set; }

    /// <summary>How long a transition made from the page lasts, in seconds.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TransitionLengthText))]
    public partial double TransitionSeconds { get; set; } = JoinTransition.DEFAULT_MS / MS_PER_SECOND;

    /// <summary>How long an animation made from the page takes at each end, in seconds.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AnimationLengthText))]
    public partial double AnimationSeconds { get; set; } = LookMotion.DEFAULT_MS / MS_PER_SECOND;

    public IReadOnlyList<EditorChoice<TransitionKind>> TransitionChoices => _transitionChoices;

    public IReadOnlyList<EditorChoice<LookAnimation>> AnimationChoices => _animationChoices;

    /// <summary>The joins, in order, with what each does.</summary>
    public IReadOnlyList<EditorJoin> Joins => _joins;

    /// <summary>True when there is a join to put a transition on, in a video that can have one.</summary>
    public bool CanUseTransitions => !IsSaving && IsVideoSource && _joins.Count > 0;

    /// <summary>What the transitions section says: how to use it, or why it cannot be.</summary>
    public string TransitionsHelpText => !IsVideoSource ? RECORDING_JOINS_TEXT : _joins.Count == 0 ? NO_JOINS_TEXT : JOINS_TEXT;

    public string TransitionLengthText => string.Format(CultureInfo.CurrentCulture, SECONDS_FORMAT, TransitionSeconds);

    public string AnimationLengthText => string.Format(CultureInfo.CurrentCulture, SECONDS_FORMAT, AnimationSeconds);

    /// <summary>How long the whole-video fades take, in seconds; one undo step per drag.</summary>
    public double FadeSeconds
    {
        get => (Edits?.Looks.FadeMs ?? PictureLooks.FADE_MS) / MS_PER_SECOND;
        set
        {
            var ms = (long)Math.Round(value * MS_PER_SECOND);
            if (Edits is { } edits && ms != edits.Looks.FadeMs)
            {
                Apply(FADE_LENGTH_TITLE, current => current.WithLooks(current.Looks.WithFadeLength(ms)), mergeWithLast: true);
            }
        }
    }

    public string FadeLengthText => string.Format(CultureInfo.CurrentCulture, SECONDS_FORMAT, FadeSeconds);

    /// <summary>True when there are words or drawings to animate.</summary>
    public bool CanAnimate => !IsSaving && Edits is { } edits && (edits.Looks.Captions.Count > 0 || edits.Looks.Marks.Count > 0);

    /// <summary>What the animation buttons act on.</summary>
    public string AnimationTargetText =>
        !CanAnimate ? ANIMATE_NOTHING_TEXT : SelectedCaption != null || SelectedMark != null ? ANIMATE_SELECTED_TEXT : ANIMATE_ALL_TEXT;

    /// <summary>Puts <paramref name="kind"/> on the selected join (Cut takes a transition away).</summary>
    [RelayCommand(CanExecute = nameof(CanUseTransitions))]
    private void SetTransition(TransitionKind kind)
    {
        if (SelectedJoin is not { } join)
        {
            return;
        }

        var length = (long)Math.Round(TransitionSeconds * MS_PER_SECOND);
        var title = string.Format(CultureInfo.CurrentCulture, TRANSITION_TITLE_FORMAT, ChoiceLabel(kind));
        Apply(title, edits => edits.WithTransition(join.AtMs, kind, length));
    }

    /// <summary>Puts <paramref name="kind"/> on every join.</summary>
    [RelayCommand(CanExecute = nameof(CanUseTransitions))]
    private void SetAllTransitions(TransitionKind kind)
    {
        var length = (long)Math.Round(TransitionSeconds * MS_PER_SECOND);
        var title = string.Format(CultureInfo.CurrentCulture, ALL_TRANSITIONS_TITLE_FORMAT, ChoiceLabel(kind));
        Apply(title, edits => edits.WithTransitionEverywhere(kind, length));
    }

    /// <summary>Animates the selected words or drawing, or all of them with none selected.</summary>
    [RelayCommand(CanExecute = nameof(CanAnimate))]
    private void Animate(LookAnimation kind)
    {
        var motion = kind == LookAnimation.None ? LookMotion.None : new LookMotion(kind, (long)Math.Round(AnimationSeconds * MS_PER_SECOND));
        var only = SelectedLookId;
        Apply(ANIMATE_TITLE, edits =>
        {
            var looks = edits.Looks;
            foreach (var caption in looks.Captions.Where(caption => only == null || caption.Id == only))
            {
                looks = looks.WithCaption(caption with { Motion = motion });
            }

            foreach (var mark in looks.Marks.Where(mark => only == null || mark.Id == only))
            {
                looks = looks.WithMark(mark with { Motion = motion });
            }

            return edits.WithLooks(looks);
        });
    }

    /// <summary>
    /// How much of the picture shows at <paramref name="sourceMs"/> for a dip to black: down to black over the last of
    /// the part before the join, up again over the first of the part after. 1 away from a dip.
    /// </summary>
    internal static double DipLevelAt(EditDecisionList edits, long sourceMs)
    {
        for (var index = 1; index < edits.Runs.Count; index++)
        {
            if (edits.TransitionAt(edits.Runs[index].StartMs) is not { Kind: TransitionKind.DipToBlack } dip)
            {
                continue;
            }

            var (before, after) = (edits.Runs[index - 1], edits.Runs[index]);
            var reach = dip.LengthMs * edits.SpeedAt(sourceMs);
            if (sourceMs >= before.EndMs - reach && sourceMs < before.EndMs)
            {
                return Math.Clamp((before.EndMs - sourceMs) / (double)reach, 0, 1);
            }

            if (sourceMs >= after.StartMs && sourceMs < after.StartMs + reach)
            {
                return Math.Clamp((sourceMs - after.StartMs) / (double)reach, 0, 1);
            }
        }

        return 1;
    }

    /// <summary>
    /// True when the preview draws over the picture: something done to it, a dip to black at a join, or the picture
    /// shown in another shape.
    /// </summary>
    private bool PaintsPicture(EditDecisionList edits) =>
        !edits.Looks.IsEmpty || edits.Transitions.Any(transition => transition.Kind == TransitionKind.DipToBlack) || IsShapePreview;

    internal static string ChoiceLabel(TransitionKind kind) => _transitionChoices.First(choice => choice.Value == kind).Label;

    /// <summary>" · fades in and out" after a caption's or mark's words in Changes; nothing when it is still.</summary>
    internal static string MotionSuffix(LookMotion motion) =>
        motion.IsNone ? string.Empty : " · " + _animationChoices.First(choice => choice.Value == motion.Kind).Description.ToLowerInvariant();

    /// <summary>The transitions as Changes lists them.</summary>
    private static IEnumerable<EditorChange> ToTransitionChanges(EditDecisionList edits)
    {
        foreach (var transition in edits.Transitions)
        {
            yield return new EditorChange(
                EditorChangeKind.Transition,
                transition.AtMs,
                transition.AtMs,
                ChoiceLabel(transition.Kind),
                string.Format(CultureInfo.CurrentCulture, TRANSITION_DETAIL_FORMAT, DurationConverter.FormatTenths(transition.AtMs), FormatLength(transition.LengthMs)),
                REMOVE_TRANSITION_TIP);
        }
    }

    /// <summary>Takes back a transition from Changes, or returns false when it is not one.</summary>
    private bool RemoveTransitionChange(EditorChange change)
    {
        if (change.Kind != EditorChangeKind.Transition)
        {
            return false;
        }

        Apply(Removing(change.Title), edits => edits.WithTransition(change.StartMs, TransitionKind.None, 0));
        return true;
    }

    /// <summary>True while the joins are listed again after an edit, so a change of <see cref="SelectedJoin"/> then is not a pick.</summary>
    internal bool IsRefreshingJoins { get; private set; }

    /// <summary>The Effects page follows the edit: its joins, fade length and what can be animated.</summary>
    private void RaiseEffectsChanged()
    {
        var previous = SelectedJoin?.AtMs;
        _joins = Edits is { } edits
            ? [.. edits.JoinPoints.Select((atMs, index) => new EditorJoin(
                atMs,
                string.Format(
                    CultureInfo.CurrentCulture,
                    JOIN_LABEL_FORMAT,
                    index + 1,
                    DurationConverter.FormatTenths(atMs),
                    ChoiceLabel(edits.TransitionAt(atMs)?.Kind ?? TransitionKind.None))))]
            : [];
        OnPropertyChanged(nameof(Joins));

        // The list's own pick after an edit (the same join relabelled, or the first one) is not the user's: the timeline
        // must not select that cut and swap the Inspector to its transition.
        IsRefreshingJoins = true;
        try
        {
            SelectedJoin = _joins.FirstOrDefault(join => join.AtMs == previous) ?? _joins.FirstOrDefault();
        }
        finally
        {
            IsRefreshingJoins = false;
        }

        OnPropertyChanged(nameof(CanUseTransitions));
        OnPropertyChanged(nameof(TransitionsHelpText));
        OnPropertyChanged(nameof(FadeSeconds));
        OnPropertyChanged(nameof(FadeLengthText));
        OnPropertyChanged(nameof(CanAnimate));
        OnPropertyChanged(nameof(AnimationTargetText));
        SetTransitionCommand.NotifyCanExecuteChanged();
        SetAllTransitionsCommand.NotifyCanExecuteChanged();
        AnimateCommand.NotifyCanExecuteChanged();
    }
}
