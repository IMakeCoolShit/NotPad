using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace NotPad.Core.Capture.Linux;

/// <summary>
/// The image-manipulation function table an <c>XImage</c> carries. Only
/// <see cref="destroy_image"/> is ever called.
/// </summary>
/// <remarks>
/// <para>
/// This is here because <c>XDestroyImage</c> is a C macro, not an exported symbol: it expands to
/// <c>(*((ximage)-&gt;f.destroy_image))(ximage)</c>. Declaring a P/Invoke for it compiles fine
/// and then fails with an <c>EntryPointNotFoundException</c> the first time a recording is
/// stopped on Linux. Reading the pointer out of the struct and calling it is what the macro
/// does, so it is what this does.
/// </para>
/// </remarks>
[StructLayout(LayoutKind.Sequential)]
internal struct XImageFuncs
{
    public nint create_image;
    public nint destroy_image;
    public nint get_pixel;
    public nint put_pixel;
    public nint sub_image;
    public nint add_pixel;
}

/// <summary>
/// The <c>XImage</c> header as laid out on 64-bit Linux. Field order and types match
/// <c>Xlib.h</c> exactly; changing either silently shifts every offset.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="red_mask"/>, <see cref="green_mask"/>, <see cref="blue_mask"/> and
/// <see cref="bits_per_pixel"/> are read on every capture rather than assumed. An
/// <c>XImage</c> is not always BGRA: 24-bit visuals, big-endian servers and remote X sessions
/// all produce different channel orders, and assuming one of them yields a screenshot with the
/// red and blue channels swapped — which looks like a rendering bug in the app being
/// photographed rather than in the photographer.
/// </para>
/// </remarks>
[StructLayout(LayoutKind.Sequential)]
internal struct XImage
{
    public int width;
    public int height;
    public int xoffset;
    public int format;
    public nint data;
    public int byte_order;
    public int bitmap_unit;
    public int bitmap_bit_order;
    public int bitmap_pad;
    public int depth;
    public int bytes_per_line;
    public int bits_per_pixel;
    public nuint red_mask;
    public nuint green_mask;
    public nuint blue_mask;
    public nint obdata;
    public XImageFuncs f;
}

/// <summary>One Xinerama screen. <c>short</c> fields, exactly as the header declares them.</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct XineramaScreenInfo
{
    public int screen_number;
    public short x_org;
    public short y_org;
    public short width;
    public short height;
}

/// <summary>Source-generated P/Invoke for X11 screen capture and Xinerama enumeration.</summary>
/// <remarks>
/// <para>
/// Xinerama is loaded opportunistically. Its absence is not an error and not a dependency: a
/// machine without it still captures the whole virtual screen, it just cannot offer a per-monitor
/// choice. That is why the <c>.deb</c> deliberately does not list <c>libXinerama</c>.
/// </para>
/// </remarks>
[SupportedOSPlatform("linux")]
internal static partial class NativeMethodsX11
{
    /// <summary>The <c>XGetImage</c> format for a packed pixel image, as opposed to bitplanes.</summary>
    internal const int Z_PIXMAP = 2;

    /// <summary>The <c>AllPlanes</c> plane mask. Not a <c>const</c>: <c>nuint</c> is not a constant type.</summary>
    internal static readonly nuint AllPlanes = unchecked((nuint)~0UL);

    internal const string DISPLAY_ENVIRONMENT_VARIABLE = "DISPLAY";
    internal const string WAYLAND_DISPLAY_ENVIRONMENT_VARIABLE = "WAYLAND_DISPLAY";

    private const string LIB_X11 = "libX11.so.6";
    private const string LIB_XINERAMA = "libXinerama.so.1";

    [LibraryImport(LIB_X11, EntryPoint = "XOpenDisplay", StringMarshalling = StringMarshalling.Utf8)]
    internal static partial nint XOpenDisplay(string? displayName);

    /// <summary>
    /// Declared as returning <c>void</c>. Xlib returns an <c>int</c> that is documented as
    /// meaningless, and typing it as <c>int</c> makes the analyser treat every call as an
    /// ignored error code.
    /// </summary>
    [LibraryImport(LIB_X11, EntryPoint = "XCloseDisplay")]
    internal static partial void XCloseDisplay(nint display);

    [LibraryImport(LIB_X11, EntryPoint = "XDefaultRootWindow")]
    internal static partial nuint XDefaultRootWindow(nint display);

    [LibraryImport(LIB_X11, EntryPoint = "XDefaultScreen")]
    internal static partial int XDefaultScreen(nint display);

    [LibraryImport(LIB_X11, EntryPoint = "XDisplayWidth")]
    internal static partial int XDisplayWidth(nint display, int screenNumber);

    [LibraryImport(LIB_X11, EntryPoint = "XDisplayHeight")]
    internal static partial int XDisplayHeight(nint display, int screenNumber);

    [LibraryImport(LIB_X11, EntryPoint = "XGetImage")]
    internal static partial nint XGetImage(
        nint display,
        nuint drawable,
        int x,
        int y,
        uint width,
        uint height,
        nuint planeMask,
        int format);

    /// <summary>Returns <c>void</c> for the same reason as <see cref="XCloseDisplay"/>.</summary>
    [LibraryImport(LIB_X11, EntryPoint = "XFree")]
    internal static partial void XFree(nint data);

    /// <summary>Installs a process-wide X error handler and returns the previous one.</summary>
    /// <remarks>
    /// Without one, Xlib's default handler prints to stderr and calls <c>exit()</c>. A
    /// <c>BadMatch</c> from capturing a window that vanished mid-grab would therefore terminate
    /// the whole application, losing every unsaved note along with the recording.
    /// </remarks>
    [LibraryImport(LIB_X11, EntryPoint = "XSetErrorHandler")]
    internal static unsafe partial nint XSetErrorHandler(delegate* unmanaged[Cdecl]<nint, nint, int> handler);

    [LibraryImport(LIB_XINERAMA, EntryPoint = "XineramaIsActive")]
    internal static partial int XineramaIsActive(nint display);

    [LibraryImport(LIB_XINERAMA, EntryPoint = "XineramaQueryScreens")]
    internal static partial nint XineramaQueryScreens(nint display, out int screenCount);
}
