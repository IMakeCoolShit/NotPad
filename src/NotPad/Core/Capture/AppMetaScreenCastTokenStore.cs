using NotPad.Core.Data;

namespace NotPad.Core.Capture;

/// <summary>Keeps the ScreenCast restore token in the <c>app_meta</c> table.</summary>
/// <remarks>
/// <para>
/// <b>It blocks on the repository's asynchronous methods, and that is safe here.</b> The only
/// caller is a capture backend running on a thread-affine capture thread — a plain
/// <c>Thread</c> or a pool thread, never the dispatcher — so there is no synchronisation context
/// for the continuation to deadlock against. The alternative, an async token store, would be
/// awaited synchronously at the same call site because <c>IScreenCapture</c> is synchronous all
/// the way down.
/// </para>
/// <para>
/// <b>Nothing here throws.</b> A token is a convenience: losing it costs the user one extra
/// screen-share dialog, and failing a recording because a key/value read failed would cost them
/// the bug they were trying to record. Both directions log and carry on.
/// </para>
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
