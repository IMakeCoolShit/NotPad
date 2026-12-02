using NotPad.Core.Data;
using NotPad.Core.Models;

namespace NotPad.Core.Services;

/// <summary>What a folder create or rename did.</summary>
/// <param name="Folder">The folder as written, when <see cref="Outcome"/> is <see cref="FolderWriteOutcome.Applied"/>.</param>
/// <param name="Problem">A sentence for the user when the name was invalid or taken, or the limit was reached.</param>
internal sealed record FolderResult(FolderWriteOutcome Outcome, NoteFolder? Folder, string? Problem);