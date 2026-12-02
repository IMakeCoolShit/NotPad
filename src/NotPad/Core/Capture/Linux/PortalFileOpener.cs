using Microsoft.Win32.SafeHandles;
using Tmds.DBus.Protocol;

namespace NotPad.Core.Capture.Linux;

/// <summary>Opens a file in the user's default application through the desktop portal's <c>OpenURI.OpenFile</c>.</summary>
/// <remarks>
/// <para>
/// <b>Why not <c>xdg-open</c>.</b> Attachments live under <c>~/.local/share/notpad</c>, and a sandboxed default
/// application (Ubuntu's snap VLC, any flatpak) may not read hidden folders in the home directory: it got the path
/// and answered "Permission denied". <c>OpenFile</c> passes an open file descriptor instead, and the portal gives
/// the sandboxed application its own way in through the document portal, so the file opens wherever it lives.
/// </para>
/// <para>
/// <b>The fallback is <c>xdg-open</c>, taken only when the portal cannot do it:</b> no portal on the bus, a portal
/// without <c>OpenURI</c>, or a portal that reports it could not launch anything. A portal that is slow to answer
/// is not a failure. It may be showing the user an application chooser, and opening the file a second time behind
/// that chooser would be worse than waiting.
/// </para>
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
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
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
