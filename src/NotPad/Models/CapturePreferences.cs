using NotPad.ViewModels;

namespace NotPad.Models;

/// <summary>The four capture settings, as they are persisted between runs.</summary>
/// <remarks>
/// <para>
/// A plain class with settable properties because it is serialised to and from the
/// <c>app_meta</c> row. It is deliberately not the ViewModel: a shape change between builds must
/// degrade to the defaults rather than throwing, and the repository returns null for JSON it can
/// no longer parse.
/// </para>
/// <para>
/// It sits under <c>Models/</c> for the same reason as <see cref="WindowBounds"/> — plain
/// serialised state is not a ViewModel — which also leaves <c>CaptureOptionsViewModel.cs</c> with
/// a single companion type.
/// </para>
/// </remarks>
internal sealed class CapturePreferences
{
    /// <summary>Null means the whole virtual screen.</summary>
    public string? DisplayId { get; set; }

    public int DelaySeconds { get; set; }

    public bool HideMainWindow { get; set; } = true;

    public CaptureQuality Quality { get; set; } = CaptureQuality.Normal;

    /// <summary>Recording frame rate. Zero means "not chosen yet" and maps to 30.</summary>
    public int FramesPerSecond { get; set; }

    public bool RecordMicrophone { get; set; }

    /// <summary>The chosen microphone's device name; null means the first one found.</summary>
    public string? MicrophoneDevice { get; set; }

    public bool RecordSystemAudio { get; set; }

    /// <summary>Whether a completed screenshot/recording is also copied to the clipboard.</summary>
    public bool AutoAddCapturesToClipboard { get; set; }

    /// <summary>Whether the one-time "copy captures to clipboard?" prompt has been shown.</summary>
    public bool ClipboardPromptShown { get; set; }
}
