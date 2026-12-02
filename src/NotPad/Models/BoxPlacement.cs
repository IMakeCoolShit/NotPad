namespace NotPad.Models;

/// <summary>Where the quick-note box was last left on one screen.</summary>
internal sealed class BoxPlacement
{
    /// <summary>Identifies the screen by its bounds, so a re-arranged desktop does not reuse a stale spot.</summary>
    public string ScreenKey { get; set; } = null!;

    /// <summary>Left edge in physical pixels.</summary>
    public int X { get; set; }

    /// <summary>Top edge in physical pixels.</summary>
    public int Y { get; set; }

    /// <summary>Width in device-independent pixels; the height follows the text.</summary>
    public double Width { get; set; }
}
