namespace NotPad.Core.Recording.Editing.Sequence;

/// <summary>What a clip on the timeline is made from.</summary>
internal enum SequenceItemKind
{
    /// <summary>A part of the recording, or an added clip, on V1.</summary>
    Part,

    /// <summary>Words over the picture.</summary>
    Caption,

    /// <summary>A title or end card filling the picture.</summary>
    Card,

    /// <summary>A blurred or covered area.</summary>
    HiddenArea,

    /// <summary>An arrow drawn on the picture.</summary>
    Arrow,

    /// <summary>A box outline drawn on the picture.</summary>
    Box,

    /// <summary>A close-up.</summary>
    Zoom,

    /// <summary>A part's own sound, on A1.</summary>
    Sound,

    /// <summary>The music.</summary>
    Music,

    /// <summary>A voice-over.</summary>
    Voice,
}
