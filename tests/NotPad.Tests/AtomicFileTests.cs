using System.Text;
using NotPad.Core.Storage;
using Xunit;

namespace NotPad.Tests;

/// <summary>The temp-and-swap writer, including the variant that keeps the file it replaced.</summary>
public sealed class AtomicFileTests : IDisposable
{
    private static readonly UTF8Encoding _utf8 = new(encoderShouldEmitUTF8Identifier: false);

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "notpad-atomic-" + Guid.NewGuid().ToString("N"));

    public AtomicFileTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException exception)
        {
            Console.Error.WriteLine($"AtomicFileTests - cleanup skipped - Error={exception.GetType().Name}");
        }
    }

    [Fact]
    public async Task WriteAllTextKeepingReplacedAsync_KeepsTheReplacedFileAsync()
    {
        var target = Path.Combine(_dir, "note.md");
        var backup = Path.Combine(_dir, ".note.md.replaced");
        await File.WriteAllTextAsync(target, "theirs", _utf8);

        var kept = await AtomicFile.WriteAllTextKeepingReplacedAsync(target, "ours", _utf8, backup, CancellationToken.None);

        Assert.True(kept);
        Assert.Equal("ours", await File.ReadAllTextAsync(target, _utf8));
        Assert.Equal("theirs", await File.ReadAllTextAsync(backup, _utf8));
    }

    [Fact]
    public async Task WriteAllTextKeepingReplacedAsync_NewFile_TakesNoBackupAsync()
    {
        var target = Path.Combine(_dir, "new.md");
        var backup = Path.Combine(_dir, ".new.md.replaced");

        var kept = await AtomicFile.WriteAllTextKeepingReplacedAsync(target, "ours", _utf8, backup, CancellationToken.None);

        Assert.False(kept);
        Assert.Equal("ours", await File.ReadAllTextAsync(target, _utf8));
        Assert.False(File.Exists(backup));
    }
}
