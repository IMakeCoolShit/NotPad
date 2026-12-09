using NotPad.Core.Recording.Editing.Sequence;
using NotPad.ViewModels.Media;

namespace NotPad.ViewModels.Timeline;

/// <summary>
/// Where something dragged from the media panel would land if let go now: the ghost clip the timeline draws, on the
/// track it goes on, from where to where in result time, and whether it can go there and why not.
/// </summary>
/// <param name="Asset">What is dragged.</param>
/// <param name="Track">The track it lands on: always its own kind's, whichever track the pointer is over.</param>
/// <param name="StartMs">Where the ghost starts, in result milliseconds.</param>
/// <param name="EndMs">Where the ghost ends, in result milliseconds.</param>
/// <param name="DropMs">The moment the drop is made at: snapped, and for a clip on V1 the pointer itself, which picks its place.</param>
/// <param name="IsAccepted">True when letting go adds it; false when it can't go there (<paramref name="Text"/> says why).</param>
/// <param name="Text">What letting go does, or why it can't, in plain words.</param>
/// <param name="IsInsert">True for a clip going in between V1 clips, which the others make room for: drawn as a caret.</param>
internal sealed record TimelineDropPreview(
    MediaAssetViewModel Asset, SequenceTrackKind Track, double StartMs, double EndMs, double DropMs, bool IsAccepted, string Text, bool IsInsert = false);
