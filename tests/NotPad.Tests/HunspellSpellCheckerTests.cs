using NotPad.Core;
using NotPad.Core.Spelling;
using Xunit;

namespace NotPad.Tests;

/// <summary>The real embedded en_US dictionary, plus the user dictionary file it keeps beside the data.</summary>
public sealed class HunspellSpellCheckerTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "notpad-spell-" + Guid.NewGuid().ToString("N"));

    public HunspellSpellCheckerTests() => Directory.CreateDirectory(_dir);

    private string UserPath => Path.Combine(_dir, AppConstants.USER_DICTIONARY_FILE_NAME);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private HunspellSpellChecker NewChecker() => new(UserPath, NullLogSink.Instance);

    [Fact]
    public async Task LoadAsync_ThenKnownWordIsCorrectAsync()
    {
        using var checker = NewChecker();
        await checker.LoadAsync();

        Assert.True(checker.IsReady);
        Assert.True(checker.IsCorrect("hello"));
        Assert.True(checker.IsCorrect("Hello"));
        Assert.True(checker.IsCorrect("don't"));
    }

    [Fact]
    public async Task MisspeltWord_IsIncorrectAndHasSuggestionsAsync()
    {
        using var checker = NewChecker();
        await checker.LoadAsync();

        Assert.False(checker.IsCorrect("helo"));
        var suggestions = await checker.SuggestAsync("helo");
        Assert.Contains("hello", suggestions);
        Assert.True(suggestions.Count <= AppConstants.MAX_SPELL_SUGGESTIONS);
    }

    [Fact]
    public async Task NotReady_TreatsEverythingAsCorrectAsync()
    {
        using var checker = NewChecker();

        Assert.False(checker.IsReady);
        Assert.True(checker.IsCorrect("qwzxv"));
        Assert.Empty(await checker.SuggestAsync("qwzxv"));
    }

    [Fact]
    public async Task AddToUserDictionary_PersistsAcrossInstancesAsync()
    {
        using (var first = NewChecker())
        {
            await first.LoadAsync();
            Assert.False(first.IsCorrect("notpadish"));

            var changed = 0;
            first.Changed += (_, _) => changed++;
            Assert.True(await first.AddToUserDictionaryAsync("notpadish"));

            Assert.True(first.IsCorrect("notpadish"));
            Assert.True(first.IsCorrect("Notpadish"));   // a lowercase user word also accepts its capitalised form
            Assert.Equal(1, changed);
        }

        using var second = NewChecker();
        await second.LoadAsync();
        Assert.True(second.IsCorrect("notpadish"));
        Assert.Equal("notpadish\n", await File.ReadAllTextAsync(UserPath));
    }

    [Fact]
    public async Task AddToUserDictionary_RejectsWhitespaceAndOverLengthAsync()
    {
        using var checker = NewChecker();

        Assert.False(await checker.AddToUserDictionaryAsync("two words"));
        Assert.False(await checker.AddToUserDictionaryAsync(" "));
        Assert.False(await checker.AddToUserDictionaryAsync(new string('x', AppConstants.MAX_USER_WORD_LENGTH + 1)));
        Assert.False(File.Exists(UserPath));
    }

    [Fact]
    public async Task UnreadableUserDictionary_IsBackedUpBeforeFirstWriteAsync()
    {
        byte[] garbage = [0x61, 0x0A, 0xFF, 0xFE, 0x0A];
        await File.WriteAllBytesAsync(UserPath, garbage);

        using var checker = NewChecker();
        await checker.LoadAsync();
        Assert.True(await checker.AddToUserDictionaryAsync("zorblat"));

        var backup = Assert.Single(Directory.GetFiles(_dir, AppConstants.USER_DICTIONARY_FILE_NAME + ".bad-*"));
        Assert.Equal(garbage, await File.ReadAllBytesAsync(backup));
        Assert.Equal("zorblat\n", await File.ReadAllTextAsync(UserPath));

        // A second add rewrites the now-valid file and makes no further backup.
        Assert.True(await checker.AddToUserDictionaryAsync("quibblex"));
        Assert.Equal(garbage, await File.ReadAllBytesAsync(Assert.Single(Directory.GetFiles(_dir, AppConstants.USER_DICTIONARY_FILE_NAME + ".bad-*"))));
    }

    [Fact]
    public async Task LockedUserDictionary_IsNeverOverwrittenAndIsReadAgainOnTheNextAddAsync()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;   // FileShare.None only locks a file on Windows
        }

        await File.WriteAllTextAsync(UserPath, "alpha\nbeta\n");
        using var checker = NewChecker();

        await using (new FileStream(UserPath, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            await checker.LoadAsync();
            Assert.False(await checker.AddToUserDictionaryAsync("gamma"));
        }

        Assert.Equal("alpha\nbeta\n", await File.ReadAllTextAsync(UserPath));
        Assert.Empty(Directory.GetFiles(_dir, AppConstants.USER_DICTIONARY_FILE_NAME + ".bad*"));

        Assert.True(await checker.AddToUserDictionaryAsync("gamma"));
        Assert.Equal("alpha\nbeta\ngamma\n", await File.ReadAllTextAsync(UserPath));
        Assert.True(checker.IsCorrect("alpha"));
    }

    [Fact]
    public async Task LoadAsync_IsIdempotentAsync()
    {
        using var checker = NewChecker();
        var changed = 0;
        checker.Changed += (_, _) => changed++;

        var first = checker.LoadAsync();
        var second = checker.LoadAsync();
        Assert.Same(first, second);

        await first;
        await checker.LoadAsync();
        Assert.Equal(1, changed);
    }
}
