namespace NotPad.Core.Models;

/// <summary>A note folder sync has to look at: never synced, or changed since it was.</summary>
/// <param name="HasState">True when a <c>sync_files</c> row exists for it in this folder.</param>
internal readonly record struct SyncCandidate(Guid NoteId, DateTime UpdatedUtc, bool HasState);
