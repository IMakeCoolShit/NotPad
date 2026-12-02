namespace NotPad.Core.Models;

/// <summary>Why a version of a note was kept.</summary>
/// <remarks><b>Persisted as an integer in <c>note_versions.reason</c>: never renumber a member.</b></remarks>
internal enum NoteVersionReason
{
    /// <summary>The periodic snapshot taken by an ordinary save, at most once per interval.</summary>
    Autosave = 1,

    BeforeRestore = 2,

    BeforeFileReload = 3,

    BeforeSyncImport = 4,

    BeforeLinkRename = 5,

    BeforeTodoToggle = 6,

    BeforeFileSave = 7,

    /// <summary>Kept before an undone quick note was taken back out.</summary>
    BeforeJotUndo = 8
}
