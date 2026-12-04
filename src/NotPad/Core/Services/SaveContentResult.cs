namespace NotPad.Core.Services;

/// <summary>What happened to an autosave, including the case where somebody else won.</summary>
/// <remarks>
/// Distinguishes an autosave that lost a race with another instance from one that landed. <see cref="Applied"/> false is
/// not an error: the buffer is in <see cref="ConflictFilePath"/>, and the caller should adopt <see cref="UpdatedUtc"/> so
/// its next save goes through.
/// </remarks>
/// <param name="Applied">True when the row was written.</param>
/// <param name="UpdatedUtc">
/// The timestamp the row now carries: this save's when it applied, the winner's when it did not.
/// Pass it back as the expected value on the next save.
/// </param>
/// <param name="ConflictFilePath">
/// Absolute path of the file the losing buffer was written to, or null when there was no conflict,
/// the note had been deleted, or the file could not be written. The winner's text is written
/// beside it with a <c>-stored</c> suffix, because the caller's next save replaces it in the row.
/// </param>
/// <param name="Title">
/// The title the row holds after this save when it applied (the derived one while automatic), the winner's when it
/// did not, and null when the note is gone. The caller shows it and does not derive its own.
/// </param>
/// <param name="NoteWasDeleted">
/// True when the note is gone: nothing was written and nothing was worth keeping. Stated, not inferred from a null
/// <paramref name="ConflictFilePath"/>, because a conflict whose file could not be written also has no path.
/// </param>
internal sealed record SaveContentResult(
    bool Applied, DateTime UpdatedUtc, string? ConflictFilePath, string? Title = null, bool NoteWasDeleted = false);
