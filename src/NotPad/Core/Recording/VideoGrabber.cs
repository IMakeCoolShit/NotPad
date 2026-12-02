namespace NotPad.Core.Recording;

/// <summary>Which of ffmpeg's screen grabbers a recording uses.</summary>
internal enum VideoGrabber
{
    /// <summary>Windows <c>ddagrab</c>: the compositor's own frames, on the GPU.</summary>
    DesktopDuplication = 0,

    /// <summary>Windows <c>gdigrab</c>: a CPU copy of the virtual desktop; the fallback for regions spanning monitors.</summary>
    Gdi = 1,

    X11 = 2
}
