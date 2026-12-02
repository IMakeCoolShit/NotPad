namespace NotPad.ViewModels;

/// <summary>Opens a note as the active tab and, optionally, puts the caret on a line of it.</summary>
/// <remarks>
/// The jump target of search hits. It exists as a seam so those panels
/// depend on navigation alone rather than on the whole shell ViewModel.
/// </remarks>
internal interface INoteNavigator
{
    /// <summary>Selects or reopens the note's tab, then moves the caret to the start of a one-based line when one is given.</summary>
    /// <returns>False when the note could not be opened (deleted meanwhile, or the open failed and was reported).</returns>
    public Task<bool> OpenNoteAtAsync(Guid noteId, int? lineOneBased, CancellationToken cancellationToken = default);
}
