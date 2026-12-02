using System.Globalization;
using NotPad.Core;
using NotPad.Models;

namespace NotPad.Views;

/// <summary>A screen rectangle in physical pixels.</summary>
/// <remarks>A companion type of <see cref="QuickCapturePlacement"/>, kept in its file; plain numbers keep the maths testable.</remarks>
internal readonly record struct ScreenRect(int X, int Y, int Width, int Height)
{
    public bool Contains(int x, int y) => x >= X && x < X + Width && y >= Y && y < Y + Height;
}

/// <summary>Where the quick-note box appears: which screen, and where on it.</summary>
/// <remarks>
/// <para>
/// Pure arithmetic over plain numbers, so the rules are tested without a window. The box opens on the screen the user
/// is working on (the one under the mouse), at the spot it was last left there, and is always pulled fully inside the
/// working area, so a monitor that was unplugged or re-arranged can never leave it off-screen.
/// </para>
/// <para>
/// Positions are physical pixels; the width is in device-independent pixels, because that is what the window takes,
/// and is multiplied by the screen's scaling wherever it meets a position.
/// </para>
/// </remarks>
internal static class QuickCapturePlacement
{
    private const string SCREEN_KEY_FORMAT = "{0},{1},{2}x{3}";

    /// <summary>The stable name of a screen for the remembered placements: its bounds.</summary>
    public static string ScreenKey(ScreenRect bounds) =>
        string.Format(CultureInfo.InvariantCulture, SCREEN_KEY_FORMAT, bounds.X, bounds.Y, bounds.Width, bounds.Height);

    /// <summary>The index of the screen containing <paramref name="point"/>, or 0 (the primary, as the caller orders them).</summary>
    public static int ChooseScreen(IReadOnlyList<ScreenRect> workingAreas, IReadOnlyList<ScreenRect> bounds, (int X, int Y)? point)
    {
        if (point is { } at)
        {
            for (var i = 0; i < bounds.Count; i++)
            {
                if (bounds[i].Contains(at.X, at.Y))
                {
                    return i;
                }
            }

            for (var i = 0; i < workingAreas.Count; i++)
            {
                if (workingAreas[i].Contains(at.X, at.Y))
                {
                    return i;
                }
            }
        }

        return 0;
    }

    /// <summary>The box's top-left in physical pixels and its width in device-independent pixels.</summary>
    /// <param name="workingArea">The chosen screen's working area.</param>
    /// <param name="scaling">The chosen screen's scaling.</param>
    /// <param name="stored">Where the box was last left on this screen, or null.</param>
    /// <param name="width">The width to use when nothing is stored.</param>
    public static (int X, int Y, double Width) Place(ScreenRect workingArea, double scaling, BoxPlacement? stored, double width)
    {
        var scale = scaling > 0 ? scaling : 1d;
        var maxWidth = Math.Max(AppConstants.QUICK_CAPTURE_MIN_WIDTH, workingArea.Width / scale);
        var chosenWidth = Math.Clamp(stored is { Width: > 0 } remembered ? remembered.Width : width, AppConstants.QUICK_CAPTURE_MIN_WIDTH, maxWidth);
        var widthPx = (int)Math.Round(chosenWidth * scale);
        var heightPx = (int)Math.Round(AppConstants.QUICK_CAPTURE_MIN_HEIGHT * scale);

        int x;
        int y;
        if (stored == null)
        {
            // Centred, with the top a third of the way down the free space: where the eye already is, above the middle.
            x = workingArea.X + ((workingArea.Width - widthPx) / 2);
            y = workingArea.Y + ((workingArea.Height - heightPx) / 3);
        }
        else
        {
            x = stored.X;
            y = stored.Y;
        }

        x = Math.Clamp(x, workingArea.X, Math.Max(workingArea.X, workingArea.X + workingArea.Width - widthPx));
        y = Math.Clamp(y, workingArea.Y, Math.Max(workingArea.Y, workingArea.Y + workingArea.Height - heightPx));
        return (x, y, chosenWidth);
    }
}
