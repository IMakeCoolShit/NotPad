using System.Text.Json.Serialization;

namespace NotPad.Models;

/// <summary>Where a window was, in screen pixels, so it can be put back there next time.</summary>
/// <remarks>
/// <para>
/// A plain class with settable properties because it is serialised into an <c>app_meta</c> row.
/// The repository returns null rather than throwing when stored JSON no longer parses, so a shape
/// change between builds degrades to the default placement instead of preventing startup.
/// </para>
/// <para>
/// <see cref="IsMaximized"/> is stored separately from the rectangle on purpose: a maximised
/// window reports the screen's bounds, and restoring those as a normal window produces something
/// that looks maximised but is not, and cannot be un-maximised.
/// </para>
/// <para>
/// It lives under <c>Models/</c> rather than <c>ViewModels/</c> because it is plain serialised
/// state with no observable properties and no commands, which is what that folder is
/// for. It cannot join <c>Core/Models/</c>: it is UI-layer
/// state, and <c>Core</c> is where the layering rule says the UI must not appear.
/// </para>
/// </remarks>
internal sealed class WindowBounds
{
    /// <summary>
    /// The largest screen coordinate a stored rectangle may carry, in either direction.
    /// </summary>
    /// <remarks>
    /// No real desktop spans thirty-two thousand pixels from the origin in any direction, so
    /// anything beyond this came from a tampered or corrupted <c>app_meta</c> row. It matters
    /// because the application has no settings surface: a window restored to X = -2000000000 is
    /// permanently off-screen with no in-app way back, and the user would have to edit the
    /// database by hand to recover it.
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
    /// <para>
    /// A monitor unplugged between runs leaves coordinates pointing at a screen that is not there,
    /// and a window restored onto it is invisible and unreachable. The caller falls back to the
    /// platform's own placement instead.
    /// </para>
    /// <para>
    /// <b>The origin and the finiteness of the size are both checked, not just the size.</b> An
    /// earlier version tested the width and the height alone, which let a tampered row place the
    /// window at an arbitrary coordinate, and let <c>Infinity</c> through — <c>NaN >= 320</c> is
    /// false so NaN was rejected by accident, but <c>Infinity >= 320</c> is true and reached
    /// <c>Window.Width</c>.
    /// </para>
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
