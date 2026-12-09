namespace NotPad.ViewModels.Media;

/// <summary>One page of the media panel: things to add, by kind, and the list of changes.</summary>
internal enum MediaTab
{
    /// <summary>Clips: the note's videos and pictures, and importing one.</summary>
    Media,

    /// <summary>Music and voice-overs.</summary>
    Audio,

    /// <summary>Caption styles and cards.</summary>
    Text,

    /// <summary>Transitions for the cuts.</summary>
    Transitions,

    /// <summary>Blur, black box, arrow, box and zoom.</summary>
    Effects,

    /// <summary>Every change made, each one undoable on its own.</summary>
    Changes,
}
