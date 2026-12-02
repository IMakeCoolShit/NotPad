namespace NotPad.Core.Services;

/// <summary>What happened to an autosave, including the case where somebody else won.</summary>
/// <remarks>
/// <para>
/// <b>This type exists because an autosave that wrote nothing used to be indistinguishable from
/// one that succeeded.</b> Launching the application twice is permitted and both copies restore
/// the same open tabs, so two processes can hold a live 500 ms timer over one row. The write that
/// arrived second replaced the other's paragraph wholesale; both succeeded, neither knew, and the
/// losing tab went on displaying text that no longer existed anywhere.
/// </para>
/// <para>
/// <see cref="Applied"/> false is not an error and must not be shown as one. The user's buffer is
/// safe — it is in <see cref="ConflictFilePath"/> — and <see cref="UpdatedUtc"/> carries the
/// winner's timestamp, so the caller should adopt it and its next save will go through. Telling
/// the user where the file is, without a modal prompt, is the v1 behaviour.
/// </para>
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
