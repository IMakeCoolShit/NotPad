using Microsoft.Win32.SafeHandles;
using Tmds.DBus.Protocol;

namespace NotPad.Core.Capture.Linux;

/// <summary>Opens a file in the user's default application through the desktop portal's <c>OpenURI.OpenFile</c>.</summary>
/// <remarks>
/// Not <c>xdg-open</c> first: attachments live in a hidden home folder that sandboxed apps (snap, flatpak)
/// cannot read, while <c>OpenFile</c> passes a descriptor through the document portal. <c>xdg-open</c> is the
/// fallback only when the portal is missing or cannot launch anything; a slow answer is not a failure, as the
/// portal may be showing an application chooser.
/// </remarks>
internal static class PortalFileOpener
{
    private const string OPEN_FILE_SIGNATURE = "sha{sv}";

    /// <summary>Starts opening <paramref name="fullPath"/> through the portal; false when there is no portal to ask.</summary>
    /// <param name="fullPath">An existing file, already validated by the caller.</param>
    /// <param name="fallback">Runs on a background thread when the portal took the request but could not open it.</param>
    /// <param name="log">The log.</param>
    internal static bool TryStart(string fullPath, Action fallback, ILogSink log)
    {
        var client = XdgPortalClient.TryConnect(log, out var reason);
        if (client == null)
        {
            log.Info($"PortalFileOpener - no portal, using xdg-open - Reason={reason}");
            return false;
        }

        SafeFileHandle file;
        try
        {
            file = File.OpenHandle(fullPath, FileMode.Open, FileAccess.Read);
        }
        catch (Exception exception) when (ExceptionFilters.IsFileAccessFailure(exception))
        {
            client.Dispose();
            log.Warn($"PortalFileOpener - file could not be opened for the portal - Path={fullPath} Error={exception.Message}");
            return false;
        }

        _ = Task.Run(() => OpenAsync(client, file, fullPath, fallback, log));
        return true;
    }

    private static async Task OpenAsync(XdgPortalClient client, SafeFileHandle file, string fullPath, Action fallback, ILogSink log)
    {
        using (client)
        using (file)
        {
            Dictionary<string, VariantValue> options = new(StringComparer.Ordinal)
            {
                [PortalNames.WRITABLE_OPTION] = VariantValue.Bool(false),
                [PortalNames.ASK_OPTION] = VariantValue.Bool(false)
            };

            PortalResponse response;
            try
            {
                response = await client.CallWithRequestAsync(
                    PortalNames.OPEN_URI_INTERFACE,
                    PortalNames.OPEN_FILE_METHOD,
                    OPEN_FILE_SIGNATURE,
                    (ref MessageWriter writer) =>
                    {
                        writer.WriteString(string.Empty);
                        writer.WriteHandle(file);
                    },
                    options,
                    CancellationToken.None);
            }
            catch (DBusExceptionBase exception)
            {
                // The portal refused the call itself (no OpenURI, a malformed request), so nothing was opened.
                log.Warn($"PortalFileOpener - portal refused OpenFile, using xdg-open - Path={fullPath} Error={exception.Message}");
                RunFallback(fallback, log);
                return;
            }
            catch (ScreenCaptureException exception)
            {
                // No answer in time, or the connection closed after the request was taken. The user may be looking
                // at an application chooser, so opening the file again behind it would be wrong.
                log.Warn($"PortalFileOpener - no answer from the portal - Path={fullPath} Error={exception.Message}");
                return;
            }

            if (response.IsSuccess || response.WasCancelled)
            {
                log.Info($"PortalFileOpener - done - Path={fullPath} Code={response.Code}");
                return;
            }

            log.Warn($"PortalFileOpener - portal could not open the file, using xdg-open - Path={fullPath} Code={response.Code}");
            RunFallback(fallback, log);
        }
    }

    private static void RunFallback(Action fallback, ILogSink log)
    {
        try
        {
            fallback();
        }
        catch (Exception exception)
        {
            // The last stop of a background task: nothing above it would see the exception.
            log.Error("PortalFileOpener - xdg-open fallback failed", exception);
        }
    }
}
