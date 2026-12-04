using System.Text;
using NotPad.Core.LargeFiles;
using Xunit;

namespace NotPad.Tests;

/// <summary>
/// Randomised stress of the in-place, no-temp save: random edit sequences are applied and the saved
/// file must byte-for-byte match the document, however the shifts overlap.
/// </summary>
public sealed class HugeTextInPlaceSaveTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "notpad-inplace-" + Guid.NewGuid().ToString("N"));

    public HugeTextInPlaceSaveTests() => Directory.CreateDirectory(_dir);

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

    private string Write(string content)
    {
        var path = Path.Combine(_dir, "f-" + Guid.NewGuid().ToString("N") + ".txt");
        File.WriteAllText(path, content, new UTF8Encoding(false));
        return path;
    }

    private static string Expected(HugeTextDocument doc, bool finalNewline)
    {
        if (doc.LineCount == 0)
        {
            return string.Empty;
        }

        var builder = new StringBuilder();
        for (long i = 0; i < doc.LineCount; i++)
        {
            builder.Append(doc.GetLine(i));
            if (i < doc.LineCount - 1 || finalNewline)
            {
                builder.Append('\n');
            }
        }

        return builder.ToString();
    }

    private static void ApplyRandomEdit(HugeTextDocument doc, Random random)
    {
        var count = doc.LineCount;
        if (count == 0)
        {
            doc.InsertLine(0, "seed " + random.Next(1000));
            return;
        }

        var line = (long)random.Next((int)count);
        switch (random.Next(6))
        {
            case 0:
                doc.ReplaceLine(line, "R" + new string('x', random.Next(0, 30)));   // varying length
                break;
            case 1:
                doc.InsertLine(line, "INS" + random.Next(100000));
                break;
            case 2:
                doc.DeleteLines(line, 1);
                break;
            case 3:
                doc.SplitLine(line, random.Next(0, doc.GetLine(line).Length + 1));
                break;
            case 4 when line + 1 < count:
                doc.JoinWithNext(line);
                break;
            default:
                doc.ReplaceLine(line, doc.GetLine(line) + " tail");   // grow
                break;
        }
    }

    private async Task RoundTripAsync(int lineCount, bool finalNewline, int edits, int seed)
    {
        var builder = new StringBuilder();
        for (var i = 0; i < lineCount; i++)
        {
            builder.Append("original line ").Append(i).Append(" content");
            if (i < lineCount - 1 || finalNewline)
            {
                builder.Append('\n');
            }
        }

        var path = Write(builder.ToString());
        var model = LargeFileModel.Open(path);
        await model.BuildIndexAsync(null, CancellationToken.None);
        var doc = new HugeTextDocument(model);

        var random = new Random(seed);
        for (var e = 0; e < edits; e++)
        {
            ApplyRandomEdit(doc, random);
        }

        var expected = Expected(doc, finalNewline);
        await doc.SaveInPlaceAsync(CancellationToken.None);
        model.Dispose();

        var actual = File.ReadAllText(path, new UTF8Encoding(false));
        Assert.Equal(expected, actual);
    }

    [Fact]
    public async Task Random_SmallFiles_ManyEditSequencesRoundTripAsync()
    {
        // Each save flushes to disk several times, almost all of this test's time; side by side, a slow CI
        // disk's flush latency overlaps instead of adding up past the hang timeout.
        await Task.WhenAll(Enumerable.Range(0, 250).Select(seed =>
            Task.Run(() => RoundTripAsync(lineCount: 6 + (seed % 25), finalNewline: seed % 2 == 0, edits: 1 + (seed % 8), seed))));
    }

    [Fact]
    public async Task Random_AcrossCheckpoints_LargeRunsMoveCorrectlyAsync()
    {
        // Files past a checkpoint, so edits leave huge unedited runs that must shift within the file.
        for (var seed = 0; seed < 12; seed++)
        {
            await RoundTripAsync(lineCount: LargeFileModel.INDEX_STRIDE * 2 + 30, finalNewline: seed % 2 == 0, edits: 2 + (seed % 4), seed * 7 + 1);
        }
    }

    [Fact]
    public async Task MixedInsertNearTop_DeleteNearBottom_RoundTripsAsync()
    {
        var builder = new StringBuilder();
        for (var i = 0; i < 40; i++)
        {
            builder.Append("line ").Append(i).Append('\n');
        }

        var path = Write(builder.ToString());
        var model = LargeFileModel.Open(path);
        await model.BuildIndexAsync(null, CancellationToken.None);
        var doc = new HugeTextDocument(model);

        doc.InsertLine(2, "a much much much longer inserted line near the top");   // grows early
        doc.DeleteLines(35, 3);                                                    // shrinks near bottom
        doc.ReplaceLine(20, "short");                                              // shrinks in the middle

        var expected = Expected(doc, finalNewline: true);
        await doc.SaveInPlaceAsync(CancellationToken.None);
        model.Dispose();

        Assert.Equal(expected, File.ReadAllText(path, new UTF8Encoding(false)));
    }

    [Fact]
    public async Task NoTempFilesAreLeftBehindAsync()
    {
        var path = Write("one\ntwo\nthree\n");
        var model = LargeFileModel.Open(path);
        await model.BuildIndexAsync(null, CancellationToken.None);
        var doc = new HugeTextDocument(model);

        doc.InsertLine(1, "inserted a longer line to force a shift");
        await doc.SaveInPlaceAsync(CancellationToken.None);
        model.Dispose();

        // Only the original file should exist in the directory - no temp/scratch copies.
        var files = Directory.GetFiles(_dir);
        Assert.Single(files);
        Assert.Equal(path, files[0]);
    }
}
