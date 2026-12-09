namespace NotPad.ViewModels.Inspector;

/// <summary>What the Inspector shows the properties of: what is selected on the timeline, or the whole project.</summary>
internal enum InspectorSubject
{
    /// <summary>Nothing is selected: the whole video.</summary>
    Project,

    /// <summary>A part on the video track (V1).</summary>
    VideoClip,

    /// <summary>A part's sound on the recording sound track (A1).</summary>
    SoundClip,

    /// <summary>A caption or card on the text track.</summary>
    Text,

    /// <summary>A blurred or blacked-out area.</summary>
    HiddenArea,

    /// <summary>An arrow or box drawn on the picture.</summary>
    Drawing,

    /// <summary>A close-up.</summary>
    Zoom,

    /// <summary>The cut between two parts, and its transition.</summary>
    Transition,

    /// <summary>The background music.</summary>
    Music,

    /// <summary>A voice-over.</summary>
    Voice,

    /// <summary>A phone or square frame's aim.</summary>
    FrameKeyframe,
}
