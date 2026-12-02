namespace NotPad.ViewModels;

/// <summary>What the floating REC pill is telling the user.</summary>
internal enum RecordingIndicatorMode
{
    Recording = 0,

    /// <summary>Still recording, but ffmpeg is falling behind or has stalled: the saved video may be shorter than the timer.</summary>
    Lagging = 1,

    /// <summary>Stopped and finishing the file; Stop is disabled so a second click cannot start anything.</summary>
    Saving = 2
}
