namespace NotPad.Core.Models;

/// <summary>The side-panel projection of a note. Never carries the body.</summary>
/// <remarks>
/// <para>
/// The note list must never load note content. The unfiltered query selects metadata only and
/// walks the updated-time index. Under a search term, a note matched in its body carries
/// <see cref="Snippet"/>: one bounded excerpt around the first hit, computed only for the rows on
/// the page. It is null for title matches and when there is no term.
/// </para>
/// <para>
/// <see cref="FolderId"/> is the stored folder, which may name a folder that no longer exists.
/// </para>
/// </remarks>
internal sealed record NoteSummary(
    Guid Id,
    string Title,
    string LanguageId,
    DateTime UpdatedUtc,
    int AttachmentCount,
    bool HasLinkedFile,
    string? Snippet = null,
    Guid? FolderId = null);
