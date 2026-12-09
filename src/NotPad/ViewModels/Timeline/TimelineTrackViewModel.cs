using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using NotPad.Core.Recording.Editing.Sequence;

namespace NotPad.ViewModels.Timeline;

/// <summary>
/// One track of the timeline (V3 Text, V2 Effects &amp; drawings, V1 Video, A1 Recording sound, A2 Music, A3
/// Voice-over): its header's name and buttons, its rows, and its clips as the latest layout has them.
/// </summary>
/// <remarks>
/// The six tracks are made once and always shown, even empty, each with a hint saying what goes there. A locked track's
/// clips cannot be selected, dragged or deleted; locking is for this session only, not part of the edit.
/// </remarks>
internal sealed partial class TimelineTrackViewModel(SequenceTrackKind kind) : ObservableObject
{
    private const string TEXT_SHORT_NAME = "V3";
    private const string EFFECTS_SHORT_NAME = "V2";
    private const string VIDEO_SHORT_NAME = "V1";
    private const string SOUND_SHORT_NAME = "A1";
    private const string MUSIC_SHORT_NAME = "A2";
    private const string VOICE_SHORT_NAME = "A3";
    private const string TEXT_NAME = "Text";
    private const string EFFECTS_NAME = "Effects & drawings";
    private const string VIDEO_NAME = "Video";
    private const string SOUND_NAME = "Recording sound";
    private const string MUSIC_NAME = "Music";
    private const string VOICE_NAME = "Voice-over";
    private const string EFFECTS_LABEL = "Effects";
    private const string SOUND_LABEL = "Sound";
    private const string TEXT_HINT = "Drag text here, or press + on a style in Text";
    private const string EFFECTS_HINT = "Drag a blur, arrow, box or zoom here, or press + in Effects";
    private const string VIDEO_HINT = "Your recording and the clips you add play here, one after another";
    private const string SOUND_HINT = "The recording's own sound plays here, under its picture";
    private const string MUSIC_HINT = "Drag music here from Audio, or press + on Music file to put it under the whole video";
    private const string VOICE_HINT = "Drag a voice-over here, or record your voice in Audio";
    private const string LOCK_TIP_FORMAT = "Lock the {0} track, so its clips can't be changed by mistake";
    private const string UNLOCK_TIP_FORMAT = "Unlock the {0} track";
    private const string HIDE_TIP_FORMAT = "Hide the {0} track in the preview and the saved video";
    private const string SHOW_TIP_FORMAT = "Show the {0} track again";
    private const string MUTE_TIP_FORMAT = "Mute the {0} track in the preview and the saved video";
    private const string UNMUTE_TIP_FORMAT = "Unmute the {0} track";
    private const string NO_HIDE_TIP = "The main video track can't be hidden: the video would go black";

    private IReadOnlyList<TimelineClipViewModel> _clips = [];
    private int _rows = 1;
    private bool _isSilenced;

    /// <summary>Raised when the eye or mute is pressed: the timeline hides or mutes the track as an undo step.</summary>
    internal event EventHandler<bool>? SilenceRequested;

    /// <summary>Which track it is.</summary>
    public SequenceTrackKind Kind => kind;

    /// <summary>"V3", "V2", "V1", "A1", "A2" or "A3".</summary>
    public string ShortName => kind switch
    {
        SequenceTrackKind.Text => TEXT_SHORT_NAME,
        SequenceTrackKind.Effects => EFFECTS_SHORT_NAME,
        SequenceTrackKind.Video => VIDEO_SHORT_NAME,
        SequenceTrackKind.RecordingSound => SOUND_SHORT_NAME,
        SequenceTrackKind.Music => MUSIC_SHORT_NAME,
        _ => VOICE_SHORT_NAME
    };

    /// <summary>"Text", "Effects &amp; drawings", "Video", "Recording sound", "Music" or "Voice-over".</summary>
    public string Name => NameOf(kind);

    /// <summary>The name as the header shows it, short enough beside its buttons: "Effects" and "Sound" for the long two.</summary>
    public string Label => kind switch
    {
        SequenceTrackKind.Effects => EFFECTS_LABEL,
        SequenceTrackKind.RecordingSound => SOUND_LABEL,
        _ => Name
    };

    /// <summary>"Text", "Effects &amp; drawings", "Video", "Recording sound", "Music" or "Voice-over": the track <paramref name="track"/>'s name.</summary>
    internal static string NameOf(SequenceTrackKind track) => track switch
    {
        SequenceTrackKind.Text => TEXT_NAME,
        SequenceTrackKind.Effects => EFFECTS_NAME,
        SequenceTrackKind.Video => VIDEO_NAME,
        SequenceTrackKind.RecordingSound => SOUND_NAME,
        SequenceTrackKind.Music => MUSIC_NAME,
        _ => VOICE_NAME
    };

    /// <summary>What goes on the track, written faintly inside it while it is empty.</summary>
    public string EmptyHint => kind switch
    {
        SequenceTrackKind.Text => TEXT_HINT,
        SequenceTrackKind.Effects => EFFECTS_HINT,
        SequenceTrackKind.Video => VIDEO_HINT,
        SequenceTrackKind.RecordingSound => SOUND_HINT,
        SequenceTrackKind.Music => MUSIC_HINT,
        _ => VOICE_HINT
    };

    /// <summary>True for a track whose picture can be hidden: Text and Effects.</summary>
    public bool CanHide => kind is SequenceTrackKind.Text or SequenceTrackKind.Effects;

    /// <summary>True for a track whose sound can be muted: Recording sound, Music and Voice-over.</summary>
    public bool CanMute => kind is SequenceTrackKind.RecordingSound or SequenceTrackKind.Music or SequenceTrackKind.Voice;

    /// <summary>True for a sound track: drawn below the picture tracks.</summary>
    public bool IsSound => kind is SequenceTrackKind.RecordingSound or SequenceTrackKind.Music or SequenceTrackKind.Voice;

    /// <summary>True while its clips are locked against change.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LockToolTip))]
    public partial bool IsLocked { get; set; }

    /// <summary>How many rows it has: more than one when its clips overlap in time.</summary>
    public int Rows => _rows;

    /// <summary>Its clips, by row and then by start; the same objects as before for clips an edit left alone.</summary>
    public IReadOnlyList<TimelineClipViewModel> Clips => _clips;

    /// <summary>True while it has no clips, so its hint shows.</summary>
    public bool IsEmpty => _clips.Count == 0;

    public string LockToolTip => string.Format(CultureInfo.CurrentCulture, IsLocked ? UNLOCK_TIP_FORMAT : LOCK_TIP_FORMAT, Name);

    /// <summary>
    /// True while the track is hidden (Text, Effects) or muted (the sound tracks): left out of the preview and the saved
    /// video. Set by the eye or mute, which asks for it as an undo step; the edit has the last word.
    /// </summary>
    public bool IsSilenced
    {
        get => _isSilenced;
        set
        {
            if (value != _isSilenced && (CanHide || CanMute))
            {
                SilenceRequested?.Invoke(this, value);
            }

            // Refused, the toggle goes back to what the edit says.
            OnPropertyChanged();
        }
    }

    public string HideToolTip => !CanHide ? NO_HIDE_TIP
        : string.Format(CultureInfo.CurrentCulture, IsSilenced ? SHOW_TIP_FORMAT : HIDE_TIP_FORMAT, Name);

    public string MuteToolTip => string.Format(CultureInfo.CurrentCulture, IsSilenced ? UNMUTE_TIP_FORMAT : MUTE_TIP_FORMAT, Name);

    /// <summary>The edit hides or mutes the track, or no longer does: the eye or mute shows it.</summary>
    internal void ShowSilenced(bool silenced)
    {
        if (silenced == _isSilenced)
        {
            return;
        }

        _isSilenced = silenced;
        OnPropertyChanged(nameof(IsSilenced));
        OnPropertyChanged(nameof(HideToolTip));
        OnPropertyChanged(nameof(MuteToolTip));
    }

    /// <summary>The clip with <paramref name="id"/> (its first stretch, for a look in pieces), or null.</summary>
    public TimelineClipViewModel? Find(Guid id) => _clips.FirstOrDefault(clip => clip.Id == id);

    /// <summary>
    /// The layout's clips for this track: a clip with the same id and stretch as before keeps its object, updated, so a
    /// selection or a view bound to it carries on.
    /// </summary>
    internal void Update(IReadOnlyList<SequenceItem> items, int rows)
    {
        Dictionary<(Guid, int), TimelineClipViewModel> previous = [];
        foreach (var clip in _clips)
        {
            previous.TryAdd((clip.Id, clip.Fragment), clip);
        }

        List<TimelineClipViewModel> clips = [];
        foreach (var item in items)
        {
            if (previous.Remove((item.Id, item.Fragment), out var kept))
            {
                kept.Update(item);
                clips.Add(kept);
            }
            else
            {
                clips.Add(new TimelineClipViewModel(this, item));
            }
        }

        var countChanged = clips.Count != _clips.Count;
        _clips = clips;
        OnPropertyChanged(nameof(Clips));
        if (countChanged)
        {
            OnPropertyChanged(nameof(IsEmpty));
        }

        if (rows != _rows)
        {
            _rows = rows;
            OnPropertyChanged(nameof(Rows));
        }
    }
}
