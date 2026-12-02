using NotPad.Core.LargeFiles;
using Xunit;

namespace NotPad.Tests;

/// <summary>Character-level editing on the document: insert, delete range, and extract range.</summary>
public sealed class HugeTextEditTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "notpad-edit-" + Guid.NewGuid().ToString("N"));

    public HugeTextEditTests() => Directory.CreateDirectory(_dir);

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

    private async Task<HugeTextDocument> OpenAsync(string content)
    {
        var path = Path.Combine(_dir, "f.txt");
        File.WriteAllText(path, content);
        var model = LargeFileModel.Open(path);
        await model.BuildIndexAsync(null, CancellationToken.None);
        return new HugeTextDocument(model);
    }

    private static string[] Lines(HugeTextDocument doc)
    {
        var lines = new string[doc.LineCount];
        for (long i = 0; i < doc.LineCount; i++)
        {
            lines[i] = doc.GetLine(i);
        }

        return lines;
    }

    [Fact]
    public async Task InsertText_WithinALine_MovesTheCaretAsync()
    {
        var doc = await OpenAsync("hello world\n");

        var caret = doc.InsertText(0, 5, " brave");

        Assert.Equal(["hello brave world"], Lines(doc));
        Assert.Equal((0L, 11), caret);
    }

    [Fact]
    public async Task InsertText_WithNewlines_SplitsIntoLinesAsync()
    {
        var doc = await OpenAsync("abcdef\n");

        var caret = doc.InsertText(0, 3, "X\nY\nZ");

        Assert.Equal(["abcX", "Y", "Zdef"], Lines(doc));
        Assert.Equal((2L, 1), caret);
    }

    [Fact]
    public async Task DeleteRange_WithinALineAsync()
    {
        var doc = await OpenAsync("hello brave world\n");

        var caret = doc.DeleteRange(0, 5, 0, 11);

        Assert.Equal(["hello world"], Lines(doc));
        Assert.Equal((0L, 5), caret);
    }

    [Fact]
    public async Task DeleteRange_AcrossLines_JoinsThemAsync()
    {
        var doc = await OpenAsync("first line\nsecond line\nthird line\n");

        var caret = doc.DeleteRange(0, 6, 2, 6);

        Assert.Equal(["first line"], Lines(doc));
        Assert.Equal((0L, 6), caret);
    }

    [Fact]
    public async Task GetTextRange_AcrossLinesAsync()
    {
        var doc = await OpenAsync("alpha\nbeta\ngamma\n");

        Assert.Equal("pha\nbeta\ngam", doc.GetTextRange(0, 2, 2, 3, maxChars: 1000));
        Assert.Equal("et", doc.GetTextRange(1, 1, 1, 3, maxChars: 1000));
    }

    [Fact]
    public async Task GetTextRange_ReturnsNullWhenTooLargeAsync()
    {
        var doc = await OpenAsync("alpha\nbeta\ngamma\ndelta\n");

        Assert.Null(doc.GetTextRange(0, 0, 3, 5, maxChars: 3));
    }

    [Fact]
    public async Task Insert_ThenSave_RoundTripsAsync()
    {
        var path = Path.Combine(_dir, "rt.txt");
        File.WriteAllText(path, "one\ntwo\n");
        var model = LargeFileModel.Open(path);
        await model.BuildIndexAsync(null, CancellationToken.None);
        var doc = new HugeTextDocument(model);

        doc.InsertText(0, 3, " and a half\nextra");
        await doc.SaveInPlaceAsync(CancellationToken.None);
        model.Dispose();

        Assert.Equal("one and a half\nextra\ntwo\n", File.ReadAllText(path));
    }
}
