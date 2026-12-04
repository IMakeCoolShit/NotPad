using System.Text;
using NotPad.Core.LargeFiles;
using Xunit;

namespace NotPad.Tests;

/// <summary>
/// Crash-safety of the in-place save: a save interrupted at any commit point must be completed exactly
/// by recovery, so the file is never left corrupt. Chunks are forced tiny so a small file still spans
/// many move steps.
/// </summary>
[Collection("SaveCrash")]
public sealed class HugeSaveCrashTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "notpad-crash-" + Guid.NewGuid().ToString("N"));

    public HugeSaveCrashTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        HugeTextDocument.CommitHookForTest = null;
        SaveJournal.ChunkBytes = 8 << 20;
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private sealed class TestCrash : Exception;

    private string Write(string content, Encoding? encoding = null)
    {
        var path = Path.Combine(_dir, "f-" + Guid.NewGuid().ToString("N") + ".txt");
        File.WriteAllText(path, content, encoding ?? new UTF8Encoding(false));
        return path;
    }

    private static string DocText(HugeTextDocument doc, bool finalNewline)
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

    private async Task RecoversAtEveryCrashPointAsync(string baseContent, Action<HugeTextDocument> edit)
    {
        SaveJournal.ChunkBytes = 24;   // tiny, so the move spans many chunks even on a small file

        // Each crash point is its own file and its own (async-local) hook. Nearly all the time is disk flushes, so
        // side by side a slow CI disk's latency overlaps instead of adding up past the hang timeout.
        var crashed = await Task.WhenAll(
            Enumerable.Range(0, 80).Select(crashAfter => Task.Run(() => CrashThenRecoverAsync(baseContent, edit, crashAfter))));

        // The hook is async-local: proof it reached the save, or every point would pass without crashing at all.
        Assert.True(crashed[0], "the save never crashed at the first commit point");
    }

    private async Task<bool> CrashThenRecoverAsync(string baseContent, Action<HugeTextDocument> edit, int crashAfter)
    {
        var path = Write(baseContent);
        var model = LargeFileModel.Open(path);
        await model.BuildIndexAsync(null, CancellationToken.None);
        var doc = new HugeTextDocument(model);

        edit(doc);
        var expected = DocText(doc, finalNewline: true);

        var commits = 0;
        HugeTextDocument.CommitHookForTest = () =>
        {
            if (++commits > crashAfter)
            {
                throw new TestCrash();
            }

            return default;
        };

        var crashed = false;
        try
        {
            await doc.SaveInPlaceAsync(CancellationToken.None);
        }
        catch (TestCrash)
        {
            // Simulated crash mid-save; the journal and a partly-written file are left behind.
            crashed = true;
        }

        HugeTextDocument.CommitHookForTest = null;
        model.Dispose();

        await HugeTextDocument.RecoverAsync(path, CancellationToken.None);

        var actual = File.ReadAllText(path, new UTF8Encoding(false));
        Assert.True(expected == actual, $"crashAfter={crashAfter}: expected {expected.Length} bytes, got {actual.Length}");
        Assert.False(SaveJournal.Exists(path), $"crashAfter={crashAfter}: journal not cleared after recovery");
        return crashed;
    }

    private static string ManyLines(int count)
    {
        var builder = new StringBuilder();
        for (var i = 0; i < count; i++)
        {
            builder.Append("line ").Append(i).Append(" of the original file content\n");
        }

        return builder.ToString();
    }

    [Fact]
    public Task FrontInsert_GrowMove_RecoversAtEveryCrashPointAsync() =>
        RecoversAtEveryCrashPointAsync(ManyLines(20), doc => doc.InsertLine(0, "a newly inserted long first line that grows the file and shifts the tail"));

    [Fact]
    public Task FrontDelete_ShrinkMove_RecoversAtEveryCrashPointAsync() =>
        RecoversAtEveryCrashPointAsync(ManyLines(20), doc => doc.DeleteLines(0, 2));

    [Fact]
    public Task SameLengthEdit_WritesOnly_RecoversAtEveryCrashPointAsync() =>
        RecoversAtEveryCrashPointAsync(ManyLines(20), doc => doc.ReplaceLine(5, "line X of the original file content"));

    [Fact]
    public Task MixedEdits_RecoverAtEveryCrashPointAsync() =>
        RecoversAtEveryCrashPointAsync(
            ManyLines(30),
            doc =>
            {
                doc.InsertLine(1, "inserted near the top, longer than a line, forcing a big shift");
                doc.DeleteLines(20, 3);
                doc.ReplaceLine(10, "changed");
            });
}
