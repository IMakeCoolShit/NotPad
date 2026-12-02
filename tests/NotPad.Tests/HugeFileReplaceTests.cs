using System.Text;
using NotPad.Core.LargeFiles;
using Xunit;

namespace NotPad.Tests;

/// <summary>Whole-file replace: the in-place same-length path and the streaming rewrite path.</summary>
public sealed class HugeFileReplaceTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "notpad-replace-" + Guid.NewGuid().ToString("N"));

    public HugeFileReplaceTests() => Directory.CreateDirectory(_dir);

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

    private string Write(string content, Encoding? encoding = null)
    {
        var path = Path.Combine(_dir, "f.txt");
        File.WriteAllText(path, content, encoding ?? new UTF8Encoding(false));
        return path;
    }

    private static async Task<long> ReplaceAsync(string path, string find, string replace, bool matchCase)
    {
        var model = LargeFileModel.Open(path);
        await model.BuildIndexAsync(null, CancellationToken.None);
        var count = await new HugeFileReplace(model).ReplaceAllAsync(find, replace, matchCase, CancellationToken.None);
        model.Dispose();
        return count;
    }

    [Fact]
    public async Task InPlace_SameLength_ReplacesEveryOccurrenceAsync()
    {
        var path = Write("the cat sat on the cat mat\ncat\n");
        var count = await ReplaceAsync(path, "cat", "dog", matchCase: true);

        Assert.Equal(3, count);
        Assert.Equal("the dog sat on the dog mat\ndog\n", File.ReadAllText(path, new UTF8Encoding(false)));
    }

    [Fact]
    public async Task Rewrite_Longer_ShiftsTheTailAsync()
    {
        var path = Write("a cat and a cat\n");
        var count = await ReplaceAsync(path, "cat", "leopard", matchCase: true);

        Assert.Equal(2, count);
        Assert.Equal("a leopard and a leopard\n", File.ReadAllText(path, new UTF8Encoding(false)));
    }

    [Fact]
    public async Task Rewrite_Shorter_ShiftsTheTailAsync()
    {
        var path = Write("leopard here leopard there\n");
        var count = await ReplaceAsync(path, "leopard", "cat", matchCase: true);

        Assert.Equal(2, count);
        Assert.Equal("cat here cat there\n", File.ReadAllText(path, new UTF8Encoding(false)));
    }

    [Fact]
    public async Task NoMatch_LeavesTheFileUntouchedAsync()
    {
        var path = Write("nothing to change here\n");
        var before = File.ReadAllBytes(path);

        var count = await ReplaceAsync(path, "absent", "x", matchCase: true);

        Assert.Equal(0, count);
        Assert.Equal(before, File.ReadAllBytes(path));
    }

    [Fact]
    public async Task CaseInsensitive_ReplacesRegardlessOfCaseAsync()
    {
        var path = Write("Cat CAT cat\n");
        var count = await ReplaceAsync(path, "cat", "dog", matchCase: false);

        Assert.Equal(3, count);
        Assert.Equal("dog dog dog\n", File.ReadAllText(path, new UTF8Encoding(false)));
    }

    [Fact]
    public async Task Rewrite_KeepsTheUtf8BomAsync()
    {
        var path = Write("find me\n", new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        var count = await ReplaceAsync(path, "find", "found", matchCase: true);

        Assert.Equal(1, count);
        var bytes = File.ReadAllBytes(path);
        Assert.True(bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF);
        Assert.Equal("found me\n", File.ReadAllText(path, new UTF8Encoding(false)).TrimStart('﻿'));
    }

    [Fact]
    public async Task BoundarySpanningMatch_IsReplacedAsync()
    {
        // A match that straddles the streaming window boundary must still be caught.
        var filler = new string('x', (1 << 16) - 2);
        var path = Write(filler + "NEEDLE" + filler + "\n");
        var count = await ReplaceAsync(path, "NEEDLE", "FOUND", matchCase: true);

        Assert.Equal(1, count);
        Assert.Equal(filler + "FOUND" + filler + "\n", File.ReadAllText(path, new UTF8Encoding(false)));
    }

    [Fact]
    public async Task InPlace_AcrossManyCheckpoints_ReplacesAllAsync()
    {
        var builder = new StringBuilder();
        var expected = new StringBuilder();
        for (var i = 0; i < LargeFileModel.INDEX_STRIDE * 3; i++)
        {
            builder.Append("id=cat row ").Append(i).Append('\n');
            expected.Append("id=dog row ").Append(i).Append('\n');
        }

        var path = Write(builder.ToString());
        var count = await ReplaceAsync(path, "cat", "dog", matchCase: true);

        Assert.Equal(LargeFileModel.INDEX_STRIDE * 3, count);
        Assert.Equal(expected.ToString(), File.ReadAllText(path, new UTF8Encoding(false)));
    }
}
