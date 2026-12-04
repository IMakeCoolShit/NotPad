using System.Text.Json.Serialization;

namespace NotPad.Models;

/// <summary>Where a window was, in screen pixels, so it can be put back there next time.</summary>
/// <remarks>
/// Serialised into an <c>app_meta</c> row; unparsable JSON reads as null, so a shape change falls back to the
/// default placement. <see cref="IsMaximized"/> is stored apart from the rectangle because a maximised window
/// reports the screen's bounds, which would restore as a fake-maximised normal window.
/// </remarks>
internal sealed class WindowBounds
{
    /// <summary>
    /// The largest screen coordinate a stored rectangle may carry, in either direction.
    /// </summary>
    /// <remarks>
    /// Anything beyond this came from a corrupted or tampered row. There is no settings surface, so a window
    /// restored far off-screen would be unreachable without editing the database.
    /// </remarks>
    private const int MAX_SCREEN_COORDINATE = 32768;

    /// <summary>Smallest width a restored window may be given.</summary>
    private const double MIN_USABLE_WIDTH = 320d;

    /// <summary>Smallest height a restored window may be given.</summary>
    private const double MIN_USABLE_HEIGHT = 240d;

    public int X { get; set; }

    public int Y { get; set; }

    public double Width { get; set; }

    public double Height { get; set; }

    public bool IsMaximized { get; set; }

    /// <summary>False for anything that would place the window off-screen or give it no size.</summary>
    /// <remarks>
    /// A monitor unplugged between runs can leave coordinates on a screen that is not there; the caller then
    /// falls back to the platform's placement. The origin is range-checked and the size must be finite, since
    /// <c>Infinity >= 320</c> would otherwise pass.
    /// </remarks>
    [JsonIgnore]
    public bool IsUsable =>
        double.IsFinite(Width)
        && double.IsFinite(Height)
        && Width >= MIN_USABLE_WIDTH
        && Height >= MIN_USABLE_HEIGHT
        && X > -MAX_SCREEN_COORDINATE
        && X < MAX_SCREEN_COORDINATE
        && Y > -MAX_SCREEN_COORDINATE
        && Y < MAX_SCREEN_COORDINATE;
}
