namespace NotPad.Core.Models;

/// <summary>Which notes the side-panel list shows.</summary>
/// <remarks><b>Persisted in <c>app_meta</c>: never renumber a member.</b></remarks>
internal enum NoteListScopeKind
{
    All = 0,

    /// <summary>Notes in no folder, including any whose folder no longer exists.</summary>
    Unfiled = 1,

    Folder = 2
}