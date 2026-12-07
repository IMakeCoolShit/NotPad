using NotPad.Core.Recording.Windows;

namespace NotPad.Core.Recording.Editing.Playback;

/// <summary>Opens the platform's speaker for playback, where there is one.</summary>
internal static class PcmOutputs
{
    /// <summary>
    /// The default output device on Windows; null elsewhere, or with no device, when playback runs silently on a
    /// wall clock instead.
    /// </summary>
    public static IPcmOutput? TryOpen(ILogSink log) => OperatingSystem.IsWindows() ? WasapiPcmOutput.TryOpen(log) : null;
}
