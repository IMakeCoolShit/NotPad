using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace NotPad.Core.Capture.Linux;

/// <summary>
/// The two file-descriptor calls the PipeWire path needs, which .NET does not expose.
/// </summary>
/// <remarks>
/// <para>
/// <b>Why <c>dup</c> at all.</b> The XDG ScreenCast portal hands back the PipeWire connection as a
/// unix file descriptor attached to the D-Bus reply. The D-Bus library owns that descriptor and
/// closes it when the reply message is disposed, which happens as soon as the reply has been
/// read. Duplicating it inside the reader is what turns a borrowed descriptor into one this
/// application owns for the length of the recording.
/// </para>
/// <para>
/// <b>The duplicate is deliberately inheritable.</b> <c>dup</c> never copies the close-on-exec
/// flag, so the new descriptor survives into a child process — which is exactly what is needed,
/// because the GStreamer pipeline that reads the stream is a child process and is told the
/// descriptor number on its command line. A descriptor with close-on-exec set would be closed by
/// <c>exec</c> and the child would fail with "invalid fd" instead of recording.
/// </para>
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
