using System.Diagnostics;
using System.Text;

namespace NotPad.Core.Recording.Editing.Playback;

/// <summary>
/// One ffmpeg streaming to stdout for as long as playback reads it: the caller reads <see cref="Output"/>, and
/// disposing kills the whole process tree, so stopping or closing the editor never leaves an ffmpeg behind.
/// </summary>
/// <remarks>
/// Unlike <see cref="FfmpegProcess.RunAsync(string, IReadOnlyList{string}, TimeSpan, Stream?, CancellationToken)"/>
/// there is no timeout: playback ends when the reader stops. stderr is drained into a short tail from the start, as a
/// full stderr pipe would stall the stream; stdin is closed at once.
/// </remarks>
internal sealed class FfmpegPipe : IDisposable
{
    private const int STDERR_TAIL_CHARS = 1_000;

    private readonly Process _process;
    private readonly StringBuilder _stderr = new();
    private readonly Lock _stderrLock = new();
    private int _disposed;

    private FfmpegPipe(Process process)
    {
        _process = process;
    }

    /// <summary>ffmpeg's stdout.</summary>
    public Stream Output => _process.StandardOutput.BaseStream;

    /// <summary>The last of what ffmpeg wrote on stderr so far.</summary>
    public string StderrTail
    {
        get
        {
            lock (_stderrLock)
            {
                return _stderr.ToString();
            }
        }
    }

    /// <param name="ffmpegPath">The ffmpeg to run.</param>
    /// <param name="arguments">Its arguments.</param>
    /// <param name="inBackground">
    /// Run below normal priority, for work nobody is waiting on (the filmstrip), so playback and the preview come first.
    /// </param>
    /// <exception cref="System.ComponentModel.Win32Exception">ffmpeg could not be started.</exception>
    public static FfmpegPipe Start(string ffmpegPath, IReadOnlyList<string> arguments, bool inBackground = false)
    {
        ProcessStartInfo start = new(ffmpegPath)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        Process process = new() { StartInfo = start };
        FfmpegPipe pipe = new(process);
        process.ErrorDataReceived += pipe.OnStderr;
        try
        {
            process.Start();
        }
        catch
        {
            process.Dispose();
            throw;
        }

        process.StandardInput.Close();
        process.BeginErrorReadLine();
        if (inBackground)
        {
            pipe.Lower();
        }

        return pipe;
    }

    private void Lower()
    {
        try
        {
            _process.PriorityClass = ProcessPriorityClass.BelowNormal;
        }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException or PlatformNotSupportedException)
        {
            // It has already exited, or the platform keeps priorities to itself: it runs at normal priority, and the
            // reason is kept with what it wrote, for whoever logs that.
            lock (_stderrLock)
            {
                _stderr.Append("Priority not lowered: ").AppendLine(exception.Message);
            }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        FfmpegProcess.TryKill(_process);
        _process.ErrorDataReceived -= OnStderr;
        _process.Dispose();
    }

    private void OnStderr(object sender, DataReceivedEventArgs e)
    {
        if (e.Data == null)
        {
            return;
        }

        lock (_stderrLock)
        {
            _stderr.AppendLine(e.Data);
            if (_stderr.Length > STDERR_TAIL_CHARS)
            {
                _stderr.Remove(0, _stderr.Length - STDERR_TAIL_CHARS);
            }
        }
    }
}
