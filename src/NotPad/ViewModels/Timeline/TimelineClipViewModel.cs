using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using NotPad.Core.Recording.Editing.Sequence;

namespace NotPad.ViewModels.Timeline;

/// <summary>
/// One clip on a track, in result time, as the timeline draws it: where it is, what it says, whether it is selected and
/// which of the usual handles (trim, move, fade, volume line) it offers.
/// </summary>
internal sealed partial class TimelineClipViewModel(TimelineTrackViewModel track, SequenceItem item) : ObservableObject
{
    private const string TOOL_TIP_FORMAT = "{0} · {1} · Double-click for properties";
    private const string MUSIC_TIP_SUFFIX = " · Music plays under the whole video, from the start, so it can't be moved or trimmed";
    private const string LOCKED_TIP_SUFFIX = " · Its track is locked";

    /// <summary>What the layout says about it; a new one each edit that changes it.</summary>
    public SequenceItem Item { get; private set; } = item;

    /// <summary>The part's, look's, voice's or music's id; a look in pieces has one clip per stretch, all with its id.</summary>
    public Guid Id => Item.Id;

    /// <summary>Which stretch of a look in pieces it is: 0 for anything else.</summary>
    public int Fragment => Item.Fragment;

    /// <summary>The track it is on.</summary>
    public TimelineTrackViewModel Track => track;

    public string Label => Item.Label;

    /// <summary>Where it starts, in result milliseconds.</summary>
    public double StartMs => Item.Result.StartMs;

    /// <summary>Where it ends, in result milliseconds.</summary>
    public double EndMs => Item.Result.EndMs;

    public double LengthMs => EndMs - StartMs;

    /// <summary>Which row of its track it sits in.</summary>
    public int Row => Item.Row;

    /// <summary>The part it is, for a clip on V1 or A1; null otherwise.</summary>
    public SequencePart? Part => Item.Part;

    /// <summary>True while it is the one selected: it is outlined and the Inspector shows it.</summary>
    [ObservableProperty]
    public partial bool IsSelected { get; set; }

    /// <summary>True when its ends can be dragged: everything but the music, which plays under the whole video.</summary>
    public bool CanTrim => Item.Track != SequenceTrackKind.Music;

    /// <summary>True when it can be dragged along: V1 parts (to play in another order), text, effects and voice-overs.</summary>
    public bool CanMove => Item.Track is SequenceTrackKind.Video or SequenceTrackKind.Text or SequenceTrackKind.Effects or SequenceTrackKind.Voice;

    /// <summary>True when a fade handle sits at its start: the first V1 clip (the video's fade in), any A1 clip, the music.</summary>
    public bool CanFadeIn => Item.Track switch
    {
        SequenceTrackKind.Video => track.Clips.Count > 0 && track.Clips[0] == this,
        SequenceTrackKind.RecordingSound or SequenceTrackKind.Music => true,
        _ => false
    };

    /// <summary>True when a fade handle sits at its end: the last V1 clip, any A1 clip, the music.</summary>
    public bool CanFadeOut => Item.Track switch
    {
        SequenceTrackKind.Video => track.Clips.Count > 0 && track.Clips[^1] == this,
        SequenceTrackKind.RecordingSound or SequenceTrackKind.Music => true,
        _ => false
    };

    public bool CanFade => CanFadeIn || CanFadeOut;

    /// <summary>True when a volume line can be dragged up and down on it: sound clips, the music and voice-overs.</summary>
    public bool HasVolumeLine => Item.Track is SequenceTrackKind.RecordingSound or SequenceTrackKind.Music or SequenceTrackKind.Voice;

    /// <summary>"Demo · 0:04.2 · Double-click for properties", with why it can't be changed when it can't.</summary>
    public string ToolTip =>
        string.Format(CultureInfo.CurrentCulture, TOOL_TIP_FORMAT, Label, VideoEditorViewModel.FormatLength((long)LengthMs))
        + (Item.Track == SequenceTrackKind.Music ? MUSIC_TIP_SUFFIX : string.Empty)
        + (track.IsLocked ? LOCKED_TIP_SUFFIX : string.Empty);

    /// <summary>The layout changed it (moved, longer, renamed): everything drawn from it is raised again.</summary>
    internal void Update(SequenceItem item)
    {
        if (item == Item)
        {
            return;
        }

        Item = item;
        OnPropertyChanged(string.Empty);
    }
}
