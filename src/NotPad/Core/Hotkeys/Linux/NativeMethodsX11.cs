using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace NotPad.Core.Hotkeys.Linux;

/// <summary>
/// The <c>XEvent</c> union, sized exactly as Xlib declares it: 24 machine words. Only the leading
/// <see cref="XKeyEvent"/> is ever read out of it.
/// </summary>
/// <remarks>
/// <para>
/// <c>XNextEvent</c> writes <c>sizeof(XEvent)</c> bytes whatever the event turns out to be, so
/// passing a buffer the size of the largest member this code cares about would let the server
/// scribble past it. An <c>[InlineArray]</c> of <c>nint</c> is the blittable way to reserve that,
/// and it is the same technique <c>Capture.Windows.DeviceNameBuffer</c> uses for
/// <c>MONITORINFOEXW.szDevice</c>.
/// </para>
/// </remarks>
[InlineArray(NativeMethodsX11.XEVENT_WORDS)]
internal struct XEventBuffer
{
    private nint _element;
}

/// <summary>An <c>XKeyEvent</c> as laid out on 64-bit Linux. Field order matches <c>Xlib.h</c> exactly.</summary>
/// <remarks>
/// Header-exact lowercase field names, like every other interop struct here: renaming one to look
/// like C# would make a future reader compare it against the header and find nothing to match.
/// </remarks>
[StructLayout(LayoutKind.Sequential)]
internal struct XKeyEvent
{
    public int type;
    public nuint serial;
    public int send_event;
    public nint display;
    public nuint window;
    public nuint root;
    public nuint subwindow;
    public nuint time;
    public int x;
    public int y;
    public int x_root;
    public int y_root;
    public uint state;
    public uint keycode;
    public int same_screen;
}

/// <summary>Source-generated P/Invoke for the X11 passive key grab and its event loop.</summary>
/// <remarks>
/// <para>
/// The grab lives on its own <c>Display*</c>, opened by the hotkey backend and never shared with
/// Avalonia's connection. That is what makes <c>owner_events: false</c> mean "report the key press
/// to us and to nobody else, including our own toolkit".
/// </para>
/// <para>
/// <b>The simple name is shared with <c>NotPad.Core.Capture.Linux.NativeMethodsX11</c>.</b>
/// Same reasoning as the Windows pair: the folder shape is
/// <c>Core/&lt;Feature&gt;/&lt;Platform&gt;/NativeMethods&lt;Platform&gt;.cs</c> and no file needs
/// both, so no file has an ambiguous <c>using</c>. The rejected alternative was putting grab and
/// event-loop imports inside the capture subsystem.
/// </para>
/// </remarks>
[SupportedOSPlatform("linux")]
internal static partial class NativeMethodsX11
{
    /// <summary><c>sizeof(XEvent) / sizeof(long)</c> on LP64. Xlib pads the union to this.</summary>
    internal const int XEVENT_WORDS = 24;

    internal const int KEY_PRESS = 2;
    internal const int KEY_RELEASE = 3;

    /// <summary><c>GrabModeAsync</c>. Sync would freeze the keyboard until the client replied.</summary>
    internal const int GRAB_MODE_ASYNC = 1;

    private const string LIB_X11 = "libX11.so.6";

    [LibraryImport(LIB_X11, EntryPoint = "XOpenDisplay", StringMarshalling = StringMarshalling.Utf8)]
    internal static partial nint XOpenDisplay(string? displayName);

    /// <summary>Returns <c>void</c>: Xlib's <c>int</c> here is documented as meaningless.</summary>
    [LibraryImport(LIB_X11, EntryPoint = "XCloseDisplay")]
    internal static partial void XCloseDisplay(nint display);

    [LibraryImport(LIB_X11, EntryPoint = "XDefaultRootWindow")]
    internal static partial nuint XDefaultRootWindow(nint display);

    /// <summary>Zero means no key on this keyboard produces that keysym.</summary>
    [LibraryImport(LIB_X11, EntryPoint = "XKeysymToKeycode")]
    internal static partial byte XKeysymToKeycode(nint display, nuint keysym);

    /// <summary>Returns <c>void</c>: a passive grab reports failure asynchronously, as a BadAccess.</summary>
    [LibraryImport(LIB_X11, EntryPoint = "XGrabKey")]
    internal static partial void XGrabKey(
        nint display,
        int keycode,
        uint modifiers,
        nuint grabWindow,
        [MarshalAs(UnmanagedType.Bool)] bool ownerEvents,
        int pointerMode,
        int keyboardMode);

    /// <summary>Returns <c>void</c> for the same reason as <see cref="XGrabKey"/>.</summary>
    [LibraryImport(LIB_X11, EntryPoint = "XUngrabKey")]
    internal static partial void XUngrabKey(nint display, int keycode, uint modifiers, nuint grabWindow);

    /// <summary>Blocks. Only called when <see cref="XPending"/> has already said an event is queued.</summary>
    [LibraryImport(LIB_X11, EntryPoint = "XNextEvent")]
    internal static partial void XNextEvent(nint display, ref XEventBuffer eventReturn);

    /// <summary>Flushes the request buffer and returns the number of events already readable.</summary>
    [LibraryImport(LIB_X11, EntryPoint = "XPending")]
    internal static partial int XPending(nint display);

    /// <summary>Flushes and waits for the server to have processed every request sent so far.</summary>
    [LibraryImport(LIB_X11, EntryPoint = "XSync")]
    internal static partial void XSync(nint display, [MarshalAs(UnmanagedType.Bool)] bool discard);

    /// <summary>
    /// Asks the server to stop synthesising a <c>KeyRelease</c> before each auto-repeat
    /// <c>KeyPress</c>, which is what lets a held chord be told from a repeated one.
    /// </summary>
    /// <remarks>
    /// It is a per-client setting, so turning it on for the hotkey connection does not change how
    /// Avalonia sees the keyboard on its own connection. <paramref name="supported"/> is false on
    /// servers too old to have XKB, and the repeat gate covers that case.
    /// </remarks>
    [LibraryImport(LIB_X11, EntryPoint = "XkbSetDetectableAutoRepeat")]
    internal static partial int XkbSetDetectableAutoRepeat(
        nint display,
        [MarshalAs(UnmanagedType.Bool)] bool detectable,
        out int supported);
}
