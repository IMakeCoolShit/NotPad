namespace NotPad.Core.Models;

/// <summary>What an attachment actually is, which decides which viewer opens it.</summary>
/// <remarks>
/// The values are persisted in <c>attachments.kind</c> and must never be renumbered. The repository maps a value that
/// does not round-trip (tampered or future row) to <see cref="Image"/>: the harmless reading, which neither renders a
/// silent blank tile nor aborts loading the note's other attachments.
/// </remarks>
internal enum AttachmentKind
{
    /// <summary>A still image: captured, pasted or imported. Opens in the zoom/pan viewer.</summary>
    Image = 1,

    /// <summary>An <c>.nxrec</c> screen recording. Opens in the player.</summary>
    Recording = 2,

    /// <summary>Any other file the user chose to keep with the note. Stored as-is, never decoded.</summary>
    File = 3
}
