using System.Diagnostics;
using System.Globalization;
using System.Runtime.Versioning;
using System.Text;

namespace NotPad.Core.Capture.Linux;

/// <summary>
/// Reads a PipeWire screen-cast stream as a run of raw BGRA frames, through a GStreamer pipeline
/// running as a child process.
/// </summary>
/// <remarks>
/// <para>
/// <b>Why a GStreamer child process rather than binding libpipewire directly.</b> Consuming a
/// PipeWire stream in process means <c>pw_stream</c>, a thread loop, and — the hard part —
/// building and parsing SPA "POD" objects by hand to negotiate a pixel format, because the
/// negotiation API is a set of C macros with no stable exported equivalent. That is roughly forty
/// struct layouts spread across libpipewire and libspa, and one wrong field offset is a
/// segmentation fault, in a process holding the user's unsaved notes. GStreamer's
/// <c>pipewiresrc</c> already does all of it, is the most heavily exercised PipeWire consumer in
/// existence, and hands back frames in whatever format the caps string asks for. The cost is a
/// package dependency and a pipe; the benefit is that format negotiation, stride handling and the
/// DMA-BUF-versus-memfd decision are somebody else's tested code rather than this application's
/// untested code.
/// </para>
/// <para>
/// <b>The caps string fixes the frame size, which is what makes the recording readable.</b> The
/// <c>.nxrec</c> header declares one width and height before the first frame exists, so a stream
/// that changed size mid-recording — a monitor mode change, a compositor that renegotiates —
/// would produce frames the player cannot lay out. Putting the size in the caps makes
/// <c>videoscale</c> letterbox rather than renegotiate, so every frame is the declared size for
/// the whole recording.
/// </para>
/// <para>
/// <b>The queue leaks downstream on purpose.</b> Without it a slow reader back-pressures the
/// compositor's own capture path, which stutters the thing being recorded. Dropping the oldest
/// queued frame is the correct trade for a screen recorder: the newest frame is the one worth
/// having.
/// </para>
/// <para>
/// <b>The last frame is held and served repeatedly.</b> A compositor sends nothing while the
/// screen is static, and the recorder asks for a frame on a fixed tick regardless. Returning the
/// most recent one is correct, and costs nothing downstream because the recorder's checksum
/// elision drops the duplicates before they are encoded.
/// </para>
/// </remarks>
[SupportedOSPlatform("linux")]
internal sealed class PipeWireFrameSource : IDisposable
{
    /// <summary>The GStreamer command-line tool. Present wherever <c>gstreamer1.0-tools</c> is.</summary>
    internal const string GST_LAUNCH_FILE_NAME = "gst-launch-1.0";

    /// <summary>What to install when <see cref="GST_LAUNCH_FILE_NAME"/> is not on the path.</summary>
    internal const string GST_PACKAGES_HINT =
        "Recording a Wayland session needs GStreamer's PipeWire support. Install the gstreamer1.0-pipewire, "
        + "gstreamer1.0-tools and gstreamer1.0-plugins-base packages (gstreamer1-plugin-pipewire on Fedora).";

    /// <summary>How long the first frame may take: portal handshake plus pipeline start-up.</summary>
    private static readonly TimeSpan _firstFrameTimeout = TimeSpan.FromSeconds(15);

    /// <summary>How long the pipeline is given to stop before it is killed.</summary>
    private static readonly TimeSpan _shutdownTimeout = TimeSpan.FromSeconds(3);

    /// <summary>Bytes of the pipeline's standard error kept for the failure message.</summary>
    private const int MAX_CAPTURED_ERROR_BYTES = 4096;

    private const string READER_THREAD_NAME = "nxrec-pipewire";
    private const string ERROR_READER_THREAD_NAME = "nxrec-pipewire-err";

    private readonly Process _process;
    private readonly ILogSink _log;
    private readonly int _frameByteLength;
    private readonly Lock _frameGate = new();
    private readonly ManualResetEventSlim _firstFrameOrFailure = new(initialState: false);
    private readonly StringBuilder _standardError = new();

    private byte[] _completedFrame;
    private byte[] _incomingFrame;
    private bool _hasFrame;
    private string? _readerFailure;
    private long _totalBytesRead;
    private long _framesReceived;
    private bool _disposed;

    private PipeWireFrameSource(Process process, int width, int height, ILogSink log)
    {
        _process = process;
        _log = log;

        Width = width;
        Height = height;
        _frameByteLength = checked(width * height * CapturedFrame.BYTES_PER_PIXEL);

        _completedFrame = new byte[_frameByteLength];
        _incomingFrame = new byte[_frameByteLength];
    }

    public int Width { get; }

    public int Height { get; }

    /// <summary>Frames the pipeline has delivered so far. Diagnostics only.</summary>
    public long FramesReceived => Interlocked.Read(ref _framesReceived);

    /// <summary>
    /// Starts the pipeline for one screen cast node and begins reading frames in the background.
    /// </summary>
    /// <param name="pipeWireFileDescriptor">
    /// The descriptor from <c>OpenPipeWireRemote</c>. It is passed to the child by number and must
    /// therefore be inheritable, which is what <c>NativeMethodsPosix.Dup</c> guarantees.
    /// </param>
    /// <exception cref="ScreenCaptureException">GStreamer is missing or would not start.</exception>
    internal static PipeWireFrameSource Start(
        uint nodeId, int pipeWireFileDescriptor, int width, int height, ILogSink log)
    {
        if (width <= 0 || height <= 0)
        {
            throw new ScreenCaptureException(
                $"Cannot record a {width.ToString(CultureInfo.InvariantCulture)}x"
                + $"{height.ToString(CultureInfo.InvariantCulture)} area.");
        }

        var startInfo = BuildStartInfo(nodeId, pipeWireFileDescriptor, width, height);

        Process process;

        try
        {
            process = Process.Start(startInfo)
                ?? throw new ScreenCaptureException(GST_PACKAGES_HINT);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            throw new ScreenCaptureException(GST_PACKAGES_HINT, ex);
        }

        PipeWireFrameSource source = new(process, width, height, log);

        try
        {
            source.StartReaders();
            return source;
        }
        catch
        {
            // The pipeline is already running and would otherwise keep the compositor's screen
            // share alive with nobody reading it.
            source.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Copies the most recent frame into <paramref name="frame"/>, waiting for the first one.
    /// </summary>
    /// <exception cref="ScreenCaptureException">
    /// The pipeline failed, exited, or produced no frame at all within the start-up timeout.
    /// </exception>
    internal void CopyLatestFrameInto(CapturedFrame frame)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (frame.Width != Width || frame.Height != Height || frame.PixelByteLength != _frameByteLength)
        {
            throw new ScreenCaptureException(
                $"The recording asked for a {frame.Width.ToString(CultureInfo.InvariantCulture)}x"
                + $"{frame.Height.ToString(CultureInfo.InvariantCulture)} frame from a "
                + $"{Width.ToString(CultureInfo.InvariantCulture)}x{Height.ToString(CultureInfo.InvariantCulture)} "
                + "screen cast stream.");
        }

        WaitForFirstFrame();

        lock (_frameGate)
        {
            if (!_hasFrame)
            {
                throw new ScreenCaptureException(DescribeFailure());
            }

            _completedFrame.AsSpan(0, _frameByteLength).CopyTo(frame.Span);
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        StopProcess();

        _firstFrameOrFailure.Dispose();
        _process.Dispose();

        var totalBytesRead = Interlocked.Read(ref _totalBytesRead);

        if (totalBytesRead > 0 && totalBytesRead % _frameByteLength != 0)
        {
            // Diagnostics, not a failure: the frames already written are fine. A non-multiple means
            // the pipeline was killed mid-frame, which is expected, or that GStreamer padded its
            // buffers, which would be worth knowing about if a recording ever looks sheared.
            _log.Info(
                $"PipeWireFrameSource - stream ended mid-frame - Bytes={totalBytesRead.ToString(CultureInfo.InvariantCulture)} "
                + $"FrameBytes={_frameByteLength.ToString(CultureInfo.InvariantCulture)}");
        }
    }

    private static ProcessStartInfo BuildStartInfo(uint nodeId, int pipeWireFileDescriptor, int width, int height)
    {
        ProcessStartInfo startInfo = new(GST_LAUNCH_FILE_NAME)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = false,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        List<string> arguments = ["-q", "pipewiresrc"];

        if (pipeWireFileDescriptor != NativeMethodsPosix.INVALID_DESCRIPTOR)
        {
            // The portal's own connection to PipeWire, which is the only one guaranteed to be able
            // to see the node it just published. Without a descriptor the pipeline falls back to
            // the session's PipeWire daemon, which works on an ordinary desktop and is what the
            // diagnostic self-test uses against a node it created itself.
            arguments.Add($"fd={pipeWireFileDescriptor.ToString(CultureInfo.InvariantCulture)}");
        }

        arguments.Add($"path={nodeId.ToString(CultureInfo.InvariantCulture)}");

        arguments.AddRange((string[])
        [
            "!",
            "videoconvert",
            "!",
            "videoscale",
            "add-borders=true",
            "!",
            "video/x-raw,format=BGRA,"
                + $"width={width.ToString(CultureInfo.InvariantCulture)},"
                + $"height={height.ToString(CultureInfo.InvariantCulture)},"
                + "pixel-aspect-ratio=1/1",
            "!",
            "queue",
            "leaky=downstream",
            "max-size-buffers=3",
            "!",
            "fdsink",
            "fd=1",
            "sync=false"
        ]);

        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        return startInfo;
    }

    private void StartReaders()
    {
        Thread frameReader = new(ReadFrames)
        {
            IsBackground = true,
            Name = READER_THREAD_NAME
        };

        Thread errorReader = new(ReadStandardError)
        {
            IsBackground = true,
            Name = ERROR_READER_THREAD_NAME
        };

        frameReader.Start();
        errorReader.Start();
    }

    private void ReadFrames()
    {
        try
        {
            using var stream = _process.StandardOutput.BaseStream;
            var offset = 0;

            while (true)
            {
                var read = stream.Read(_incomingFrame, offset, _frameByteLength - offset);

                if (read <= 0)
                {
                    RecordFailure(
                        "The GStreamer pipeline that reads the screen cast stream ended. " + DescribeStandardError());
                    return;
                }

                Interlocked.Add(ref _totalBytesRead, read);
                offset += read;

                if (offset < _frameByteLength)
                {
                    continue;
                }

                offset = 0;
                PublishFrame();
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
            // Ordinary at shutdown: Dispose kills the child and the pipe goes away under the read.
            // Recorded rather than ignored so that a mid-recording failure has an explanation.
            RecordFailure(
                $"The screen cast stream could not be read ({ex.GetType().Name}). " + DescribeStandardError());
        }
    }

    private void PublishFrame()
    {
        lock (_frameGate)
        {
            // A swap rather than a copy: the reader keeps filling the buffer the consumer is not
            // holding, so a frame is never half-written while it is being read.
            (_completedFrame, _incomingFrame) = (_incomingFrame, _completedFrame);
            _hasFrame = true;
        }

        Interlocked.Increment(ref _framesReceived);
        _firstFrameOrFailure.Set();
    }

    private void ReadStandardError()
    {
        try
        {
            using var reader = _process.StandardError;

            while (reader.ReadLine() is { } line)
            {
                lock (_frameGate)
                {
                    if (_standardError.Length < MAX_CAPTURED_ERROR_BYTES)
                    {
                        _standardError.AppendLine(line);
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
            // The pipe closed because the pipeline stopped. Whatever it said before that is
            // already captured, and there is nothing further to report.
            _log.Info($"PipeWireFrameSource - the pipeline's error stream closed - {ex.GetType().Name}");
        }
    }

    private void WaitForFirstFrame()
    {
        lock (_frameGate)
        {
            if (_hasFrame)
            {
                return;
            }
        }

        if (!_firstFrameOrFailure.Wait(_firstFrameTimeout))
        {
            throw new ScreenCaptureException(
                "The screen cast stream produced no frames within "
                + $"{_firstFrameTimeout.TotalSeconds.ToString(CultureInfo.InvariantCulture)} seconds. "
                + DescribeStandardError());
        }
    }

    private void RecordFailure(string message)
    {
        lock (_frameGate)
        {
            _readerFailure ??= message;
        }

        // Whoever is waiting for the first frame must be released, or a pipeline that died at
        // start-up would hold the capture thread for the whole timeout and then say nothing useful.
        _firstFrameOrFailure.Set();
    }

    private string DescribeFailure()
    {
        lock (_frameGate)
        {
            return _readerFailure ?? "The screen cast stream produced no frames. " + DescribeStandardError();
        }
    }

    private string DescribeStandardError()
    {
        string captured;

        lock (_frameGate)
        {
            captured = _standardError.ToString();
        }

        var trimmed = captured.Trim();

        if (trimmed.Length == 0)
        {
            return GST_PACKAGES_HINT;
        }

        var firstLine = trimmed.Split('\n', 2)[0].Trim();

        return firstLine.Length > 300 ? firstLine[..300] : firstLine;
    }

    private void StopProcess()
    {
        try
        {
            if (_process.HasExited)
            {
                return;
            }

            _process.Kill(entireProcessTree: true);

            if (!_process.WaitForExit(_shutdownTimeout))
            {
                _log.Warn("PipeWireFrameSource - the GStreamer pipeline did not exit after being killed");
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException or SystemException)
        {
            // Already gone, or never started. Both mean there is nothing left to stop.
            _log.Info($"PipeWireFrameSource - the pipeline had already exited - {ex.GetType().Name}");
        }
    }
}
