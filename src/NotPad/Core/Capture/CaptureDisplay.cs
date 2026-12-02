namespace NotPad.Core.Capture;

/// <summary>One monitor, as offered in the Capture menu.</summary>
/// <remarks>
/// <see cref="Id"/> is the platform's own stable identifier — the device name on Windows, the
/// Xinerama screen index on X11 — and is what gets persisted in the capture options. It is
/// deliberately not the index in the returned list, because that changes when a monitor is
/// unplugged and would silently start recording a different screen.
/// </remarks>
internal readonly record struct CaptureDisplay(
    string Id,
    string Name,
    CaptureRegion Bounds,
    bool IsPrimary);
