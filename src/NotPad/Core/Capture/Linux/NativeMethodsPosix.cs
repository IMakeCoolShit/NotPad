using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace NotPad.Core.Capture.Linux;

/// <summary>
/// The two file-descriptor calls the PipeWire path needs, which .NET does not expose.
/// </summary>
/// <remarks>
/// The ScreenCast portal's PipeWire descriptor is owned by the D-Bus reply and closed with it, so it is
/// duplicated to keep it for the recording. <c>dup</c> does not copy close-on-exec, which is required: the
/// GStreamer child receives the descriptor number on its command line.
/// </remarks>
[SupportedOSPlatform("linux")]
internal static partial class NativeMethodsPosix
{
    /// <summary>The value a descriptor variable holds when it is not open.</summary>
    internal const int INVALID_DESCRIPTOR = -1;

    private const string LIB_C = "libc";

    /// <summary>Duplicates a descriptor, returning the lowest free number or -1.</summary>
    [LibraryImport(LIB_C, EntryPoint = "dup", SetLastError = true)]
    internal static partial int Dup(int fileDescriptor);

    /// <summary>Closes a descriptor. Its <c>int</c> result is an error code nothing here can act on.</summary>
    [LibraryImport(LIB_C, EntryPoint = "close", SetLastError = true)]
    internal static partial int Close(int fileDescriptor);

    /// <summary>Closes a descriptor if it is open, and leaves the caller's variable invalid.</summary>
    /// <remarks>
    /// Written as a helper because every teardown path in the screen cast code has to do this, and
    /// a leaked PipeWire descriptor keeps the compositor's screen-share indicator lit after the
    /// recording has stopped — visible, alarming, and entirely this application's fault.
    /// </remarks>
    internal static void CloseIfOpen(ref int fileDescriptor)
    {
        if (fileDescriptor == INVALID_DESCRIPTOR)
        {
            return;
        }

        var toClose = fileDescriptor;
        fileDescriptor = INVALID_DESCRIPTOR;

        _ = Close(toClose);
    }
}
