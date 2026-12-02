using NotPad.Core;
using NotPad.Core.Recording;
using Xunit;

namespace NotPad.Tests;

/// <summary>The clock-locked PCM writer, driven one <c>Pump</c> at a time against a manual clock.</summary>
/// <remarks>
/// <para>
/// The bug class: a system-audio feed slower than real time throttles ffmpeg's whole mux, so the
/// video "gets stuck". These pin the invariant that fixes it — whatever the device does, the
/// bytes written track the clock: silence when nothing arrives, no silence when audio arrives on
/// time, trimming when the device runs fast, and never a partial frame. The sink tests pin the
/// other half: the writer always closes the pipe when it ends, so ffmpeg reads EOF rather than
/// blocking for ever.
/// </para>
/// </remarks>
public sealed class ClockLockedPcmWriterTests
{
    private const int SAMPLE_RATE = 48_000;
    private const int CHANNELS = 2;
    private const int BYTES_PER_FRAME = CHANNELS * sizeof(float);
    private const int FRAMES_PER_MS = SAMPLE_RATE / 1000;
    private const int BUFFER_MS = 20;
    private const int EXIT_WAIT_MS = 5_000;

    [Fact]
    public void NoInput_OneSecond_WritesOneSecondOfSilence()
    {
        ManualTimeProvider time = new();
        MemoryStream sink = new();
        using ClockLockedPcmWriter writer = new(sink, SAMPLE_RATE, CHANNELS, time, NullLogSink.Instance, "test");
        writer.StartClock();

        time.Advance(TimeSpan.FromSeconds(1));
        writer.Pump();

        var expectedBytes = (SAMPLE_RATE - (BUFFER_MS * FRAMES_PER_MS)) * BYTES_PER_FRAME;
        Assert.InRange(sink.Length, expectedBytes - (10 * FRAMES_PER_MS * BYTES_PER_FRAME), expectedBytes + (10 * FRAMES_PER_MS * BYTES_PER_FRAME));
        Assert.All(sink.ToArray(), value => Assert.Equal(0, value));
        Assert.Equal(sink.Length / BYTES_PER_FRAME, writer.Stats.SilenceFramesWritten);
    }

    [Fact]
    public void RealTimeInput_WritesNoSilence()
    {
        ManualTimeProvider time = new();
        MemoryStream sink = new();
        using ClockLockedPcmWriter writer = new(sink, SAMPLE_RATE, CHANNELS, time, NullLogSink.Instance, "test");
        writer.StartClock();
        var buffer = Tone(BUFFER_MS * FRAMES_PER_MS);

        for (var step = 0; step < 100; step++)
        {
            time.Advance(TimeSpan.FromMilliseconds(BUFFER_MS));
            writer.Enqueue(buffer);
            writer.Pump();
        }

        var stats = writer.Stats;
        Assert.Equal(0, stats.SilenceFramesWritten);
        Assert.Equal(0, stats.TrimmedFrames);
        Assert.Equal(2 * SAMPLE_RATE, stats.RealFramesWritten);
    }

    [Fact]
    public void FastDevice_TrimsToMaxLead()
    {
        ManualTimeProvider time = new();
        MemoryStream sink = new();
        using ClockLockedPcmWriter writer = new(sink, SAMPLE_RATE, CHANNELS, time, NullLogSink.Instance, "test");
        writer.StartClock();

        // 5% fast: 1008 frames for every 960 the clock allows.
        var buffer = Tone(BUFFER_MS * FRAMES_PER_MS * 105 / 100);
        for (var step = 0; step < 250; step++)
        {
            time.Advance(TimeSpan.FromMilliseconds(BUFFER_MS));
            writer.Enqueue(buffer);
            writer.Pump();
        }

        var written = sink.Length / BYTES_PER_FRAME;
        long clock = 5 * SAMPLE_RATE;
        Assert.InRange(written - clock, 0, 40 * FRAMES_PER_MS);
        Assert.True(writer.Stats.TrimmedFrames > 0, "a fast device must be trimmed, not allowed to run ahead");
    }

    [Fact]
    public void QuietThenAudio_NoDoubleCounting()
    {
        ManualTimeProvider time = new();
        MemoryStream sink = new();
        using ClockLockedPcmWriter writer = new(sink, SAMPLE_RATE, CHANNELS, time, NullLogSink.Instance, "test");
        writer.StartClock();
        var buffer = Tone(BUFFER_MS * FRAMES_PER_MS);

        for (var step = 0; step < 100; step++)
        {
            time.Advance(TimeSpan.FromMilliseconds(BUFFER_MS));
            writer.Pump();
        }

        for (var step = 0; step < 100; step++)
        {
            time.Advance(TimeSpan.FromMilliseconds(BUFFER_MS));
            writer.Enqueue(buffer);
            writer.Pump();
        }

        var written = sink.Length / BYTES_PER_FRAME;
        long clock = 4 * SAMPLE_RATE;
        Assert.InRange(written, clock - (60 * FRAMES_PER_MS), clock + (40 * FRAMES_PER_MS));
        Assert.InRange(writer.Stats.SilenceMs, 1_900, 2_000);
    }

    [Fact]
    public async Task SinkThrows_WriterExitsAndDisposesSinkAsync()
    {
        ManualTimeProvider time = new();
        ThrowingStream sink = new();
        using ClockLockedPcmWriter writer = new(sink, SAMPLE_RATE, CHANNELS, time, NullLogSink.Instance, "test");
        writer.Start();
        time.Advance(TimeSpan.FromSeconds(1));

        var deadline = DateTime.UtcNow.AddMilliseconds(EXIT_WAIT_MS);
        while (!writer.HasExited && DateTime.UtcNow < deadline)
        {
            await Task.Delay(10, CancellationToken.None);
        }

        Assert.True(writer.HasExited, "a writer whose sink fails must end, not spin");
        Assert.Equal(1, sink.DisposeCount);
    }

    [Fact]
    public void Dispose_DisposesSinkOnce()
    {
        ManualTimeProvider time = new();
        CountingStream sink = new();
        ClockLockedPcmWriter writer = new(sink, SAMPLE_RATE, CHANNELS, time, NullLogSink.Instance, "test");
        writer.Start();

        writer.Dispose();
        writer.Dispose();

        Assert.Equal(1, sink.DisposeCount);
        Assert.True(writer.HasExited);
    }

    [Fact]
    public void PartialFrameBytes_AreNeverWritten()
    {
        ManualTimeProvider time = new();
        MemoryStream sink = new();
        using ClockLockedPcmWriter writer = new(sink, SAMPLE_RATE, CHANNELS, time, NullLogSink.Instance, "test");
        writer.StartClock();

        writer.Enqueue(new byte[7]);
        writer.Enqueue(new byte[BYTES_PER_FRAME + 3]);
        time.Advance(TimeSpan.FromMilliseconds(5));
        writer.Pump();

        Assert.Equal(0, sink.Length % BYTES_PER_FRAME);
        Assert.Equal(1, writer.Stats.RealFramesWritten);
    }

    private static byte[] Tone(int frames)
    {
        var bytes = new byte[frames * BYTES_PER_FRAME];
        var samples = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, float>(bytes.AsSpan());
        samples.Fill(0.25f);
        return bytes;
    }

    private class CountingStream : MemoryStream
    {
        public int DisposeCount { get; private set; }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                DisposeCount++;
            }

            base.Dispose(disposing);
        }
    }

    private sealed class ThrowingStream : CountingStream
    {
        public override void Write(byte[] buffer, int offset, int count) => throw new IOException("The pipe is being closed.");
    }
}
