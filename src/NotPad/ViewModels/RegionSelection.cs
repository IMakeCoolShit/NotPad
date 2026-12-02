using NotPad.Core.Capture;

namespace NotPad.ViewModels;

/// <summary>What the capture overlay came back with: nothing, the whole screen, or a rectangle.</summary>
internal readonly record struct RegionSelection(bool Cancelled, CaptureRegion? Region)
{
    public static readonly RegionSelection CancelledSelection = new(true, null);

    public static readonly RegionSelection WholeScreen = new(false, null);
}
