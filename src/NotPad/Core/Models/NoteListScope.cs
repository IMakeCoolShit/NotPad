namespace NotPad.Core.Models;

/// <summary>The notes a list or search is limited to: all of them, the unfiled ones, or one folder's.</summary>
/// <param name="FolderId">The folder, for <see cref="NoteListScopeKind.Folder"/>; null otherwise.</param>
internal readonly record struct NoteListScope(NoteListScopeKind Kind, Guid? FolderId)
{
    public static NoteListScope All { get; } = new(NoteListScopeKind.All, null);

    public static NoteListScope Unfiled { get; } = new(NoteListScopeKind.Unfiled, null);

    public static NoteListScope InFolder(Guid id) => new(NoteListScopeKind.Folder, id);
}