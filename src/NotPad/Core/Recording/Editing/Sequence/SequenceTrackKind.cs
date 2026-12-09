namespace NotPad.Core.Recording.Editing.Sequence;

/// <summary>The editor timeline's tracks, top to bottom: what each row of clips holds.</summary>
internal enum SequenceTrackKind
{
    /// <summary>V3: captions, headlines and title or end cards.</summary>
    Text,

    /// <summary>V2: hidden areas, arrows, boxes and close-ups.</summary>
    Effects,

    /// <summary>V1: the parts of the recording and the clips added after it, in the order they play; never a gap.</summary>
    Video,

    /// <summary>A1: the recording's own sound, part for part under V1.</summary>
    RecordingSound,

    /// <summary>A2: the music under the whole result.</summary>
    Music,

    /// <summary>A3: the voice-overs.</summary>
    Voice,
}
