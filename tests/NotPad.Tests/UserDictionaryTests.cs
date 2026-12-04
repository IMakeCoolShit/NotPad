using NotPad.Core;
using NotPad.Core.Spelling;
using Xunit;

namespace NotPad.Tests;

/// <summary>The user dictionary file format: strict UTF-8 in, sorted one-per-line out.</summary>
public sealed class UserDictionaryTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "notpad-userdict-" + Guid.NewGuid().ToString("N"));

    public UserDictionaryTests() => Directory.CreateDirectory(_dir);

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

    [Fact]
    public void Load_InvalidUtf8_ReturnsEmptyAndUnreadable()
    {
        var path = Path.Combine(_dir, AppConstants.USER_DICTIONARY_FILE_NAME);
        File.WriteAllBytes(path, [0x77, 0x6F, 0x72, 0x64, 0x0A, 0xC3, 0x28, 0x0A]);   // "word\n" then an invalid sequence

        var (words, unreadable) = UserDictionary.Load(path);

        Assert.Empty(words);
        Assert.True(unreadable);
    }

    [Fact]
    public void Load_MissingFile_IsEmptyAndReadable()
    {
        var (words, unreadable) = UserDictionary.Load(Path.Combine(_dir, "absent.txt"));
        Assert.Empty(words);
        Assert.False(unreadable);
    }

    [Fact]
    public void Load_SkipsBlankLines()
    {
        var path = Path.Combine(_dir, AppConstants.USER_DICTIONARY_FILE_NAME);
        File.WriteAllText(path, "alpha\r\n\r\n  \nbeta\n");

        var (words, unreadable) = UserDictionary.Load(path);

        Assert.False(unreadable);
        Assert.Equal(["alpha", "beta"], words.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void Load_InvalidLines_KeepsTheValidWordsAndIsUnreadable()
    {
        // The next add rewrites the file from what was kept, so the dropped lines must be backed up first.
        var path = Path.Combine(_dir, AppConstants.USER_DICTIONARY_FILE_NAME);
        File.WriteAllText(path, "alpha\r\ntwo words\n" + new string('x', AppConstants.MAX_USER_WORD_LENGTH + 1) + "\nbeta\n");

        var (words, unreadable) = UserDictionary.Load(path);

        Assert.True(unreadable);
        Assert.Equal(["alpha", "beta"], words.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void Load_TrailingWhitespace_KeepsTheWord()
    {
        var path = Path.Combine(_dir, AppConstants.USER_DICTIONARY_FILE_NAME);
        File.WriteAllText(path, "alpha \nbeta\t\r\n gamma\n");

        var (words, unreadable) = UserDictionary.Load(path);

        Assert.False(unreadable);
        Assert.Equal(["alpha", "beta", "gamma"], words.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void Serialize_SortsOrdinalOnePerLine()
    {
        Assert.Equal("Zeta\nalpha\nbeta\n", UserDictionary.Serialize(["beta", "alpha", "Zeta"]));
        Assert.Equal(string.Empty, UserDictionary.Serialize([]));
    }

    [Theory]
    [InlineData("word", true)]
    [InlineData("", false)]
    [InlineData("two words", false)]
    [InlineData("tab\tword", false)]
    public void IsValidWord_RejectsEmptyAndWhitespace(string word, bool valid)
    {
        Assert.Equal(valid, UserDictionary.IsValidWord(word));
    }
}
