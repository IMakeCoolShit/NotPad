namespace NotPad.ViewModels.Media;

/// <summary>What a tile in the media panel adds.</summary>
internal enum MediaAssetKind
{
    /// <summary>One of the note's videos or pictures.</summary>
    Clip,

    /// <summary>A video or picture file, asked for.</summary>
    ImportClip,

    /// <summary>A music file, asked for.</summary>
    MusicFile,

    /// <summary>A voice-over from a sound file, asked for.</summary>
    VoiceFile,

    /// <summary>A voice-over recorded now.</summary>
    RecordVoice,

    /// <summary>Words in a caption style.</summary>
    TextStyle,

    /// <summary>A title card at the start.</summary>
    TitleCard,

    /// <summary>An end card at the end.</summary>
    EndCard,

    /// <summary>A transition for a cut.</summary>
    Transition,

    /// <summary>A blurred area.</summary>
    Blur,

    /// <summary>A blacked-out area.</summary>
    BlackBox,

    /// <summary>An arrow drawn on the picture.</summary>
    Arrow,

    /// <summary>A box drawn on the picture.</summary>
    Box,

    /// <summary>A close-up.</summary>
    Zoom,
}
