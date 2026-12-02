using System.IO.Pipes;
using System.Text;
using NotPad.Core;
using NotPad.Core.Instance;
using Xunit;

namespace NotPad.Tests;

/// <summary>One running copy per data folder, and a second copy's command line reaching it over the pipe.</summary>
/// <remarks>Each test uses its own key, so the lock files and pipe names never collide with a running NotPad.</remarks>
public sealed class SingleInstanceChannelTests
{
    private const int CONNECT_TIMEOUT_MS = 5000;

    private static readonly TimeSpan _forwardTimeout = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan _queueWait = TimeSpan.FromSeconds(5);

    [Fact]
    public void FirstAcquire_IsPrimary_SecondIsNot()
    {
        var key = NewKey();
        using var first = SingleInstanceChannel.Acquire(key);
        using var second = SingleInstanceChannel.Acquire(key);

        Assert.True(first.IsPrimary);
        Assert.False(second.IsPrimary);
    }

    [Fact]
    public async Task Forward_QuickNote_ReachesThePrimaryAsync()
    {
        var key = NewKey();
        using var primary = SingleInstanceChannel.Acquire(key);
        var queued = WaitForCommandAsync(primary);
        primary.StartListening();
        using var secondary = SingleInstanceChannel.Acquire(key);

        Assert.True(secondary.TryForward(new InstanceCommand(InstanceCommandKind.QuickNote, Path: null), _forwardTimeout));

        var command = await queued;
        Assert.Equal(InstanceCommandKind.QuickNote, command.Kind);
        Assert.Null(command.Path);
    }

    [Fact]
    public async Task Forward_OpenPath_CarriesTheFullPathAsync()
    {
        var key = NewKey();
        var path = Path.Combine(Path.GetTempPath(), "notpad tests", "aé file.txt");
        using var primary = SingleInstanceChannel.Acquire(key);
        var queued = WaitForCommandAsync(primary);
        primary.StartListening();
        using var secondary = SingleInstanceChannel.Acquire(key);

        Assert.True(secondary.TryForward(new InstanceCommand(InstanceCommandKind.Open, path), _forwardTimeout));

        Assert.Equal(new InstanceCommand(InstanceCommandKind.Open, path), await queued);
    }

    [Fact]
    public async Task MalformedOrOversizedMessage_IsDroppedAsync()
    {
        var key = NewKey();
        using var primary = SingleInstanceChannel.Acquire(key);
        RecordingLog log = new();
        primary.Log = log;
        var queued = WaitForCommandAsync(primary);
        primary.StartListening();

        await SendRawAsync(primary.PipeName, Encoding.UTF8.GetBytes("format-disk\tsecret payload\n"));
        await SendRawAsync(primary.PipeName, Encoding.UTF8.GetBytes("open\trelative-path.txt\n"));
        await SendRawAsync(primary.PipeName, Encoding.UTF8.GetBytes("show" + new string('x', 5000)));

        // A good message after the bad ones proves the listener survived them.
        await SendRawAsync(primary.PipeName, Encoding.UTF8.GetBytes("show\n"));

        Assert.Equal(InstanceCommandKind.Show, (await queued).Kind);
        Assert.False(primary.TryDequeue(out _));
        Assert.Equal(3, log.Lines.Count(line => line.Contains("message dropped", StringComparison.Ordinal)));
        Assert.DoesNotContain(
            log.Lines,
            line => line.Contains("secret", StringComparison.Ordinal) || line.Contains("relative", StringComparison.Ordinal));
    }

    [Fact]
    public void DifferentKeys_AreIndependent()
    {
        using var first = SingleInstanceChannel.Acquire(NewKey());
        using var second = SingleInstanceChannel.Acquire(NewKey());

        Assert.True(first.IsPrimary);
        Assert.True(second.IsPrimary);
    }

    [Fact]
    public void AfterThePrimaryIsDisposed_ANewOneCanAcquire()
    {
        var key = NewKey();
        var first = SingleInstanceChannel.Acquire(key);
        first.StartListening();
        first.Dispose();

        using var second = SingleInstanceChannel.Acquire(key);

        Assert.True(second.IsPrimary);
    }

    [Fact]
    public void Forward_NoListener_FailsWithinTheTimeout()
    {
        var key = NewKey();
        using var primary = SingleInstanceChannel.Acquire(key);
        using var secondary = SingleInstanceChannel.Acquire(key);
        var started = Environment.TickCount64;

        var forwarded = secondary.TryForward(new InstanceCommand(InstanceCommandKind.Show, Path: null), TimeSpan.FromMilliseconds(300));

        Assert.False(forwarded);
        Assert.InRange(Environment.TickCount64 - started, 0, CONNECT_TIMEOUT_MS);
    }

    [Fact]
    public void BuildCommand_FlagFileOrNothing()
    {
        var file = Path.GetTempFileName();
        try
        {
            Assert.Equal(
                InstanceCommandKind.QuickNote,
                SingleInstanceChannel.BuildCommand([file, SingleInstanceChannel.QUICK_NOTE_ARGUMENT]).Kind);
            Assert.Equal(
                new InstanceCommand(InstanceCommandKind.Open, Path.GetFullPath(file)),
                SingleInstanceChannel.BuildCommand(["  ", "no-such-file.txt", file]));
            Assert.Equal(InstanceCommandKind.Show, SingleInstanceChannel.BuildCommand([]).Kind);
            Assert.Equal(InstanceCommandKind.Show, SingleInstanceChannel.BuildCommand(["no-such-file.txt"]).Kind);
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Fact]
    public void ResolveInstanceKey_FollowsTheDataDirOverride()
    {
        using TestEnvironment environment = new();
        var expected = Path.TrimEndingDirectorySeparator(Path.GetFullPath(environment.RootDirectory));
        if (OperatingSystem.IsWindows())
        {
            expected = expected.ToUpperInvariant();
        }

        Assert.Equal(expected, SingleInstanceChannel.ResolveInstanceKey());
    }

    [Theory]
    [InlineData("show")]
    [InlineData("quick-note")]
    public void Encode_ThenParse_RoundTrips(string line)
    {
        var command = SingleInstanceChannel.Parse(line);

        Assert.NotNull(command);
        Assert.Equal(line, SingleInstanceChannel.Encode(command));
    }

    private static string NewKey() => "test-" + Guid.NewGuid().ToString("N");

    private static Task<InstanceCommand> WaitForCommandAsync(SingleInstanceChannel channel)
    {
        TaskCompletionSource<InstanceCommand> completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        channel.CommandQueued += (_, _) =>
        {
            if (channel.TryDequeue(out var command))
            {
                completion.TrySetResult(command);
            }
        };

        return completion.Task.WaitAsync(_queueWait);
    }

    /// <summary>Writes bytes to the primary's pipe the way a foreign client would, bypassing <c>TryForward</c>'s checks.</summary>
    private static async Task SendRawAsync(string pipeName, byte[] bytes)
    {
        await using NamedPipeClientStream client = new(".", pipeName, PipeDirection.Out, PipeOptions.CurrentUserOnly);
        await client.ConnectAsync(CONNECT_TIMEOUT_MS, CancellationToken.None);
        try
        {
            await client.WriteAsync(bytes, CancellationToken.None);
            await client.FlushAsync(CancellationToken.None);
            if (OperatingSystem.IsWindows())
            {
                client.WaitForPipeDrain();
            }
        }
        catch (IOException)
        {
            // The server stops reading an oversized message and hangs up; that is the behaviour under test.
        }
    }

    private sealed class RecordingLog : ILogSink
    {
        private readonly Lock _gate = new();
        private readonly List<string> _lines = [];

        public IReadOnlyList<string> Lines
        {
            get
            {
                lock (_gate)
                {
                    return [.. _lines];
                }
            }
        }

        public void Info(string message) => Add(message);

        public void Warn(string message) => Add(message);

        public void Error(string message, Exception? exception = null) => Add(message);

        private void Add(string message)
        {
            lock (_gate)
            {
                _lines.Add(message);
            }
        }
    }
}
