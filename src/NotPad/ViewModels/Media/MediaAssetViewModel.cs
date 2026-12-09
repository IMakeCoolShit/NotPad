using System.Globalization;
using NotPad.Core.Recording.Editing.Sequence;

namespace NotPad.ViewModels.Media;

/// <summary>One tile in the media panel: what it adds, what it is called, and the track it goes on.</summary>
/// <param name="Kind">What it adds.</param>
/// <param name="Name">What the tile says.</param>
/// <param name="Description">A line more about it, for its tooltip.</param>
/// <param name="Payload">The clip (<see cref="ClipChoiceItem"/>), caption style (<c>CaptionCard</c>) or <c>TransitionKind</c> it adds; null otherwise.</param>
/// <param name="Target">The track it can be dropped on.</param>
/// <param name="AddToolTip">What its "+" does.</param>
internal sealed record MediaAssetViewModel(
    MediaAssetKind Kind, string Name, string Description, object? Payload, SequenceTrackKind Target, string AddToolTip)
{
    private const string ADD_NAME_FORMAT = "Add {0}";

    /// <summary>True for a caption style, whose tile shows sample words drawn in it rather than an icon.</summary>
    public bool HasStyleSample => Kind == MediaAssetKind.TextStyle;

    /// <summary>"Add Lower third": the "+" button's accessible name.</summary>
    public string AddName => string.Format(CultureInfo.CurrentCulture, ADD_NAME_FORMAT, Name);
}
