namespace NotPad.Core.Spelling;

/// <summary>
/// The spell-check engine behind the editor's squiggles and suggestions. Queries are safe from any thread.
/// </summary>
internal interface ISpellChecker
{
    /// <summary>True once the dictionary has loaded. Until then every word counts as correct.</summary>
    public bool IsReady { get; }

    /// <summary>Raised (on any thread) when the dictionary finishes loading or a user word is added, so views redraw.</summary>
    public event EventHandler? Changed;

    /// <summary>
    /// True when the word is spelt correctly, or is in the user dictionary, or the engine is not ready
    /// (never a false squiggle while loading).
    /// </summary>
    public bool IsCorrect(ReadOnlySpan<char> word);

    /// <summary>
    /// Up to <see cref="AppConstants.MAX_SPELL_SUGGESTIONS"/> replacements, computed on the thread pool within a
    /// time limit. Empty when there are none, the engine is not ready, or the search failed.
    /// </summary>
    public Task<IReadOnlyList<string>> SuggestAsync(string word, CancellationToken cancellationToken = default);

    /// <summary>
    /// Adds a word to the user dictionary file and to the live checker. False when the word is invalid, the
    /// dictionary is full or the file could not be written.
    /// </summary>
    public Task<bool> AddToUserDictionaryAsync(string word, CancellationToken cancellationToken = default);

    /// <summary>Loads the dictionary in the background. Idempotent; a failure is logged and leaves the engine not ready.</summary>
    public Task LoadAsync(CancellationToken cancellationToken = default);
}
