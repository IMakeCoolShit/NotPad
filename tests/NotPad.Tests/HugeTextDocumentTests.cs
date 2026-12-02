using System.Text;
using NotPad.Core.LargeFiles;
using Xunit;

namespace NotPad.Tests;

/// <summary>The editable piece-table document: edits, undo, and in-place save that keeps unedited bytes.</summary>
public sealed class HugeTextDocumentTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "notpad-doc-" + Guid.NewGuid().ToString("N"));

    public HugeTextDocumentTests() => Directory.CreateDirectory(_dir);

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

    private static async Task<(LargeFileModel Model, HugeTextDocument Doc)> OpenAsync(string path)
    {
        var model = LargeFileModel.Open(path);
        await model.BuildIndexAsync(null, CancellationToken.None);
        return (model, new HugeTextDocument(model));
    }

    private static string[] AllLines(HugeTextDocument doc)
    {
        var lines = new string[doc.LineCount];
        for (long i = 0; i < doc.LineCount; i++)
        {
            lines[i] = doc.GetLine(i);
        }

        return lines;
    }

    [Fact]
    public async Task ReadsLinesUnchangedBeforeAnyEditAsync()
    {
        var (model, doc) = await OpenAsync(Write("one\ntwo\nthree\n"));
        using var _ = model;

        Assert.Equal(3, doc.LineCount);
        Assert.Equal(["one", "two", "three"], AllLines(doc));
        Assert.False(doc.IsModified);
    }

    [Fact]
    public async Task ReplaceLine_ChangesOnlyThatLineAsync()
    {
        var (model, doc) = await OpenAsync(Write("one\ntwo\nthree\n"));
        using var _ = model;

        doc.ReplaceLine(1, "TWO");

        Assert.Equal(["one", "TWO", "three"], AllLines(doc));
        Assert.True(doc.IsModified);
    }

    [Fact]
    public async Task InsertAndDelete_ChangeTheLineCountAsync()
    {
        var (model, doc) = await OpenAsync(Write("a\nb\nc\n"));
        using var _ = model;

        doc.InsertLine(1, "inserted");
        Assert.Equal(["a", "inserted", "b", "c"], AllLines(doc));

        doc.DeleteLines(2, 1);
        Assert.Equal(["a", "inserted", "c"], AllLines(doc));
    }

    [Fact]
    public async Task SplitAndJoin_WorkAsync()
    {
        var (model, doc) = await OpenAsync(Write("hello world\nsecond\n"));
        using var _ = model;

        doc.SplitLine(0, 5);
        Assert.Equal(["hello", " world", "second"], AllLines(doc));

        doc.JoinWithNext(0);
        Assert.Equal(["hello world", "second"], AllLines(doc));
    }

    [Fact]
    public async Task Undo_RestoresPreviousStateAsync()
    {
        var (model, doc) = await OpenAsync(Write("a\nb\nc\n"));
        using var _ = model;

        doc.ReplaceLine(0, "X");
        doc.DeleteLines(2, 1);
        Assert.Equal(["X", "b"], AllLines(doc));

        doc.Undo();
        Assert.Equal(["X", "b", "c"], AllLines(doc));

        doc.Undo();
        Assert.Equal(["a", "b", "c"], AllLines(doc));
        Assert.False(doc.IsModified);

        doc.Redo();
        Assert.Equal(["X", "b", "c"], AllLines(doc));
    }

    [Fact]
    public async Task Save_WritesEditsBackToTheSamePathAsync()
    {
        var path = Write("one\ntwo\nthree\n");
        var (model, doc) = await OpenAsync(path);

        doc.ReplaceLine(1, "TWO");
        doc.InsertLine(3, "four");
        await doc.SaveInPlaceAsync(CancellationToken.None);
        model.Dispose();

        Assert.Equal("one\nTWO\nthree\nfour\n", File.ReadAllText(path, new UTF8Encoding(false)));
    }

    [Fact]
    public async Task Save_PreservesUneditedBytesAndTrailingNewlineAbsenceAsync()
    {
        // No trailing newline on the last line.
        var path = Write("alpha\nbeta\ngamma");
        var (model, doc) = await OpenAsync(path);

        doc.ReplaceLine(0, "ALPHA");
        await doc.SaveInPlaceAsync(CancellationToken.None);
        model.Dispose();

        Assert.Equal("ALPHA\nbeta\ngamma", File.ReadAllText(path, new UTF8Encoding(false)));
    }

    [Fact]
    public async Task Save_AppendingToNoFinalNewline_AddsSeparatorAsync()
    {
        var path = Write("alpha\nbeta");   // no trailing newline
        var (model, doc) = await OpenAsync(path);

        doc.InsertLine(2, "gamma");        // append after the last line
        await doc.SaveInPlaceAsync(CancellationToken.None);
        model.Dispose();

        Assert.Equal("alpha\nbeta\ngamma", File.ReadAllText(path, new UTF8Encoding(false)));
    }

    [Fact]
    public async Task Save_PreservesCrlfLineEndingsAsync()
    {
        var path = Write("one\r\ntwo\r\nthree\r\n");
        var (model, doc) = await OpenAsync(path);

        doc.ReplaceLine(1, "TWO");
        await doc.SaveInPlaceAsync(CancellationToken.None);
        model.Dispose();

        Assert.Equal("one\r\nTWO\r\nthree\r\n", File.ReadAllText(path, new UTF8Encoding(false)));
    }

    [Fact]
    public async Task Save_KeepsUtf8BomAsync()
    {
        var path = Write("head\ntail\n", new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        var (model, doc) = await OpenAsync(path);

        doc.ReplaceLine(0, "HEAD");
        await doc.SaveInPlaceAsync(CancellationToken.None);
        model.Dispose();

        var bytes = File.ReadAllBytes(path);
        Assert.True(bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF);
        Assert.Equal("HEAD\ntail\n", File.ReadAllText(path, new UTF8Encoding(false)).TrimStart('﻿'));
    }

    [Fact]
    public async Task Save_Utf16_PreservesEncodingBomAndNewlinesAsync()
    {
        var path = Write("one\ntwo\nthree\n", Encoding.Unicode);   // UTF-16LE with BOM
        var (model, doc) = await OpenAsync(path);

        doc.ReplaceLine(1, "TWO");
        doc.InsertLine(3, "four");
        await doc.SaveInPlaceAsync(CancellationToken.None);
        model.Dispose();

        Assert.Equal("one\nTWO\nthree\nfour\n", File.ReadAllText(path, Encoding.Unicode));
        var bytes = File.ReadAllBytes(path);
        Assert.True(bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE);   // UTF-16LE BOM intact
    }

    [Fact]
    public async Task Edit_AndSave_AcrossManyCheckpointsAsync()
    {
        var builder = new StringBuilder();
        var total = LargeFileModel.INDEX_STRIDE * 3 + 40;
        for (var i = 0; i < total; i++)
        {
            builder.Append("row ").Append(i).Append('\n');
        }

        var path = Write(builder.ToString());
        var (model, doc) = await OpenAsync(path);

        var deep = LargeFileModel.INDEX_STRIDE * 2 + 5;
        Assert.Equal("row " + deep, doc.GetLine(deep));
        doc.ReplaceLine(deep, "CHANGED DEEP LINE");
        await doc.SaveInPlaceAsync(CancellationToken.None);
        model.Dispose();

        var reread = File.ReadAllLines(path);
        Assert.Equal("row 0", reread[0]);
        Assert.Equal("CHANGED DEEP LINE", reread[deep]);
        Assert.Equal("row " + (total - 1), reread[total - 1]);
    }

    [Fact]
    public async Task IsUnchangedFromOriginal_ClearsAfterUndoAndAfterManualRevertAsync()
    {
        var path = Write("alpha\nbeta\ngamma\ndelta\n");
        var (model, doc) = await OpenAsync(path);
        using var _ = model;

        Assert.True(doc.IsUnchangedFromOriginal);              // freshly opened

        doc.InsertText(1, 4, "X");                             // "betaX"
        Assert.Equal("betaX", doc.GetLine(1));
        Assert.False(doc.IsUnchangedFromOriginal);             // real change

        // Manual revert (NOT undo): delete the inserted character by hand.
        doc.DeleteRange(1, 4, 1, 5);
        Assert.Equal("beta", doc.GetLine(1));
        Assert.True(doc.IsUnchangedFromOriginal);              // content matches the file again

        // A fresh edit then Ctrl+Z-style undo also clears it.
        doc.InsertText(2, 0, "Z");
        Assert.False(doc.IsUnchangedFromOriginal);
        doc.Undo();
        Assert.True(doc.IsUnchangedFromOriginal);
    }

    [Fact]
    public async Task IsUnchangedFromOriginal_FalseWhenLineCountDiffersAsync()
    {
        var path = Write("one\ntwo\nthree\n");
        var (model, doc) = await OpenAsync(path);
        using var _ = model;

        doc.InsertText(0, 3, "\nEXTRA");                      // adds a line
        Assert.False(doc.IsUnchangedFromOriginal);
    }
}
