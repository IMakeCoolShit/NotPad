using NotPad.ViewModels;

namespace NotPad.Models;

/// <summary>The four capture settings, as they are persisted between runs.</summary>
/// <remarks>
/// Serialised into an <c>app_meta</c> row; JSON that no longer parses reads as null, so a shape change falls
/// back to the defaults. Plain state, so it lives in <c>Models/</c> like <see cref="WindowBounds"/>.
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

    /// <summary>Recordings draw only NotPad's own window instead of grabbing the screen.</summary>
    public bool RecordAppWindowOnly { get; set; }

    /// <summary>Whether a finished screenshot or recording is also copied to the clipboard. On unless turned off in Settings.</summary>
    /// <remarks>
    /// Replaces the old opt-in <c>autoAddCapturesToClipboard</c> and its one-time prompt. Older rows still carry those
    /// keys; the reader ignores them and this one, absent there, keeps its default, so every existing install starts
    /// copying. Only a choice made in Settings since then writes it as false.
    /// </remarks>
    public bool CopyCapturesToClipboard { get; set; } = true;
}
