using System.ComponentModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using NotPad.Core.Recording.Editing.Sequence;
using NotPad.ViewModels.Timeline;

namespace NotPad.ViewModels.Inspector;

/// <summary>
/// The properties of what is selected on the timeline (a part, its sound, a caption, an effect, a cut's transition,
/// the music, a voice-over or a frame's aim), or of the whole project when nothing is: which it is, its title, the
/// tabs it offers and the one showing. The pages bind to the editor's own members through <see cref="Editor"/>.
/// </summary>
/// <remarks>The tab last shown is remembered for each kind of thing, so selecting another caption keeps its page.</remarks>
internal sealed partial class InspectorViewModel : ObservableObject, IDisposable
{
    private const string TITLE_FORMAT = "{0} · {1} · {2}";
    private const string PROJECT_TITLE = "Project";
    private const string VIDEO_CLIP_NAME = "Video clip";
    private const string SOUND_CLIP_NAME = "Sound";
    private const string TEXT_NAME = "Text";
    private const string HIDDEN_NAME = "Hidden area";
    private const string DRAWING_NAME = "Drawing";
    private const string ZOOM_NAME = "Zoom";
    private const string TRANSITION_NAME = "Transition";
    private const string MUSIC_NAME = "Music";
    private const string VOICE_NAME = "Voice-over";
    private const string FRAME_NAME = "Frame keyframe";
    private const string NO_TRANSITION_TEXT = "Cut";

    private static readonly EditorChoice<InspectorTab> _videoTab = new(InspectorTab.Video, "Video", "The picture: its name, where it comes from and how long it plays");
    private static readonly EditorChoice<InspectorTab> _audioTab = new(InspectorTab.Audio, "Audio", "Volume, fades and the sound's clean-up");
    private static readonly EditorChoice<InspectorTab> _speedTab = new(InspectorTab.Speed, "Speed", "How fast it plays");
    private static readonly EditorChoice<InspectorTab> _textTab = new(InspectorTab.Text, "Text", "The words, their style, font, colour and place");
    private static readonly EditorChoice<InspectorTab> _animationTab = new(InspectorTab.Animation, "Animation", "How it comes in and goes out");
    private static readonly EditorChoice<InspectorTab> _timingTab = new(InspectorTab.Timing, "Timing", "When it starts and how long it shows");
    private static readonly EditorChoice<InspectorTab> _effectTab = new(InspectorTab.Effect, "Effect", "How it looks");
    private static readonly EditorChoice<InspectorTab> _transitionTab = new(InspectorTab.Transition, "Transition", "How one part turns into the next, and for how long");
    private static readonly EditorChoice<InspectorTab> _frameTab = new(InspectorTab.Frame, "Frame", "Where the phone or square frame looks from here");

    private readonly VideoEditorViewModel _editor;
    private readonly TimelineViewModel _timeline;
    private readonly Dictionary<InspectorSubject, InspectorTab> _remembered = [];
    private bool _disposed;

    public InspectorViewModel(VideoEditorViewModel editor, TimelineViewModel timeline)
    {
        _editor = editor;
        _timeline = timeline;
        Tabs = TabsFor(InspectorSubject.Project);
        SelectedTab = Tabs[0].Value;
        timeline.PropertyChanged += OnTimelineChanged;
        timeline.LayoutChanged += OnLayoutChanged;
        timeline.InspectorRequested += OnInspectorRequested;
    }

    /// <summary>What it shows the properties of.</summary>
    public InspectorSubject Subject { get; private set; }

    /// <summary>"Video clip · Demo · 0:04.2", or "Project" when nothing is selected.</summary>
    public string Title { get; private set; } = PROJECT_TITLE;

    /// <summary>The pages for <see cref="Subject"/>, the first one shown to start with.</summary>
    public IReadOnlyList<EditorChoice<InspectorTab>> Tabs { get; private set; }

    /// <summary>The page showing; remembered for each kind of subject.</summary>
    [ObservableProperty]
    public partial InspectorTab SelectedTab { get; set; }

    /// <summary>True while it is open as a drawer on a narrow window.</summary>
    [ObservableProperty]
    public partial bool IsOpenOnNarrow { get; set; }

    /// <summary>The editor its pages bind to.</summary>
    public VideoEditorViewModel Editor => _editor;

    public TimelineViewModel Timeline => _timeline;

    /// <summary>True when there is something selected to remove.</summary>
    public bool CanRemove => Subject != InspectorSubject.Project;

    /// <summary>The pages a subject of <paramref name="subject"/> offers, the first one shown to start with.</summary>
    public static IReadOnlyList<EditorChoice<InspectorTab>> TabsFor(InspectorSubject subject) => subject switch
    {
        InspectorSubject.Project => [_videoTab, _audioTab],
        InspectorSubject.VideoClip => [_videoTab, _audioTab, _speedTab],
        InspectorSubject.SoundClip or InspectorSubject.Music => [_audioTab],
        InspectorSubject.Text => [_textTab, _animationTab, _timingTab],
        InspectorSubject.HiddenArea or InspectorSubject.Zoom => [_effectTab, _timingTab],
        InspectorSubject.Drawing => [_effectTab, _animationTab, _timingTab],
        InspectorSubject.Transition => [_transitionTab],
        InspectorSubject.Voice => [_audioTab, _timingTab],
        _ => [_frameTab]
    };

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _timeline.PropertyChanged -= OnTimelineChanged;
        _timeline.LayoutChanged -= OnLayoutChanged;
        _timeline.InspectorRequested -= OnInspectorRequested;
    }

    /// <summary>The × in its header: lets go of the selection, so it shows the project, and closes the drawer.</summary>
    [RelayCommand]
    private void Close()
    {
        _timeline.Select(null);
        IsOpenOnNarrow = false;
    }

    /// <summary>Takes what it shows away, as Delete on the timeline does.</summary>
    [RelayCommand(CanExecute = nameof(CanRemove))]
    private void Remove()
    {
        if (_timeline.DeleteCommand.CanExecute(null))
        {
            _timeline.DeleteCommand.Execute(null);
        }
    }

    partial void OnSelectedTabChanged(InspectorTab value)
    {
        if (Tabs.Any(tab => tab.Value == value))
        {
            _remembered[Subject] = value;
        }
    }

    private void OnTimelineChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(TimelineViewModel.SelectedClip) or nameof(TimelineViewModel.SelectedCut) or nameof(TimelineViewModel.SelectedKeyframeId))
        {
            Refresh();
        }
    }

    private void OnLayoutChanged(object? sender, EventArgs e) => Refresh();

    private void OnInspectorRequested(object? sender, EventArgs e) => IsOpenOnNarrow = true;

    /// <summary>The subject, title and tabs worked out again from the timeline's selection.</summary>
    private void Refresh()
    {
        var subject = SubjectOf(_timeline);
        var title = TitleOf(subject);
        if (title != Title)
        {
            Title = title;
            OnPropertyChanged(nameof(Title));
        }

        if (subject == Subject)
        {
            return;
        }

        Subject = subject;
        Tabs = TabsFor(subject);
        OnPropertyChanged(nameof(Subject));
        OnPropertyChanged(nameof(Tabs));
        OnPropertyChanged(nameof(CanRemove));
        RemoveCommand.NotifyCanExecuteChanged();
        SelectedTab = _remembered.TryGetValue(subject, out var remembered) ? remembered : Tabs[0].Value;
    }

    /// <summary>What the timeline's selection makes the Inspector show.</summary>
    internal static InspectorSubject SubjectOf(TimelineViewModel timeline)
    {
        if (timeline.SelectedClip is { } clip)
        {
            return clip.Item.Track switch
            {
                SequenceTrackKind.Video => InspectorSubject.VideoClip,
                SequenceTrackKind.RecordingSound => InspectorSubject.SoundClip,
                SequenceTrackKind.Text => InspectorSubject.Text,
                SequenceTrackKind.Music => InspectorSubject.Music,
                SequenceTrackKind.Voice => InspectorSubject.Voice,
                _ => clip.Item.Kind switch
                {
                    SequenceItemKind.HiddenArea => InspectorSubject.HiddenArea,
                    SequenceItemKind.Zoom => InspectorSubject.Zoom,
                    _ => InspectorSubject.Drawing
                }
            };
        }

        return timeline.SelectedCut != null ? InspectorSubject.Transition
            : timeline.SelectedKeyframeId != null ? InspectorSubject.FrameKeyframe
            : InspectorSubject.Project;
    }

    private string TitleOf(InspectorSubject subject)
    {
        if (_timeline.SelectedClip is { } clip)
        {
            return string.Format(CultureInfo.CurrentCulture, TITLE_FORMAT, NameOf(subject), clip.Label, VideoEditorViewModel.FormatLength((long)clip.LengthMs));
        }

        if (_timeline.SelectedCut is { } cut)
        {
            var kind = cut.Transition is { } transition ? _editor.TransitionChoices.FirstOrDefault(choice => choice.Value == transition.Kind)?.Label : null;
            return string.Format(
                CultureInfo.CurrentCulture, TITLE_FORMAT, TRANSITION_NAME, kind ?? NO_TRANSITION_TEXT, Converters.DurationConverter.FormatTenths(cut.AtResultMs));
        }

        return subject == InspectorSubject.FrameKeyframe ? FRAME_NAME : PROJECT_TITLE;
    }

    private static string NameOf(InspectorSubject subject) => subject switch
    {
        InspectorSubject.VideoClip => VIDEO_CLIP_NAME,
        InspectorSubject.SoundClip => SOUND_CLIP_NAME,
        InspectorSubject.Text => TEXT_NAME,
        InspectorSubject.HiddenArea => HIDDEN_NAME,
        InspectorSubject.Drawing => DRAWING_NAME,
        InspectorSubject.Zoom => ZOOM_NAME,
        InspectorSubject.Transition => TRANSITION_NAME,
        InspectorSubject.Music => MUSIC_NAME,
        InspectorSubject.Voice => VOICE_NAME,
        InspectorSubject.FrameKeyframe => FRAME_NAME,
        _ => PROJECT_TITLE
    };
}
