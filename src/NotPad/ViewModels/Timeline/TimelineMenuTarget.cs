namespace NotPad.ViewModels.Timeline;

/// <summary>What the timeline's right-click menu was opened over, which decides what it offers.</summary>
internal enum TimelineMenuTarget
{
    /// <summary>The ruler, or a stretch of a track with no clip.</summary>
    Empty,

    /// <summary>A V1 or A1 clip: a part of the recording or an added clip.</summary>
    Part,

    /// <summary>A caption, drawing, close-up, voice-over or the music.</summary>
    Item,

    /// <summary>A cut between two V1 clips.</summary>
    Cut,
}
