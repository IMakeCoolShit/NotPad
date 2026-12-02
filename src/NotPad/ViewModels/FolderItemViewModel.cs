using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using NotPad.Core.Models;

namespace NotPad.ViewModels;

/// <summary>One row of the folder list: "All notes", a real folder, or "Unfiled".</summary>
internal sealed class FolderItemViewModel : ObservableObject
{
    private const string ALL_NOTES_NAME = "All notes";
    private const string UNFILED_NAME = "Unfiled";

    private FolderItemViewModel(NoteListScopeKind kind, Guid? folderId, string name, int? noteCount)
    {
        Kind = kind;
        FolderId = folderId;
        Name = name;
        NoteCount = noteCount;
    }

    public NoteListScopeKind Kind { get; }

    /// <summary>The folder, for <see cref="NoteListScopeKind.Folder"/>; null for "All notes" and "Unfiled".</summary>
    public Guid? FolderId { get; }

    /// <summary>The folder's own name, or the pseudo-folder's label.</summary>
    public string Name { get; }

    /// <summary>Notes filed here when the list was read; null where no count is shown.</summary>
    public int? NoteCount { get; }

    public string CountText => NoteCount is { } count ? count.ToString(CultureInfo.CurrentCulture) : string.Empty;

    public bool HasCount => NoteCount != null;

    public bool IsRealFolder => Kind == NoteListScopeKind.Folder;

    public string DisplayName => Name;

    public NoteListScope Scope => Kind switch
    {
        NoteListScopeKind.Folder => NoteListScope.InFolder(FolderId!.Value),
        NoteListScopeKind.Unfiled => NoteListScope.Unfiled,
        _ => NoteListScope.All
    };

    public static FolderItemViewModel AllNotes() => new(NoteListScopeKind.All, null, ALL_NOTES_NAME, noteCount: null);

    public static FolderItemViewModel Unfiled() => new(NoteListScopeKind.Unfiled, null, UNFILED_NAME, noteCount: null);

    public static FolderItemViewModel ForFolder(NoteFolder folder) =>
        new(NoteListScopeKind.Folder, folder.Id, folder.Name, folder.NoteCount);

    /// <summary>True when this row shows <paramref name="scope"/>.</summary>
    public bool Matches(NoteListScope scope) => Kind == scope.Kind && FolderId == scope.FolderId;
}
