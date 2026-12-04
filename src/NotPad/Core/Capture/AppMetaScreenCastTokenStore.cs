using NotPad.Core.Data;

namespace NotPad.Core.Capture;

/// <summary>Keeps the ScreenCast restore token in the <c>app_meta</c> table.</summary>
/// <remarks>
/// Blocking on the async repository is safe: the only caller is a capture thread with no synchronisation
/// context, and <c>IScreenCapture</c> is synchronous throughout. Nothing throws: a lost token costs one extra
/// dialog, while a failed recording costs the bug being recorded.
/// </remarks>
internal sealed class AppMetaScreenCastTokenStore(IAppMetaRepository appMeta, ILogSink log) : IScreenCastTokenStore
{
    public string? Read()
    {
        try
        {
            var stored = appMeta.GetAsync(AppConstants.META_KEY_SCREENCAST_RESTORE_TOKEN).GetAwaiter().GetResult();

            return string.IsNullOrWhiteSpace(stored) ? null : stored;
        }
        catch (Exception ex) when (ex is DataStoreException or ObjectDisposedException or InvalidOperationException)
        {
            log.Warn(
                $"AppMetaScreenCastTokenStore - the stored screen cast token could not be read, the portal will ask "
                + $"the user again - {ex.GetType().Name}");
            return null;
        }
    }

    public void Write(string? token)
    {
        try
        {
            appMeta.SetAsync(AppConstants.META_KEY_SCREENCAST_RESTORE_TOKEN, token).GetAwaiter().GetResult();
        }
        catch (Exception ex) when (ex is DataStoreException or ObjectDisposedException or InvalidOperationException)
        {
            log.Warn(
                $"AppMetaScreenCastTokenStore - the screen cast token could not be stored, the portal will ask the "
                + $"user again next time - {ex.GetType().Name}");
        }
    }
}
