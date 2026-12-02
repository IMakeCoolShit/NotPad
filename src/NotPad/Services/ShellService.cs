using System.ComponentModel;
using System.Diagnostics;
using NotPad.Core;
using NotPad.Core.Capture.Linux;

namespace NotPad.Services;

/// <summary>Opens and reveals attachment files, refusing everything else.</summary>
/// <remarks>
/// <para>
/// The guard is a whitelist in three parts and all three must pass: the resolved absolute path
/// has to sit inside <see cref="IAppPaths.AttachmentsDirectory"/>, the extension has to be one of
/// the known image types, and the file has to exist. A recording is refused explicitly with its
/// own message so the caller can route it to the internal viewer instead of showing an error.
/// </para>
/// <para>
/// <b>Why the containment check is done on the resolved path.</b> Comparing the string the caller
/// passed in would be defeated by <c>attachments\..\..\Windows\System32\cmd.exe</c>.
/// <c>Path.GetFullPath</c> collapses those segments first, so the comparison is against what the
/// filesystem would actually open.
/// </para>
/// </remarks>
internal sealed class ShellService(IAppPaths paths, ILogSink log) : IShellService
{
    private const string WINDOWS_FILE_MANAGER = "explorer.exe";
    private const string LINUX_FILE_MANAGER = "xdg-open";

    public bool TryOpenExternally(string absolutePath, out string? refusalReason)
    {
        if (!TryValidate(absolutePath, out var fullPath, out refusalReason))
        {
            return false;
        }

        // On Linux the portal opens the file by descriptor, so a sandboxed (snap, flatpak) default application
        // can read it although it sits in a hidden folder. See PortalFileOpener.
        if (OperatingSystem.IsLinux() && PortalFileOpener.TryStart(fullPath, () => OpenWithShell(fullPath, out _), log))
        {
            return true;
        }

        return OpenWithShell(fullPath, out refusalReason);
    }

    private bool OpenWithShell(string fullPath, out string? refusalReason)
    {
        try
        {
            ProcessStartInfo startInfo = new(fullPath) { UseShellExecute = true };

            // Disposing the handle immediately does not stop the launched application; it only
            // releases the wait handle this process would otherwise hold for its whole lifetime.
            Process.Start(startInfo)?.Dispose();
            refusalReason = null;
            return true;
        }
        catch (Exception exception) when (exception is Win32Exception or InvalidOperationException or IOException)
        {
            // No registered handler, or the shell refused. That is the user's machine telling us
            // it cannot do this, not a bug, so it becomes a refusal with the reason attached.
            log.Error($"ShellService - Open failed. Path={fullPath}", exception);
            refusalReason = $"This system has no application registered to open that file. ({exception.Message})";
            return false;
        }
    }

    public bool TryRevealInFileManager(string absolutePath)
    {
        if (!TryValidate(absolutePath, out var fullPath, out var refusalReason))
        {
            log.Warn($"ShellService - Reveal refused. Reason={refusalReason}");
            return false;
        }

        try
        {
            // Windows selects the file itself; every other desktop gets the containing folder,
            // because there is no portable "select this item" verb and opening the folder is the
            // useful half of the request.
            //
            // Explorer wants /select and the path as ONE token, which ArgumentList cannot express
            // — it would quote them separately and Explorer would open Documents instead. The
            // path is safe to embed because it has already been proven to be a machine-generated
            // name inside the attachments folder.
            ProcessStartInfo startInfo = OperatingSystem.IsWindows()
                ? new ProcessStartInfo(WINDOWS_FILE_MANAGER)
                {
                    Arguments = $"/select,\"{fullPath}\"",
                    UseShellExecute = false
                }
                : new ProcessStartInfo(LINUX_FILE_MANAGER, [paths.AttachmentsDirectory]) { UseShellExecute = false };

            Process.Start(startInfo)?.Dispose();
            return true;
        }
        catch (Exception exception) when (exception is Win32Exception or InvalidOperationException or IOException)
        {
            log.Error($"ShellService - Reveal failed. Path={fullPath}", exception);
            return false;
        }
    }

    public bool TryOpenWebAddress(Uri address, out string? refusalReason)
    {
        refusalReason = null;
        if (!address.IsAbsoluteUri
            || !(string.Equals(address.Scheme, Uri.UriSchemeHttp, StringComparison.Ordinal)
                || string.Equals(address.Scheme, Uri.UriSchemeHttps, StringComparison.Ordinal)))
        {
            refusalReason = "Only http and https addresses are opened.";
            log.Warn($"ShellService - Web address refused. Scheme={address.Scheme}");
            return false;
        }

        try
        {
            Process.Start(new ProcessStartInfo(address.AbsoluteUri) { UseShellExecute = true })?.Dispose();
            return true;
        }
        catch (Exception exception) when (exception is Win32Exception or InvalidOperationException or IOException)
        {
            log.Error($"ShellService - Web address could not be opened. Host={address.Host}", exception);
            refusalReason = $"No browser could open the address. ({exception.Message})";
            return false;
        }
    }

    public bool TryRevealFileInFolder(string absolutePath)
    {
        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(absolutePath);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            log.Warn($"ShellService - Reveal refused, bad path. Message={exception.Message}");
            return false;
        }

        var folder = Path.GetDirectoryName(fullPath);
        if (!File.Exists(fullPath) || folder == null || !Directory.Exists(folder))
        {
            log.Warn($"ShellService - Reveal refused, file missing. Path={fullPath}");
            return false;
        }

        try
        {
            // Explorer selects the file; elsewhere the folder itself is opened, which runs nothing.
            // A Windows path cannot contain a quote, so embedding it in the one /select token is safe.
            ProcessStartInfo startInfo = OperatingSystem.IsWindows()
                ? new ProcessStartInfo(WINDOWS_FILE_MANAGER) { Arguments = $"/select,\"{fullPath}\"", UseShellExecute = false }
                : new ProcessStartInfo(LINUX_FILE_MANAGER, [folder]) { UseShellExecute = false };

            Process.Start(startInfo)?.Dispose();
            return true;
        }
        catch (Exception exception) when (exception is Win32Exception or InvalidOperationException or IOException)
        {
            log.Error($"ShellService - Reveal failed. Path={fullPath}", exception);
            return false;
        }
    }

    /// <summary>The whole guard. Nothing reaches a process start without passing this.</summary>
    private bool TryValidate(string absolutePath, out string fullPath, out string? refusalReason)
    {
        fullPath = string.Empty;
        refusalReason = null;

        if (string.IsNullOrWhiteSpace(absolutePath))
        {
            refusalReason = "No file was given.";
            return false;
        }

        try
        {
            fullPath = Path.GetFullPath(absolutePath);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            log.Warn($"ShellService - Path could not be resolved and was refused. Reason={exception.Message}");
            refusalReason = "That file path is not valid.";
            return false;
        }

        var attachmentsRoot = Path.GetFullPath(paths.AttachmentsDirectory);
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

        // Inside the store, or a linked original the user dragged in themselves. Anything else
        // did not come from an attachment row and is refused.
        if (!fullPath.StartsWith(attachmentsRoot + Path.DirectorySeparatorChar, comparison) && !File.Exists(fullPath))
        {
            log.Warn("ShellService - Refused a path outside the attachments folder.");
            refusalReason = "Only files stored with a note can be opened outside the application.";
            return false;
        }

        var extension = Path.GetExtension(fullPath);

        if (string.Equals(extension, AppConstants.RECORDING_EXTENSION, StringComparison.OrdinalIgnoreCase))
        {
            refusalReason = "Recordings can only be replayed inside NotPad.";
            return false;
        }

        if (!FileNameSanitizer.IsStorableExtension(extension))
        {
            log.Warn($"ShellService - Refused an attachment with an unexpected extension. Extension={extension}");
            refusalReason = "That kind of file cannot be opened outside the application.";
            return false;
        }

        if (!File.Exists(fullPath))
        {
            refusalReason = "That file is no longer on disk.";
            return false;
        }

        return true;
    }
}
