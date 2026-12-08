namespace NotPad.ViewModels;

/// <summary>The Sound page's words: what its tools act on, or why there is nothing for them to act on.</summary>
internal sealed partial class VideoEditorViewModel
{
    private const string SOUND_PAGE_HELP = "Select a part on the timeline to change just that part, or nothing to change the whole recording.";
    private const string SOUND_PAGE_NO_SOUND_HELP = "This recording has no sound, so there is nothing to change here.";

    /// <summary>One line at the top of the Sound page.</summary>
    public string SoundPageHelpText => HasRecording && !CanMute && _soundOutcome != null ? SOUND_PAGE_NO_SOUND_HELP : SOUND_PAGE_HELP;
}
