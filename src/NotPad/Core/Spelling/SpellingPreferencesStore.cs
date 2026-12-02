using NotPad.Core.Data;
using NotPad.Core.Models;

namespace NotPad.Core.Spelling;

/// <summary>Reads and writes the global spell-check switch, stored as JSON under <c>app_meta</c>.</summary>
/// <remarks>
/// <para>
/// <b>Never fails the caller over a preference.</b> A missing row, or one that no longer parses, reads as
/// <see cref="SpellingPreferences.Default"/>; the next save replaces it.
/// </para>
/// </remarks>
internal sealed class SpellingPreferencesStore(IAppMetaRepository appMeta, ILogSink log)
{
    public async Task<SpellingPreferences> LoadAsync(CancellationToken cancellationToken = default)
    {
        var stored = await appMeta.GetJsonAsync<SpellingPreferences>(AppConstants.META_KEY_SPELLING_PREFERENCES, cancellationToken);
        if (stored == null)
        {
            log.Info("SpellingPreferencesStore - no readable preferences stored; using defaults");
            return SpellingPreferences.Default;
        }

        return stored;
    }

    public async Task SaveAsync(SpellingPreferences preferences, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(preferences);

        await appMeta.SetJsonAsync(AppConstants.META_KEY_SPELLING_PREFERENCES, preferences, cancellationToken);
        log.Info($"SpellingPreferencesStore - saved - Enabled={preferences.Enabled}");
    }
}
