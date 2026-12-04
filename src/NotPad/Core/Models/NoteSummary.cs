namespace NotPad.Core.Models;

/// <summary>The side-panel projection of a note. Never carries the body.</summary>
/// <remarks>
/// Never carries note content. Under a search term, a body match carries <see cref="Snippet"/>, one bounded excerpt
/// computed only for the rows on the page. <see cref="FolderId"/> may name a folder that no longer exists.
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
