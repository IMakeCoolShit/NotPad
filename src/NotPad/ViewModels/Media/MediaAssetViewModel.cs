using System.Globalization;
using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using NotPad.Core.Recording.Editing.Sequence;
using NotPad.Core.Recording.Editing.Sound;

namespace NotPad.ViewModels.Media;

/// <summary>
/// One tile in the media panel: what it adds, what it is called, the track it goes on, and what its tile shows: a
/// picture of a clip, a style's sample words, a sound's waveform, or an icon.
/// </summary>
/// <param name="kind">What it adds.</param>
/// <param name="name">What the tile says.</param>
/// <param name="description">A line more about it, for its tooltip.</param>
/// <param name="payload">The clip (<see cref="ClipChoiceItem"/>), caption style (<c>CaptionCard</c>) or <c>TransitionKind</c> it adds; null otherwise.</param>
/// <param name="target">The track it can be dropped on.</param>
/// <param name="addToolTip">What its "+" does.</param>
internal sealed partial class MediaAssetViewModel(
    MediaAssetKind kind, string name, string description, object? payload, SequenceTrackKind target, string addToolTip) : ObservableObject
{
    private const string ADD_NAME_FORMAT = "Add {0}";

    /// <summary>What it adds.</summary>
    public MediaAssetKind Kind => kind;

    /// <summary>What the tile says.</summary>
    public string Name => name;

    /// <summary>A line more about it, for its tooltip.</summary>
    public string Description => description;

    /// <summary>The clip, caption style or transition it adds; null otherwise.</summary>
    public object? Payload => payload;

    /// <summary>The track it can be dropped on.</summary>
    public SequenceTrackKind Target => target;

    /// <summary>What its "+" does.</summary>
    public string AddToolTip => addToolTip;

    /// <summary>A picture of the clip it adds, once read; null until then, or for anything but a clip.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasThumbnail), nameof(ShowsIcon))]
    public partial Bitmap? Thumbnail { get; set; }

    /// <summary>The sound it adds, for its tile's waveform: the music in use on the music tile; null for a drawn sketch of one.</summary>
    [ObservableProperty]
    public partial AudioPeaks? Peaks { get; set; }

    /// <summary>True for a caption style, whose tile shows sample words drawn in it rather than an icon.</summary>
    public bool HasStyleSample => Kind == MediaAssetKind.TextStyle;

    /// <summary>True once the tile has a picture of its clip.</summary>
    public bool HasThumbnail => Thumbnail != null;

    /// <summary>True for music and voice tiles, which show a small waveform.</summary>
    public bool HasWaveform => Kind is MediaAssetKind.MusicFile or MediaAssetKind.VoiceFile or MediaAssetKind.RecordVoice;

    /// <summary>True for the music tile, whose waveform is in the music track's colour.</summary>
    public bool IsMusic => Kind == MediaAssetKind.MusicFile;

    /// <summary>True when the tile shows its icon: nothing better to show yet. Recording a voice keeps its microphone over the wave.</summary>
    public bool ShowsIcon => !HasStyleSample && !HasThumbnail && (!HasWaveform || Kind == MediaAssetKind.RecordVoice);

    /// <summary>"Add Lower third": the "+" button's accessible name.</summary>
    public string AddName => string.Format(CultureInfo.CurrentCulture, ADD_NAME_FORMAT, Name);
}
