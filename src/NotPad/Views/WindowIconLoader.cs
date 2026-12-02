using Avalonia.Controls;
using Avalonia.Platform;

namespace NotPad.Views;

/// <summary>Loads the generated window icon, tolerating its absence.</summary>
/// <remarks>
/// <para>
/// The icon is produced by <c>tools/IconGen</c> during the build, which means a source tree that
/// has not run it yet has no icon at all. Referencing the asset from XAML would turn that into an
/// exception the moment a window is constructed — a missing decoration taking down the whole
/// application. Probing for it first keeps a freshly cloned tree runnable.
/// </para>
/// </remarks>
internal static class WindowIconLoader
{
    private const string ICON_URI = "avares://NotPad/Assets/notpad.png";

    /// <summary>Sets the window icon if the generated asset is embedded in this build.</summary>
    public static void Apply(Window window)
    {
        if (Load() is { } icon)
        {
            window.Icon = icon;
        }
    }

    /// <summary>The application icon, also used by the tray; null when the generated asset is not in this build.</summary>
    public static WindowIcon? Load()
    {
        Uri uri = new(ICON_URI);

        if (!AssetLoader.Exists(uri))
        {
            return null;
        }

        using var stream = AssetLoader.Open(uri);
        return new WindowIcon(stream);
    }
}
