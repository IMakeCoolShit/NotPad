using Avalonia;
using Avalonia.Styling;
using Avalonia.Threading;
using NotPad.Core;
using NotPad.Core.Data;

namespace NotPad.Services;

/// <summary>
/// Owns the application's light/dark choice: reads it at startup, applies it live, and persists it. The
/// whole palette lives in theme dictionaries in AppStyles.axaml, so a single
/// <see cref="Application.RequestedThemeVariant"/> assignment repaints every window and the editor.
/// </summary>
internal sealed class ThemeController(IAppMetaRepository appMeta, ILogSink log)
{
    private const string DARK = "Dark";
    private const string LIGHT = "Light";

    /// <summary>The variant currently applied. Dark until <see cref="InitialiseAsync"/> reads the stored value.</summary>
    public ThemeVariant Current { get; private set; } = ThemeVariant.Dark;

    /// <summary>Reads the persisted variant (default Dark) and applies it before the first window paints.</summary>
    public async Task InitialiseAsync(CancellationToken cancellationToken = default)
    {
        var stored = await appMeta.GetAsync(AppConstants.META_KEY_THEME_VARIANT, cancellationToken);
        Current = string.Equals(stored, LIGHT, StringComparison.OrdinalIgnoreCase) ? ThemeVariant.Light : ThemeVariant.Dark;
        Apply(Current);
    }

    /// <summary>Applies a variant immediately and persists the choice.</summary>
    public async Task SetAsync(ThemeVariant variant, CancellationToken cancellationToken = default)
    {
        Current = variant;
        Apply(variant);

        try
        {
            await appMeta.SetAsync(AppConstants.META_KEY_THEME_VARIANT, variant == ThemeVariant.Light ? LIGHT : DARK, cancellationToken);
        }
        catch (Exception exception) when (exception is DataStoreException or InvalidOperationException)
        {
            // A momentary store failure must not undo the visible switch; the next change carries it.
            log.Warn($"Theme - could not persist the theme choice. Reason={exception.Message}");
        }
    }

    private static void Apply(ThemeVariant variant)
    {
        void Set()
        {
            if (Application.Current != null)
            {
                Application.Current.RequestedThemeVariant = variant;
            }
        }

        if (Dispatcher.UIThread.CheckAccess())
        {
            Set();
        }
        else
        {
            Dispatcher.UIThread.Post(Set);
        }
    }
}
