using NotPad.Core;
using NotPad.Core.Data;
using NotPad.Models;

namespace NotPad.Services;

/// <summary>The one owner of <see cref="NotesPreferences"/>: the quick-note box, Settings and the shell all go through it.</summary>
/// <remarks>
/// <para>
/// One writer, so there are no lost updates: before this, the box wrote a fresh object holding only its target and
/// would have wiped every other field. Each change is applied to the live instance under a gate and then persisted
/// whole.
/// </para>
/// <para>
/// A preference that cannot be saved is logged and kept in memory for the session; a preference is never worth an
/// error dialog. Lists are trimmed to their caps on every update, so a bug in a caller cannot grow the JSON without
/// bound.
/// </para>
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

    /// <summary>Reads the stored preferences once; later calls do nothing. A failure is logged and the defaults kept.</summary>
    public async Task LoadAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (_loaded)
            {
                return;
            }

            _loaded = true;
            var stored = await appMeta.GetJsonAsync<NotesPreferences>(AppConstants.META_KEY_NOTES_PREFERENCES, cancellationToken);
            if (stored != null)
            {
                // JSON may hold an explicit null for a list; the rest of the app relies on them being there.
                stored.RecentTargets ??= [];
                stored.BoxPlacements ??= [];
                Trim(stored);
                _current = stored;
            }
        }
        catch (DataStoreException exception)
        {
            log.Warn($"NotesPreferencesStore - preferences not read, using the defaults - Failure={exception.Failure}");
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Applies <paramref name="change"/>, trims the lists and saves. A save failure is logged; the change is kept.</summary>
    public async Task UpdateAsync(Action<NotesPreferences> change, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            change(_current);
            Trim(_current);
            await appMeta.SetJsonAsync(AppConstants.META_KEY_NOTES_PREFERENCES, _current, cancellationToken);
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
