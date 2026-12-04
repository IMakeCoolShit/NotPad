using System.Text;
using NotPad.Core.LargeFiles;
using Xunit;

namespace NotPad.Tests;

/// <summary>Streaming search over a huge file: forward, backward, wrapping and across checkpoints.</summary>
public sealed class HugeFileSearchTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "notpad-search-" + Guid.NewGuid().ToString("N"));

    public HugeFileSearchTests() => Directory.CreateDirectory(_dir);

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

    private async Task<(LargeFileModel Model, HugeFileSearch Search)> OpenAsync(string content, Encoding? encoding = null)
    {
        var path = Path.Combine(_dir, "f.txt");
        File.WriteAllText(path, content, encoding ?? new UTF8Encoding(false));
        var model = LargeFileModel.Open(path);
        await model.BuildIndexAsync(null, CancellationToken.None);
        return (model, new HugeFileSearch(model));
    }

    [Fact]
    public async Task FindNext_FindsFirstOccurrenceAsync()
    {
        var (model, search) = await OpenAsync("alpha beta\ngamma beta delta\n");
        using var _ = model;

        var hit = await search.FindNextAsync("beta", 0, 0, matchCase: true, wrap: false, CancellationToken.None);

        Assert.NotNull(hit);
        Assert.Equal(0, hit!.Value.Line);
        Assert.Equal(6, hit.Value.Column);
        Assert.Equal(4, hit.Value.Length);
    }

    [Fact]
    public async Task FindNext_SkipsPastTheCursorToTheNextLineAsync()
    {
        var (model, search) = await OpenAsync("alpha beta\ngamma beta delta\n");
        using var _ = model;

        var hit = await search.FindNextAsync("beta", 0, 7, matchCase: true, wrap: false, CancellationToken.None);

        Assert.NotNull(hit);
        Assert.Equal(1, hit!.Value.Line);
        Assert.Equal(6, hit.Value.Column);
    }

    [Fact]
    public async Task FindNext_IsCaseInsensitiveWhenAskedAsync()
    {
        var (model, search) = await OpenAsync("The Quick BROWN Fox\n");
        using var _ = model;

        var hit = await search.FindNextAsync("brown", 0, 0, matchCase: false, wrap: false, CancellationToken.None);

        Assert.NotNull(hit);
        Assert.Equal(0, hit!.Value.Line);
        Assert.Equal(10, hit.Value.Column);
    }

    [Fact]
    public async Task FindNext_ReturnsNullWhenAbsentAsync()
    {
        var (model, search) = await OpenAsync("nothing to see here\n");
        using var _ = model;

        var hit = await search.FindNextAsync("absent", 0, 0, matchCase: true, wrap: false, CancellationToken.None);

        Assert.Null(hit);
    }

    [Fact]
    public async Task FindNext_WrapsToTheTopAsync()
    {
        var (model, search) = await OpenAsync("needle here\nand more text\n");
        using var _ = model;

        // Start past the only match; without wrap nothing, with wrap it comes back round.
        Assert.Null(await search.FindNextAsync("needle", 1, 0, matchCase: true, wrap: false, CancellationToken.None));

        var wrapped = await search.FindNextAsync("needle", 1, 0, matchCase: true, wrap: true, CancellationToken.None);
        Assert.NotNull(wrapped);
        Assert.Equal(0, wrapped!.Value.Line);
        Assert.Equal(0, wrapped.Value.Column);
    }

    [Fact]
    public async Task FindPrevious_FindsTheLastMatchBeforeTheCursorAsync()
    {
        var (model, search) = await OpenAsync("x match one\ny match two\nz match three\n");
        using var _ = model;

        var hit = await search.FindPreviousAsync("match", 2, 0, matchCase: true, wrap: false, CancellationToken.None);

        Assert.NotNull(hit);
        Assert.Equal(1, hit!.Value.Line);
        Assert.Equal(2, hit.Value.Column);
    }

    [Fact]
    public async Task Find_WorksAcrossManyCheckpointsAsync()
    {
        var total = LargeFileModel.INDEX_STRIDE * 4 + 500;
        var builder = new StringBuilder();
        for (var i = 0; i < total; i++)
        {
            builder.Append("row ").Append(i).Append('\n');
        }

        // A unique marker deep past several checkpoints.
        var markerLine = LargeFileModel.INDEX_STRIDE * 3 + 17;
        builder.Insert(0, string.Empty);
        var lines = builder.ToString().Split('\n');
        lines[markerLine] = "here is the UNIQUEMARKER value";
        var (model, search) = await OpenAsync(string.Join('\n', lines));
        using var _ = model;

        var hit = await search.FindNextAsync("UNIQUEMARKER", 0, 0, matchCase: true, wrap: false, CancellationToken.None);

        Assert.NotNull(hit);
        Assert.Equal(markerLine, hit!.Value.Line);
        Assert.Equal(12, hit.Value.Column);
        Assert.Equal("here is the UNIQUEMARKER value", model.GetLine(markerLine));
    }

    [Fact]
    public async Task ByteScan_ReportsCharacterColumnAcrossMultibyteAsync()
    {
        // "café " is 5 characters but 6 UTF-8 bytes (é is two bytes); the fast byte scan must still
        // report the character column, not the byte offset.
        var (model, search) = await OpenAsync("café LONGWORD here\n");
        using var _ = model;

        var hit = await search.FindNextAsync("LONGWORD", 0, 0, matchCase: true, wrap: false, CancellationToken.None);

        Assert.NotNull(hit);
        Assert.Equal(0, hit!.Value.Line);
        Assert.Equal(5, hit.Value.Column);
    }

    [Fact]
    public async Task CountMatches_CountsEveryOccurrenceAsync()
    {
        var (model, search) = await OpenAsync("cat dog cat\ncat mouse\nno match here\ncat cat\n");
        using var _ = model;

        Assert.Equal(5, await search.CountMatchesAsync("cat", matchCase: true, CancellationToken.None));
        Assert.Equal(0, await search.CountMatchesAsync("zebra", matchCase: true, CancellationToken.None));
    }

    [Fact]
    public async Task CountMatches_AcrossManyChunksInParallelAsync()
    {
        var builder = new StringBuilder();
        var expected = 0;
        for (var i = 0; i < LargeFileModel.INDEX_STRIDE * 6; i++)
        {
            if (i % 3 == 0)
            {
                builder.Append("row ").Append(i).Append(" TARGET here\n");
                expected++;
            }
            else
            {
                builder.Append("row ").Append(i).Append(" plain\n");
            }
        }

        var (model, search) = await OpenAsync(builder.ToString());
        using var _ = model;

        Assert.Equal(expected, await search.CountMatchesAsync("TARGET", matchCase: true, CancellationToken.None));
    }

    [Fact]
    public async Task CountMatches_SelfOverlappingMatchAtReadBoundaryCountedOnceAsync()
    {
        // "aaa" spans the 64 KiB read boundary; the "aa" counted before it must not be counted again after it.
        var (model, search) = await OpenAsync(new string('x', (1 << 16) - 2) + "aaa\n");
        using var _ = model;

        Assert.Equal(1, await search.CountMatchesAsync("aa", matchCase: true, CancellationToken.None));
    }

    [Fact]
    public async Task CountMatches_CaseInsensitiveFallbackAsync()
    {
        var (model, search) = await OpenAsync("Cat CAT cat\ncAt\n");
        using var _ = model;

        Assert.Equal(4, await search.CountMatchesAsync("cat", matchCase: false, CancellationToken.None));
    }

    [Fact]
    public async Task Find_HandlesOverlappingPrefixesAsync()
    {
        var (model, search) = await OpenAsync("aaabaaa aaaa\n");
        using var _ = model;

        var hit = await search.FindNextAsync("aaaa", 0, 0, matchCase: true, wrap: false, CancellationToken.None);

        Assert.NotNull(hit);
        Assert.Equal(0, hit!.Value.Line);
        Assert.Equal(8, hit.Value.Column);
    }

    [Fact]
    public async Task FindNextInRange_StaysWithinLineRangeAsync()
    {
        // hit on lines 0,1,2,3; range restricted to 1..2
        var (model, search) = await OpenAsync("hit a\nhit b\nhit c\nhit d\n");
        using var _ = model;

        var hit = await search.FindNextInRangeAsync("hit", 0, 0, startLine: 1, endLine: 2, matchCase: true, CancellationToken.None);
        Assert.NotNull(hit);
        Assert.Equal(1, hit!.Value.Line);

        // From the end of line 2, it wraps back to line 1 (never line 0 or 3).
        var wrapped = await search.FindNextInRangeAsync("hit", 2, 5, startLine: 1, endLine: 2, matchCase: true, CancellationToken.None);
        Assert.NotNull(wrapped);
        Assert.Equal(1, wrapped!.Value.Line);
    }

    [Fact]
    public async Task CountInRangeLines_CountsOnlyTheRangeAsync()
    {
        var (model, search) = await OpenAsync("hit\nhit\nhit\nhit\n");
        using var _ = model;

        var inRange = await search.CountInRangeLinesAsync("hit", startLine: 1, endLine: 2, matchCase: true, CancellationToken.None);
        Assert.Equal(2, inRange);

        var all = await search.CountMatchesAsync("hit", matchCase: true, CancellationToken.None);
        Assert.Equal(4, all);
    }
}
