namespace NotPad.Core.Services;

/// <summary>What a rename stored, and whether the caller may adopt its timestamp.</summary>
/// <param name="Title">The title as stored: trimmed and capped, or derived from the text for a blank rename.</param>
/// <param name="UpdatedUtc">The timestamp the rename wrote.</param>
/// <param name="ExpectationHeld">
/// False when another writer had changed the row since the caller last saw it. The caller then keeps its old
/// expectation, so the watcher sees the row as newer and reloads it with the foreign change, instead of adopting a
/// timestamp that would hide that change.
/// </param>
internal sealed record RenameResult(string Title, DateTime UpdatedUtc, bool ExpectationHeld);
