using Xunit;

namespace NotPad.Tests;

/// <summary>The crash log keeps two bounded generations instead of growing forever.</summary>
public sealed class CrashLogTests : IDisposable
{
    private readonly string _scratch = Path.Combine(Path.GetTempPath(), "nx-crash-" + Guid.NewGuid().ToString("N"));

    public CrashLogTests() => Directory.CreateDirectory(_scratch);

    public void Dispose() => Directory.Delete(_scratch, recursive: true);

    [Fact]
    public void AppendCrashEntry_UnderTheCap_Appends()
    {
        var path = Path.Combine(_scratch, "crash.log");
        File.WriteAllText(path, "first");

        Program.AppendCrashEntry(path, "second");

        Assert.Equal("firstsecond", File.ReadAllText(path));
        Assert.False(File.Exists(path + ".1"));
    }

    [Fact]
    public void AppendCrashEntry_PastTheCap_RollsToDotOneAndStartsFresh()
    {
        var path = Path.Combine(_scratch, "crash.log");
        File.WriteAllText(path + ".1", "oldest");
        File.WriteAllText(path, new string('x', (int)Program.MAX_CRASH_LOG_BYTES));

        Program.AppendCrashEntry(path, "entry");

        Assert.Equal("entry", File.ReadAllText(path));
        Assert.Equal(Program.MAX_CRASH_LOG_BYTES, new FileInfo(path + ".1").Length);
    }
}
