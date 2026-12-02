using System.Collections.Frozen;
using System.Globalization;
using System.Text;
using NotPad.Core.Storage;
using WeCantSpell.Hunspell;

namespace NotPad.Core.Spelling;

/// <summary>
/// Spell check over the embedded en_US Hunspell dictionary (WeCantSpell.Hunspell) plus the user's own words.
/// </summary>
/// <remarks>
/// <para>
/// The dictionary loads once, on the thread pool. Until it has, <see cref="IsCorrect"/> says yes to everything,
/// so opening a note never flashes squiggles. A load failure is logged and leaves spell check off.
/// </para>
/// <para>
/// User words are not added to the Hunspell <see cref="WordList"/>: <c>WordList.Add</c> is not safe while other
/// threads query it. They live in an immutable set that is replaced whole on every add, so a reader always sees
/// either the old set or the new one. Adds are serialised by a gate and written through <c>AtomicFile</c>, so a
/// crash leaves the old file or the new one, never half of each. A file that is not a valid word list is copied to
/// a timestamped <c>.bad-…</c> backup before the first add replaces it. A file that could not be opened (locked) is
/// never replaced: the next add reads it again first, and refuses while it still cannot.
/// </para>
/// <para>
/// The dictionary load ignores the caller's token on purpose (it is shared); a caller that stops waiting uses
/// <c>LoadAsync(...).WaitAsync(token)</c>.
/// </para>
/// </remarks>
internal sealed class HunspellSpellChecker(string userDictionaryPath, ILogSink log) : ISpellChecker, IDisposable
{
    private const string DICTIONARY_RESOURCE = "NotPad.Spelling.en_US.dic";
    private const string AFFIX_RESOURCE = "NotPad.Spelling.en_US.aff";
    private const string BACKUP_SUFFIX_FORMAT = ".bad-{0:yyyyMMddHHmmssfff}";

    private static readonly QueryOptions _suggestOptions = new()
    {
        MaxSuggestions = AppConstants.MAX_SPELL_SUGGESTIONS,
        TimeLimitSuggestGlobal = TimeSpan.FromMilliseconds(AppConstants.SPELL_SUGGEST_TIME_LIMIT_MS),
    };

    private static readonly UTF8Encoding _utf8 = new(encoderShouldEmitUTF8Identifier: false);

    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private readonly Lock _loadLock = new();
    private Task? _load;
    private volatile WordList? _words;
    private volatile UserWords _user = UserWords.Empty;
    private volatile bool _userLoaded;
    private bool _userUnreadable;   // guarded by _writeGate after load

    public event EventHandler? Changed;

    public bool IsReady => _words != null;

    public bool IsCorrect(ReadOnlySpan<char> word)
    {
        var words = _words;
        if (words == null || word.IsEmpty)
        {
            return true;
        }

        return _user.Contains(word) || words.Check(word);
    }

    public async Task<IReadOnlyList<string>> SuggestAsync(string word, CancellationToken cancellationToken = default)
    {
        var words = _words;
        if (words == null || string.IsNullOrWhiteSpace(word))
        {
            return [];
        }

        try
        {
            return await Task.Run<IReadOnlyList<string>>(
                () => [.. words.Suggest(word, _suggestOptions, cancellationToken).Take(AppConstants.MAX_SPELL_SUGGESTIONS)],
                cancellationToken);
        }
        catch (OperationCanceledException)
        {
            return [];
        }
        catch (Exception ex)
        {
            // Every failure of the third-party suggester is an outcome here (no suggestions), never a crash of the
            // context menu that asked; logged with the exception for diagnosis.
            log.Error("HunspellSpellChecker - suggest failed; no suggestions offered", ex);
            return [];
        }
    }

    public async Task<bool> AddToUserDictionaryAsync(string word, CancellationToken cancellationToken = default)
    {
        if (!UserDictionary.IsValidWord(word))
        {
            return false;
        }

        // Never write before the existing file has been read, or its words would be overwritten.
        await LoadAsync(cancellationToken);

        await _writeGate.WaitAsync(cancellationToken);
        try
        {
            if (!_userLoaded && !TryLoadUserWords())
            {
                return false;   // still locked: refusing loses one word, writing would lose the whole list
            }

            var current = _user;
            if (current.Exact.Contains(word))
            {
                return true;
            }

            if (current.Exact.Count >= AppConstants.MAX_USER_WORDS)
            {
                log.Warn($"HunspellSpellChecker - add skipped - Reason=limit Limit={AppConstants.MAX_USER_WORDS}");
                return false;
            }

            if (_userUnreadable)
            {
                BackUpUnreadableFile();
            }

            List<string> next = [.. current.Exact, word];
            var directory = Path.GetDirectoryName(userDictionaryPath);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            await AtomicFile.WriteAllTextAsync(userDictionaryPath, UserDictionary.Serialize(next), _utf8, cancellationToken);
            _user = UserWords.From(next);
            _userUnreadable = false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log.Warn($"HunspellSpellChecker - add failed - Failure={ex.GetType().Name}");
            return false;
        }
        finally
        {
            _writeGate.Release();
        }

        Changed?.Invoke(this, EventArgs.Empty);
        return true;
    }

    public Task LoadAsync(CancellationToken cancellationToken = default)
    {
        lock (_loadLock)
        {
            // Started once with no token: a caller giving up waiting must not cancel the load for everyone else.
            return _load ??= Task.Run(LoadCoreAsync, CancellationToken.None);
        }
    }

    public void Dispose() => _writeGate.Dispose();

    private async Task LoadCoreAsync()
    {
        try
        {
            TryLoadUserWords();

            var assembly = typeof(HunspellSpellChecker).Assembly;
            await using var dictionary = assembly.GetManifestResourceStream(DICTIONARY_RESOURCE)
                ?? throw new InvalidOperationException("The embedded dictionary is missing.");
            await using var affix = assembly.GetManifestResourceStream(AFFIX_RESOURCE)
                ?? throw new InvalidOperationException("The embedded affix file is missing.");
            _words = await WordList.CreateFromStreamsAsync(dictionary, affix, CancellationToken.None);
            log.Info($"HunspellSpellChecker - loaded - UserWords={_user.Exact.Count}");
        }
        catch (Exception ex)
        {
            // Last-resort boundary for a third-party engine and embedded resources: any failure means spell check is
            // off, never a failed start-up. Logged with the exception so a malformed dictionary can be diagnosed.
            log.Error("HunspellSpellChecker - load failed; spell check is off this session", ex);
            return;
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Reads the user's words. False, leaving <c>_userLoaded</c> false, when the file exists but cannot be opened now;
    /// the next add tries again. Called by the load, then only under <c>_writeGate</c>.
    /// </summary>
    private bool TryLoadUserWords()
    {
        try
        {
            var (userWords, unreadable) = UserDictionary.Load(userDictionaryPath);
            _userUnreadable = unreadable;
            _user = UserWords.From(userWords);
            _userLoaded = true;
            if (unreadable)
            {
                log.Warn("HunspellSpellChecker - user dictionary unreadable - Action=ignored, backed up before the next add");
            }

            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log.Warn($"HunspellSpellChecker - user dictionary could not be opened; not replaced, read again on the next add - Error={ex.GetType().Name}");
            return false;
        }
    }

    /// <summary>Copies the unreadable file aside under a new timestamped name, so a second incident never loses the first backup.</summary>
    private void BackUpUnreadableFile()
    {
        if (!File.Exists(userDictionaryPath))
        {
            return;
        }

        var backup = userDictionaryPath + string.Format(CultureInfo.InvariantCulture, BACKUP_SUFFIX_FORMAT, DateTime.UtcNow);
        File.Copy(userDictionaryPath, backup, overwrite: false);
        log.Info("HunspellSpellChecker - user dictionary backed up - Reason=unreadable");
    }

    /// <summary>
    /// One immutable snapshot of the user's words: exact matches, plus all-lowercase words matched in any case
    /// (as Hunspell does, "notpad" also accepts "Notpad"; "NotPad" does not accept "notpad").
    /// </summary>
    private sealed class UserWords(FrozenSet<string> exact, FrozenSet<string> anyCase)
    {
        public static readonly UserWords Empty = new(FrozenSet<string>.Empty, FrozenSet<string>.Empty);

        public FrozenSet<string> Exact { get; } = exact;

        public static UserWords From(IEnumerable<string> words)
        {
            var exact = words.ToFrozenSet(StringComparer.Ordinal);
            var anyCase = exact.Where(w => !w.Any(char.IsUpper)).ToFrozenSet(StringComparer.OrdinalIgnoreCase);
            return new UserWords(exact, anyCase);
        }

        public bool Contains(ReadOnlySpan<char> word) =>
            Exact.Count > 0
            && (Exact.GetAlternateLookup<ReadOnlySpan<char>>().Contains(word)
                || anyCase.GetAlternateLookup<ReadOnlySpan<char>>().Contains(word));
    }
}
