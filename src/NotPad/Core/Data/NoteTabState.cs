namespace NotPad.Core.Data;

/// <summary>A note's tab state, read without its body.</summary>
/// <remarks>
/// Closing a tab needs its order; reopening one needs to know whether it is already open. Reading
/// the whole note for that would pull a 64 MB body out of SQLite to learn two values.
/// </remarks>
internal readonly record struct NoteTabState(bool IsOpen, int TabOrder);
