namespace NotPad.Core.Data;

/// <summary>A note's tab state, read without its body.</summary>
/// <remarks>
/// Closing a tab needs its order; reopening one needs to know whether it is already open. Both
/// used to read the whole note, so a 64 MB document was pulled out of SQLite and turned into a
/// 128 MB string to learn one boolean and one integer.
/// </remarks>
internal readonly record struct NoteTabState(bool IsOpen, int TabOrder);
