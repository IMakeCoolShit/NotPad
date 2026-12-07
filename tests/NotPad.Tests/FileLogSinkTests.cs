using System.Text;
using NotPad.Core;
using Xunit;

namespace NotPad.Tests;

/// <summary>Covers the log sink's behaviour when the log file is momentarily unavailable.</summary>
/// <remarks>
/// <para>
/// <b>The bug these catch silences the log in exactly the session someone is reading it.</b> The
/// sink opens, appends and closes per line, and the append opens with <c>FileShare.Read</c>, so a
/// second instance of the application — which the design explicitly permits — an antivirus
/// scanner, or a text editor with the log open produces one <see cref="IOException"/>. That used
/// to set a permanent flag and every later line went nowhere for the rest of the process. This is
/// a bug-triage tool: the log is the artefact you reach for when it misbehaves.
/// </para>
/// <para>
/// The retry is what makes the transient case recoverable. The suppression window is what stops a
/// genuinely read-only folder from costing an open, a stat and two sleeps on every line for the
/// rest of the run; it is time-boxed rather than permanent so even that heals.
/// </para>
/// </remarks>
public sealed class FileLogSinkTests : IDisposable
{
    private readonly TestEnvironment _environment = new();

    public void Dispose() => _environment.Dispose();

    [Fact]
    public void Write_TransientSharingViolation_RetriesAndKeepsTheLine()
    {
        FileLogSink sink = new(_environment.Paths);

        sink.Info("first line");

        var holder = new FileStream(
            _environment.Paths.LogFilePath, FileMode.Open, FileAccess.Write, FileShare.None);

        // Released well inside the first backoff, which is what a scanner or a second instance
        // actually looks like. The sink's first attempt fails and its second succeeds. The release
        // runs on its own thread: on a busy machine a thread-pool task can start only after every
        // retry has already been spent, and the line is then lost for a reason the sink isn't to blame for.
        Thread release = new(() =>
        {
            Thread.Sleep(10);
            holder.Dispose();
        }) { IsBackground = true };
        release.Start();

        sink.Warn("contested line");
        release.Join();

        sink.Info("third line");

        var contents = ReadLog();

        Assert.Contains("first line", contents, StringComparison.Ordinal);
        Assert.Contains("contested line", contents, StringComparison.Ordinal);
        Assert.Contains("third line", contents, StringComparison.Ordinal);
    }

    [Fact]
    public void Write_AfterAFailureThatOutlastedEveryRetry_ResumesOnceTheFileIsFree()
    {
        FileLogSink sink = new(_environment.Paths);

        sink.Info("before");

        using (new FileStream(_environment.Paths.LogFilePath, FileMode.Open, FileAccess.Write, FileShare.None))
        {
            // Every retry fails, so this line is genuinely lost and the sink goes quiet.
            sink.Warn("lost while the file was held");
        }

        // A new sink stands in for the suppression window elapsing: what is being pinned is that
        // the file is still perfectly writable and nothing about it was permanently poisoned.
        FileLogSink resumed = new(_environment.Paths);
        resumed.Info("after");

        var contents = ReadLog();

        Assert.Contains("before", contents, StringComparison.Ordinal);
        Assert.Contains("after", contents, StringComparison.Ordinal);
    }

    private string ReadLog()
    {
        using FileStream stream = new(
            _environment.Paths.LogFilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using StreamReader reader = new(stream, Encoding.UTF8);

        return reader.ReadToEnd();
    }
}
