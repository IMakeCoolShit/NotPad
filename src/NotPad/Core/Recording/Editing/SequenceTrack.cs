namespace NotPad.Core.Recording.Editing;

/// <summary>
/// Tracks of the timeline hidden (Text, Effects) or muted (the recording's sound, Music, Voice-over): left out of the
/// preview and the saved video alike, as a major editor's track eye and mute are, while their clips stay in the edit.
/// </summary>
[Flags]
internal enum SequenceTrack
{
    /// <summary>Every track plays.</summary>
    None = 0,

    /// <summary>V3 hidden: no captions or title cards.</summary>
    Text = 1,

    /// <summary>V2 hidden: no hidden areas, arrows, boxes or close-ups.</summary>
    Effects = 2,

    /// <summary>A1 muted: the recording's own sound (and that of clips added to it) is silent.</summary>
    RecordingSound = 4,

    /// <summary>A2 muted: no music.</summary>
    Music = 8,

    /// <summary>A3 muted: no voice-overs.</summary>
    Voice = 16,
}
