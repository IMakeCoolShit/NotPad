using NotPad.Core;
using NotPad.Core.Data;
using NotPad.Models;

namespace NotPad.Services;

/// <summary>The one owner of <see cref="NotesPreferences"/>: the quick-note box, Settings and the shell all go through it.</summary>
/// <remarks>
/// The single writer, so no caller can overwrite fields it does not know about: each change is applied to the
/// live instance under a gate and persisted whole. A failed save is logged and kept in memory, and lists are
/// trimmed to their caps on every update.
/// </remarks>
internal sealed class NotesPreferencesStore(IAppMetaRepository appMeta, ILogSink log) : IDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private NotesPreferences _current = new();
    private bool _loaded;

    /// <summary>The live preferences; defaults until <see cref="LoadAsync"/>. Read it freely, change it only through <see cref="UpdateAsync"/>.</summary>
    public NotesPreferences Current => _current;

    /// <summary>Raised after every <see cref="UpdateAsync"/>, on the caller's thread.</summary>
    public event EventHandler? Changed;

    /// <summary>
    /// Reads the stored preferences once; later calls do nothing. A failure is logged and the defaults kept, and the
    /// next call (or update) reads again.
    /// </summary>
    public async Task LoadAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await TryLoadAsync(cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Applies <paramref name="change"/>, trims the lists and saves. A save failure is logged; the change is kept. While
    /// the stored preferences cannot be read, the change is kept for this session only: saving it would overwrite them
    /// with the defaults.
    /// </summary>
    public async Task UpdateAsync(Action<NotesPreferences> change, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var loaded = await TryLoadAsync(cancellationToken);
            change(_current);
            Trim(_current);
            if (loaded)
            {
                await appMeta.SetJsonAsync(AppConstants.META_KEY_NOTES_PREFERENCES, _current, cancellationToken);
            }
        }
        catch (Exception exception) when (exception is DataStoreException or InvalidOperationException)
        {
            log.Warn($"NotesPreferencesStore - preferences not saved, kept for this session - Error={exception.GetType().Name}");
        }
        finally
        {
            _gate.Release();
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void Dispose() => _gate.Dispose();

    /// <summary>Reads the stored preferences unless already read. False when they could not be read. Call under the gate.</summary>
    private async Task<bool> TryLoadAsync(CancellationToken cancellationToken)
    {
        if (_loaded)
        {
            return true;
        }

        try
        {
            var stored = await appMeta.GetJsonAsync<NotesPreferences>(AppConstants.META_KEY_NOTES_PREFERENCES, cancellationToken);
            if (stored != null)
            {
                // JSON may hold an explicit null for a list; the rest of the app relies on them being there.
                stored.RecentTargets ??= [];
                stored.BoxPlacements ??= [];
                Trim(stored);
                _current = stored;
            }

            // Only after a successful read: a failed one must not let the defaults be saved over the stored preferences.
            _loaded = true;
            return true;
        }
        catch (DataStoreException exception)
        {
            log.Warn($"NotesPreferencesStore - preferences not read, using the defaults - Failure={exception.Failure}");
            return false;
        }
    }

    private static void Trim(NotesPreferences preferences)
    {
        TrimTo(preferences.RecentTargets, AppConstants.QUICK_CAPTURE_MAX_RECENT_TARGETS);
        TrimTo(preferences.BoxPlacements, AppConstants.MAX_QUICK_CAPTURE_PLACEMENTS);
    }

    private static void TrimTo<T>(List<T> items, int cap)
    {
        if (items.Count > cap)
        {
            items.RemoveRange(cap, items.Count - cap);
        }
    }
}
