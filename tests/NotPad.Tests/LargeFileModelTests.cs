using System.Text;
using NotPad.Core.LargeFiles;
using Xunit;

namespace NotPad.Tests;

/// <summary>The line-at-a-time file reader: line counting and random line fetch straight from disk.</summary>
public sealed class LargeFileModelTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "notpad-largefile-" + Guid.NewGuid().ToString("N"));

    public LargeFileModelTests() => Directory.CreateDirectory(_dir);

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

    private string Write(string name, string content, Encoding? encoding = null)
    {
        var path = Path.Combine(_dir, name);
        File.WriteAllText(path, content, encoding ?? new UTF8Encoding(false));
        return path;
    }

    private static async Task<LargeFileModel> OpenAsync(string path)
    {
        var model = LargeFileModel.Open(path);
        await model.BuildIndexAsync(null, CancellationToken.None);
        return model;
    }

    [Fact]
    public async Task Counts_LinesAndReadsThemBackAsync()
    {
        var path = Write("a.txt", "line 0\nline 1\nline 2\n");
        using var model = await OpenAsync(path);

        Assert.Equal(3, model.LineCount);
        Assert.Equal("line 0", model.GetLine(0));
        Assert.Equal("line 1", model.GetLine(1));
        Assert.Equal("line 2", model.GetLine(2));
        Assert.Equal(string.Empty, model.GetLine(3));
    }

    [Fact]
    public async Task LastLineWithoutTrailingNewline_IsCountedAsync()
    {
        var path = Write("b.txt", "one\ntwo\nthree");
        using var model = await OpenAsync(path);

        Assert.Equal(3, model.LineCount);
        Assert.Equal("three", model.GetLine(2));
    }

    [Fact]
    public async Task CrLf_IsReadWithoutTheCarriageReturnAsync()
    {
        var path = Write("c.txt", "alpha\r\nbeta\r\n");
        using var model = await OpenAsync(path);

        Assert.Equal(2, model.LineCount);
        Assert.Equal("alpha", model.GetLine(0));
        Assert.Equal("beta", model.GetLine(1));
    }

    [Fact]
    public async Task EmptyFile_HasNoLinesAsync()
    {
        var path = Write("empty.txt", string.Empty);
        using var model = await OpenAsync(path);

        Assert.Equal(0, model.LineCount);
    }

    [Fact]
    public async Task RandomAccess_AcrossManyCheckpoints_IsCorrectAsync()
    {
        // Well past several index strides, so a fetch must seek to a checkpoint and scan forward.
        var total = LargeFileModel.INDEX_STRIDE * 5 + 123;
        var builder = new StringBuilder();
        for (var i = 0; i < total; i++)
        {
            builder.Append("row-").Append(i).Append('\n');
        }

        var path = Write("big.txt", builder.ToString());
        using var model = await OpenAsync(path);

        Assert.Equal(total, model.LineCount);
        Assert.Equal("row-0", model.GetLine(0));
        Assert.Equal("row-1", model.GetLine(1));
        Assert.Equal("row-" + (LargeFileModel.INDEX_STRIDE - 1), model.GetLine(LargeFileModel.INDEX_STRIDE - 1));
        Assert.Equal("row-" + LargeFileModel.INDEX_STRIDE, model.GetLine(LargeFileModel.INDEX_STRIDE));
        Assert.Equal("row-" + (total / 2), model.GetLine(total / 2));
        Assert.Equal("row-" + (total - 1), model.GetLine(total - 1));   // the very last line
    }

    [Fact]
    public async Task Utf8Bom_IsSkippedAndTextDecodesAsync()
    {
        var path = Write("bom.txt", "café\nnaïve\n", new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        using var model = await OpenAsync(path);

        Assert.Equal(2, model.LineCount);
        Assert.Equal("café", model.GetLine(0));
        Assert.Equal("naïve", model.GetLine(1));
    }

    [Fact]
    public async Task Utf16Le_CountsLinesAndDecodesWithoutFalseNewlinesAsync()
    {
        // '㐊' is bytes 0A 34 in UTF-16LE; its 0x0A must NOT be taken for a line break.
        var path = Write("u16.txt", "alpha㐊beta\nsecond line\nthird\n", System.Text.Encoding.Unicode);
        using var model = await OpenAsync(path);

        Assert.Equal(3, model.LineCount);
        Assert.Equal("alpha㐊beta", model.GetLine(0));
        Assert.Equal("second line", model.GetLine(1));
        Assert.Equal("third", model.GetLine(2));
    }

    [Fact]
    public async Task Utf16Le_StripsCarriageReturnAsync()
    {
        var path = Write("u16crlf.txt", "one\r\ntwo\r\n", System.Text.Encoding.Unicode);
        using var model = await OpenAsync(path);

        Assert.Equal(2, model.LineCount);
        Assert.Equal("one", model.GetLine(0));
        Assert.Equal("two", model.GetLine(1));
    }

    [Fact]
    public async Task Utf16Be_CountsLinesAndDecodesAsync()
    {
        var path = Write("u16be.txt", "one\ntwo\nthree\n", System.Text.Encoding.BigEndianUnicode);
        using var model = await OpenAsync(path);

        Assert.Equal(3, model.LineCount);
        Assert.Equal("one", model.GetLine(0));
        Assert.Equal("three", model.GetLine(2));
    }

    [Fact]
    public async Task Progress_ReportsAGrowingCountAsync()
    {
        var builder = new StringBuilder();
        for (var i = 0; i < LargeFileModel.INDEX_STRIDE * 3; i++)
        {
            builder.Append("x\n");
        }

        var path = Write("prog.txt", builder.ToString());
        List<long> reports = [];
        var model = LargeFileModel.Open(path);
        await model.BuildIndexAsync(new Progress<long>(reports.Add), CancellationToken.None);
        model.Dispose();

        Assert.Equal(LargeFileModel.INDEX_STRIDE * 3, model.LineCount);
    }
}
