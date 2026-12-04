using NotPad.Core.LargeFiles;
using NotPad.Core.Notes;
using NotPad.Views.Controls;
using Xunit;

namespace NotPad.Tests;

/// <summary>Replacing text inside a line moves the fonts of the text around it, so styling stays on its characters.</summary>
public sealed class InLineReplaceFormatTests
{
    private static readonly FontSpec _font = new("Arial", null);

    [Fact]
    public void ReplaceAll_ShiftsTheRunAfterTheMatch()
    {
        var doc = WithRun("cat and dog", 8, 11);

        PlainTextSearch.ReplaceAll(doc, "cat", "tiger", new FindOptions(false, false, false));

        Assert.Equal("tiger and dog", doc.GetLine(0));
        Assert.Equal([new FontRun(10, 13, _font)], doc.GetFormat(0)!.Runs);
    }

    [Fact]
    public void ToggleLinePrefix_ShiftsTheRunsBothWays()
    {
        var doc = WithRun("x = 1", 4, 5);

        LineOps.ToggleLinePrefix(doc, 0, 0, "// ");
        Assert.Equal("// x = 1", doc.GetLine(0));
        Assert.Equal([new FontRun(7, 8, _font)], doc.GetFormat(0)!.Runs);

        LineOps.ToggleLinePrefix(doc, 0, 0, "// ");
        Assert.Equal("x = 1", doc.GetLine(0));
        Assert.Equal([new FontRun(4, 5, _font)], doc.GetFormat(0)!.Runs);
    }

    [Fact]
    public void RenameLinks_ShiftsTheRunAfterTheLink()
    {
        var doc = WithRun("[a] see", 4, 7);

        LineOps.RenameLinks(doc, "a", "abc");

        Assert.Equal("[abc] see", doc.GetLine(0));
        Assert.Equal([new FontRun(6, 9, _font)], doc.GetFormat(0)!.Runs);
    }

    /// <summary>A one-line note whose <c>[start, end)</c> has a font.</summary>
    private static InMemoryDocument WithRun(string text, int start, int end)
    {
        var doc = new InMemoryDocument(text);
        doc.SetFormats(0, [new LineFormat(default, [new FontRun(start, end, _font)])]);
        return doc;
    }
}
