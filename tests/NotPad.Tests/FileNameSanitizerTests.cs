using NotPad.Core;
using Xunit;

namespace NotPad.Tests;

/// <summary>Covers the path-traversal boundary and the file-name legality rules.</summary>
/// <remarks>
/// <para>
/// <see cref="FileNameSanitizer.IsSafeStoredName"/> is the whitelist that decides whether a
/// string from the database may be joined onto the attachments directory. The bug it exists to
/// stop is a tampered or corrupted <c>attachments.file_name</c> value containing
/// <c>..\..\Windows\System32</c>, so the traversal cases below are the security tests, not
/// cosmetics.
/// </para>
/// <para>
/// <see cref="FileNameSanitizer.ToSafeFileName"/> is the cosmetic half — it fills in a Save-As
/// dialog. Its failure mode is subtler: Windows silently strips a trailing dot or space when
/// creating a file and then cannot find the file again by the name it was asked for.
/// </para>
/// </remarks>
public sealed class FileNameSanitizerTests
{
    private const string VALID_GUID_HEX = "0123456789abcdef0123456789abcdef";

    [Theory]
    [InlineData(".png")]
    [InlineData(".jpg")]
    [InlineData(".jpeg")]
    [InlineData(".gif")]
    [InlineData(".bmp")]
    [InlineData(".webp")]
    [InlineData(".nxrec")]
    public void IsSafeStoredName_GuidPlusWhitelistedExtension_IsAccepted(string extension)
    {
        Assert.True(FileNameSanitizer.IsSafeStoredName(VALID_GUID_HEX + extension));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("..")]
    [InlineData("../" + VALID_GUID_HEX + ".png")]
    [InlineData("..\\" + VALID_GUID_HEX + ".png")]
    [InlineData("sub/" + VALID_GUID_HEX + ".png")]
    [InlineData("C:\\Windows\\System32\\evil.png")]
    [InlineData("/etc/passwd")]
    [InlineData(VALID_GUID_HEX + ".exe")]
    [InlineData(VALID_GUID_HEX + ".png.exe")]
    [InlineData(VALID_GUID_HEX + ".PNG")]
    [InlineData("0123456789ABCDEF0123456789ABCDEF.png")]
    [InlineData("short.png")]
    [InlineData(VALID_GUID_HEX + "extra.png")]
    [InlineData(VALID_GUID_HEX)]
    [InlineData("0123456789abcdef0123456789abcdeg.png")]
    public void IsSafeStoredName_AnythingOtherThanTheGeneratedShape_IsRejected(string? fileName)
    {
        Assert.False(FileNameSanitizer.IsSafeStoredName(fileName));
    }

    [Fact]
    public void CreateStoredName_ProducesANameItsOwnValidatorAccepts()
    {
        var fileName = FileNameSanitizer.CreateStoredName(Guid.NewGuid(), ".PNG");

        Assert.True(FileNameSanitizer.IsSafeStoredName(fileName), "the generator and the validator must agree, including on case");
    }

    [Fact]
    public void CreateStoredName_ExtensionOutsideTheWhitelist_Throws()
    {
        Assert.Throws<ArgumentException>(() => FileNameSanitizer.CreateStoredName(Guid.NewGuid(), ".exe"));
    }

    [Theory]
    [InlineData("a/b", "a_b.txt")]
    [InlineData("a\\b", "a_b.txt")]
    [InlineData("a:b", "a_b.txt")]
    [InlineData("a*b?c", "a_b_c.txt")]
    [InlineData("../../etc/passwd", ".._.._etc_passwd.txt")]
    [InlineData("///", "___.txt")]
    public void ToSafeFileName_PathAndWildcardCharacters_AreNeutralised(string displayName, string expected)
    {
        Assert.Equal(expected, FileNameSanitizer.ToSafeFileName(displayName, ".txt"));
    }

    [Theory]
    [InlineData("clip.mp4", ".mp4", "clip.mp4")]
    [InlineData("Clip.MP4", ".mp4", "Clip.mp4")]
    [InlineData("Recording 1", ".mp4", "Recording 1.mp4")]
    [InlineData("notes.txt", ".png", "notes.txt.png")]
    public void ToSafeAttachmentFileName_DoesNotRepeatTheExtension(string displayName, string extension, string expected)
    {
        Assert.Equal(expected, FileNameSanitizer.ToSafeAttachmentFileName(displayName, extension));
    }

    [Fact]
    public void ToSafeFileName_ControlCharacters_AreDropped()
    {
        Assert.Equal("report.txt", FileNameSanitizer.ToSafeFileName("re\u0000po\u0007rt\u001b", ".txt"));
    }

    [Theory]
    [InlineData("CON")]
    [InlineData("con")]
    [InlineData("PRN")]
    [InlineData("AUX")]
    [InlineData("NUL")]
    [InlineData("COM1")]
    [InlineData("LPT9")]
    public void ToSafeFileName_ReservedDeviceName_IsReplaced(string displayName)
    {
        var result = FileNameSanitizer.ToSafeFileName(displayName, ".txt");

        Assert.Equal("untitled.txt", result);
    }

    [Theory]
    [InlineData("notes...")]
    [InlineData("notes   ")]
    [InlineData("notes . . ")]
    public void ToSafeFileName_TrailingDotsAndSpaces_AreTrimmed(string displayName)
    {
        var result = FileNameSanitizer.ToSafeFileName(displayName, ".txt");

        Assert.False(result.Contains(". ", StringComparison.Ordinal));
        Assert.StartsWith("notes", result, StringComparison.Ordinal);
        Assert.EndsWith(".txt", result, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("..")]
    [InlineData(".")]
    [InlineData("....")]
    public void ToSafeFileName_NothingUsableSurvives_FallsBackToUntitled(string displayName)
    {
        Assert.Equal("untitled.txt", FileNameSanitizer.ToSafeFileName(displayName, ".txt"));
    }

    [Fact]
    public void ToSafeFileName_OverLongName_IsTruncatedButKeepsItsExtension()
    {
        var result = FileNameSanitizer.ToSafeFileName(new string('x', 500), ".txt");

        Assert.Equal(124, result.Length);
        Assert.EndsWith(".txt", result, StringComparison.Ordinal);
    }

    [Fact]
    public void ToSafeFileName_CutAtAnEmoji_NeverLeavesHalfOfIt()
    {
        var result = FileNameSanitizer.ToSafeFileName(new string('x', 119) + "\U0001F600 tail", ".md");

        Assert.Equal(new string('x', 119) + ".md", result);
    }

    [Fact]
    public void ToSafeFileName_UnpairedSurrogates_AreDroppedAndPairsKept()
    {
        // Built in code, not as InlineData: test-case serialisation would turn a lone half into U+FFFD first.
        Assert.Equal("ab.md", FileNameSanitizer.ToSafeFileName("a\uD83Db", ".md"));
        Assert.Equal("ab.md", FileNameSanitizer.ToSafeFileName("a\uDE00b", ".md"));
        Assert.Equal("a\U0001F600b.md", FileNameSanitizer.ToSafeFileName("a\U0001F600b", ".md"));
    }

    [Fact]
    public void ToSafeFileName_ExtensionWithoutALeadingDot_StillProducesOne()
    {
        Assert.Equal("notes.txt", FileNameSanitizer.ToSafeFileName("notes", "txt"));
    }

    [Fact]
    public void ToSafeFileName_NoExtension_ReturnsTheBareName()
    {
        Assert.Equal("notes", FileNameSanitizer.ToSafeFileName("notes", ""));
    }
}
