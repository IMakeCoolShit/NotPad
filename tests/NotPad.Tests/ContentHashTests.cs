using System.Text;
using NotPad.Core.Sync;
using Xunit;

namespace NotPad.Tests;

/// <summary>The sync content hash: text and file bytes hash alike, a BOM is ignored, a change is seen.</summary>
public sealed class ContentHashTests
{
    [Fact]
    public void Of_MatchesTheFileBytesWithOrWithoutBom()
    {
        const string text = "héllo\nwörld";
        var bytes = Encoding.UTF8.GetBytes(text);
        byte[] withBom = [.. Encoding.UTF8.Preamble, .. bytes];

        Assert.Equal(ContentHash.Of(text), ContentHash.OfFileBytes(bytes));
        Assert.Equal(ContentHash.Of(text), ContentHash.OfFileBytes(withBom));
        Assert.Equal(ContentHash.Of("\uFEFF" + text), ContentHash.Of(text));
    }

    [Fact]
    public void Of_DiffersForDifferentText()
    {
        Assert.NotEqual(ContentHash.Of("a"), ContentHash.Of("b"));
        Assert.NotEqual(ContentHash.Of("line\n"), ContentHash.Of("line\r\n"));
    }
}