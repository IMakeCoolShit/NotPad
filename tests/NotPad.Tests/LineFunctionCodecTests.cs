using NotPad.Core.LargeFiles;
using NotPad.Core.Notes;
using Xunit;

namespace NotPad.Tests;

/// <summary>The stored form of line functions: encoding, the self-healing decode, remap and equivalence.</summary>
public sealed class LineFunctionCodecTests
{
    [Fact]
    public void Encode_NoFunctions_IsNull() =>
        Assert.Null(LineFunctionCodec.Encode(["a", "b"], [LineFunction.None, LineFunction.None]));

    [Fact]
    public void Encode_WritesSortedIndexCodeHashEntries()
    {
        string[] lines = ["buy milk", "x", "call mum", "note", "review"];
        LineFunction[] functions = [LineFunction.ToDo, LineFunction.None, LineFunction.Done, LineFunction.Comment, LineFunction.InReview];

        var encoded = LineFunctionCodec.Encode(lines, functions);

        Assert.Equal(
            $"0:t:{LineFunctionCodec.HashOf("buy milk")};2:d:{LineFunctionCodec.HashOf("call mum")};"
            + $"3:c:{LineFunctionCodec.HashOf("note")};4:r:{LineFunctionCodec.HashOf("review")}",
            encoded);
    }

    [Fact]
    public void Encode_BlankLine_UsesDash() =>
        Assert.Equal("1:p:-", LineFunctionCodec.Encode(["a", "   "], [LineFunction.None, LineFunction.InProgress]));

    [Fact]
    public void Decode_Null_IsNullAndExact()
    {
        Assert.Null(LineFunctionCodec.Decode(null, ["a"], out var exact));
        Assert.True(exact);
        Assert.Null(LineFunctionCodec.Decode(string.Empty, ["a"], out exact));
        Assert.True(exact);
    }

    [Fact]
    public void Decode_RoundTripsEveryFunction()
    {
        string[] lines = ["a", "b", "c", "d", "e", "f", ""];
        LineFunction[] functions =
        [
            LineFunction.ToDo, LineFunction.InProgress, LineFunction.InReview, LineFunction.Done, LineFunction.Comment,
            LineFunction.None, LineFunction.ToDo
        ];

        var decoded = LineFunctionCodec.Decode(LineFunctionCodec.Encode(lines, functions), lines, out var exact);

        Assert.True(exact);
        Assert.Equal(functions, decoded);
    }

    [Theory]
    [InlineData("x:t:00000000")]
    [InlineData("1:z:00000000")]
    [InlineData("1:t")]
    [InlineData("-1:t:-")]
    [InlineData("1:t:ABCDEF01")]
    [InlineData("1:tt:-")]
    [InlineData(";;")]
    public void Decode_MalformedEntries_AreSkipped(string malformed)
    {
        string[] lines = ["keep", "other"];
        var good = $"0:t:{LineFunctionCodec.HashOf("keep")}";

        var decoded = LineFunctionCodec.Decode(malformed + ";" + good, lines, out var exact);

        Assert.False(exact);
        Assert.Equal([LineFunction.ToDo, LineFunction.None], decoded);
    }

    [Fact]
    public void Decode_DuplicateIndex_FirstWins()
    {
        string[] lines = ["a"];
        var hash = LineFunctionCodec.HashOf("a");

        var decoded = LineFunctionCodec.Decode($"0:t:{hash};0:d:{hash}", lines, out var exact);

        Assert.False(exact);
        Assert.Equal([LineFunction.ToDo], decoded);
    }

    [Fact]
    public void Decode_LineMovedDown_IsRelocatedAndNotExact()
    {
        var encoded = LineFunctionCodec.Encode(["buy milk", "b"], [LineFunction.ToDo, LineFunction.None]);

        var decoded = LineFunctionCodec.Decode(encoded, ["new", "lines", "buy milk", "b"], out var exact);

        Assert.False(exact);
        Assert.Equal([LineFunction.None, LineFunction.None, LineFunction.ToDo, LineFunction.None], decoded);
    }

    [Fact]
    public void Decode_TwoCandidates_PicksTheNearest()
    {
        var encoded = $"3:d:{LineFunctionCodec.HashOf("same")}";

        var decoded = LineFunctionCodec.Decode(encoded, ["same", "x", "y", "z", "same"], out _);

        Assert.Equal([LineFunction.None, LineFunction.None, LineFunction.None, LineFunction.None, LineFunction.Done], decoded);
    }

    [Fact]
    public void Decode_TwoCandidatesAtTheSameDistance_PicksTheLower()
    {
        var encoded = $"2:d:{LineFunctionCodec.HashOf("same")}";

        var decoded = LineFunctionCodec.Decode(encoded, ["x", "same", "y", "same"], out _);

        Assert.Equal([LineFunction.None, LineFunction.Done, LineFunction.None, LineFunction.None], decoded);
    }

    [Fact]
    public void Decode_BlankEntryMismatch_IsDropped()
    {
        var decoded = LineFunctionCodec.Decode("1:t:-", ["a", "text now", ""], out var exact);

        Assert.False(exact);
        Assert.Null(decoded);
    }

    [Fact]
    public void Decode_EditedLine_LosesItsFunction()
    {
        var encoded = LineFunctionCodec.Encode(["buy milk", "call"], [LineFunction.ToDo, LineFunction.Done]);

        var decoded = LineFunctionCodec.Decode(encoded, ["buy oat milk", "call"], out var exact);

        Assert.False(exact);
        Assert.Equal([LineFunction.None, LineFunction.Done], decoded);
    }

    [Theory]
    [InlineData("")]
    [InlineData("a")]
    [InlineData("a\n")]
    [InlineData("a\r\nb")]
    [InlineData("a\rb")]
    [InlineData("\n\n")]
    public void SplitLines_MatchesInMemoryDocument(string content)
    {
        var document = new InMemoryDocument(content);

        var lines = LineFunctionCodec.SplitLines(content);

        Assert.Equal(document.LineCount, lines.Length);
        for (var i = 0; i < lines.Length; i++)
        {
            Assert.Equal(document.GetLine(i), lines[i]);
        }
    }

    [Fact]
    public void Remap_NullIn_NullOut()
    {
        Assert.Null(LineFunctionCodec.Remap("a", null, "b"));
        Assert.Null(LineFunctionCodec.Remap("a", string.Empty, "b"));
    }

    [Fact]
    public void Remap_LineInsertedAbove_FunctionFollows()
    {
        var encoded = LineFunctionCodec.Encode(["task", "x"], [LineFunction.ToDo, LineFunction.None]);

        var remapped = LineFunctionCodec.Remap("task\nx", encoded, "new\ntask\nx");

        Assert.Equal($"1:t:{LineFunctionCodec.HashOf("task")}", remapped);
    }

    [Fact]
    public void Reencode_SameLineCount_KeepsIndexesWithNewHashes()
    {
        var encoded = LineFunctionCodec.Encode(["see [[Old]]", "x"], [LineFunction.ToDo, LineFunction.None]);

        var reencoded = LineFunctionCodec.Reencode("see [[Old]]\nx", encoded, "see [[New]]\nx");

        Assert.Equal($"0:t:{LineFunctionCodec.HashOf("see [[New]]")}", reencoded);
    }

    [Fact]
    public void Reencode_DifferentLineCount_Remaps()
    {
        var encoded = LineFunctionCodec.Encode(["a", "task"], [LineFunction.None, LineFunction.Done]);

        var reencoded = LineFunctionCodec.Reencode("a\ntask", encoded, "a\nb\ntask");

        Assert.Equal($"2:d:{LineFunctionCodec.HashOf("task")}", reencoded);
    }

    [Fact]
    public void Equivalent_StaleAndFreshEncodings_AreEquivalent()
    {
        var fresh = LineFunctionCodec.Encode(["x", "task"], [LineFunction.None, LineFunction.ToDo]);
        var stale = $"0:t:{LineFunctionCodec.HashOf("task")}";

        Assert.True(LineFunctionCodec.Equivalent("x\ntask", fresh, stale));
        Assert.True(LineFunctionCodec.Equivalent("x\ntask", null, null));
        Assert.False(LineFunctionCodec.Equivalent("x\ntask", fresh, null));
        Assert.False(LineFunctionCodec.Equivalent("x\ntask", fresh, $"1:d:{LineFunctionCodec.HashOf("task")}"));
    }

    [Fact]
    public void HashOf_IsStableAndBlankAware()
    {
        Assert.Equal(LineFunctionCodec.HashOf("hello"), LineFunctionCodec.HashOf("hello"));
        Assert.NotEqual(LineFunctionCodec.HashOf("hello"), LineFunctionCodec.HashOf("hellO"));
        Assert.Equal("-", LineFunctionCodec.HashOf(string.Empty));
        Assert.Equal("-", LineFunctionCodec.HashOf(" \t "));

        // FNV-1a 32 of "a": the offset basis XOR 0x61, times the prime.
        Assert.Equal("e40c292c", LineFunctionCodec.HashOf("a"));
        Assert.Matches("^[0-9a-f]{8}$", LineFunctionCodec.HashOf("any text"));
    }

    [Fact]
    public void TryDecodeExact_InPlace_IsTrue()
    {
        var encoded = LineFunctionCodec.Encode(["a", "b"], [LineFunction.ToDo, LineFunction.None]);

        Assert.True(LineFunctionCodec.TryDecodeExact(encoded, ["a", "b"], out var functions));
        Assert.Equal([LineFunction.ToDo, LineFunction.None], functions);
        Assert.True(LineFunctionCodec.TryDecodeExact(null, ["a"], out var none));
        Assert.Null(none);
    }

    [Theory]
    [InlineData("x\na")]        // the entry's line moved: no relocation in strict mode
    [InlineData("b\nb")]        // the line changed
    public void TryDecodeExact_AnyMiss_IsFalse(string content)
    {
        var encoded = LineFunctionCodec.Encode(["a"], [LineFunction.ToDo]);

        Assert.False(LineFunctionCodec.TryDecodeExact(encoded, LineFunctionCodec.SplitLines(content), out var functions));
        Assert.Null(functions);
    }

    [Fact]
    public void Decode_ReportsRelocatedLines()
    {
        var encoded = LineFunctionCodec.Encode(["a", "b"], [LineFunction.ToDo, LineFunction.Done]);

        var functions = LineFunctionCodec.Decode(encoded, ["new", "a", "b"], out var exact, out var relocated);

        Assert.False(exact);
        Assert.Equal([LineFunction.None, LineFunction.ToDo, LineFunction.Done], functions);
        Assert.Equal([false, true, true], relocated!);

        LineFunctionCodec.Decode(encoded, ["a", "b"], out _, out var none);
        Assert.Null(none);
    }

    [Fact]
    public void Decode_ManyIdenticalLinesAllMoved_IsNearLinear()
    {
        // 50,000 identical function lines pushed down past 50,000 other lines: every entry misses and relocates.
        const int count = 50_000;
        var lines = Enumerable.Repeat("call", count).ToArray();
        var encoded = LineFunctionCodec.Encode(lines, Enumerable.Repeat(LineFunction.ToDo, count).ToArray());
        string[] shifted = [.. Enumerable.Repeat("top", count), .. lines];
        var watch = System.Diagnostics.Stopwatch.StartNew();

        var functions = LineFunctionCodec.Decode(encoded, shifted, out var exact);

        Assert.InRange(watch.ElapsedMilliseconds, 0, 5_000);
        Assert.False(exact);
        Assert.NotNull(functions);
        Assert.Equal(count, functions.Count(function => function == LineFunction.ToDo));
        Assert.Equal(LineFunction.None, functions[count - 1]);
    }
}
