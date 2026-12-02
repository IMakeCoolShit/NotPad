namespace NotPad.Core.Models;

/// <summary>What an attachment actually is, which decides which viewer opens it.</summary>
/// <remarks>
/// <para>
/// The numeric values are explicit and must never be renumbered: they are persisted in
/// <c>attachments.kind</c>.
/// </para>
/// <para>
/// <b>There is deliberately no <c>Unknown</c> member, and the repository maps to these two
/// explicitly rather than casting.</b> An unchecked cast produced an out-of-range value for a
/// tampered or future-version row, which then silently missed every <c>switch</c> arm downstream
/// and rendered as a blank tile that nothing explained. Throwing instead would be worse in the
/// other direction: one bad row would abort the load of every attachment on that note and, at
/// startup, surface as "could not start". A row that does not round-trip is therefore read as
/// <see cref="Image"/> — the harmless reading, whose worst outcome is a thumbnail attempt that
/// fails and says so.
/// </para>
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
