using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace NotPad.Core.Storage;

/// <summary>Creates a second name for an existing file on the same volume, costing no space.</summary>
/// <remarks>
/// Used to hand an attachment to the clipboard under its display name without duplicating its
/// bytes: the link and the stored file are one file with two names, and deleting the link later
/// leaves the store untouched. Returns false rather than throwing so the caller can fall back to
/// a copy on filesystems that cannot link.
/// </remarks>
internal static partial class HardLink
{
    public static bool TryCreate(string existingPath, string linkPath)
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                return CreateHardLinkW(linkPath, existingPath, IntPtr.Zero);
            }

            if (OperatingSystem.IsLinux())
            {
                return link(existingPath, linkPath) == 0;
            }
        }
        catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException)
        {
            // No native linking available here; the caller copies instead.
        }

        return false;
    }

    [SupportedOSPlatform("windows")]
    [LibraryImport("kernel32.dll", EntryPoint = "CreateHardLinkW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CreateHardLinkW(string lpFileName, string lpExistingFileName, IntPtr lpSecurityAttributes);

    [SupportedOSPlatform("linux")]
    [LibraryImport("libc", EntryPoint = "link", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static partial int link(string oldpath, string newpath);
}
