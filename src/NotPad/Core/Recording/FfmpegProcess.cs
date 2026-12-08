using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace NotPad.Core.Recording;

/// <summary>Runs a short-lived ffmpeg (a probe, a remux, a thumbnail, a clip) without any way to hang the caller.</summary>
/// <remarks>
/// Both output streams are drained from the start (a full stderr pipe would deadlock), the wait is
/// bounded by a timeout linked to the caller's token, and either one kills the whole process tree
/// before returning. stdin is closed at once, so an "overwrite? [y/N]" prompt reads EOF.
/// </remarks>
internal static class FfmpegProcess
{
    internal const int DEFAULT_STDERR_TAIL_CHARS = 2_000;
    private const string SECONDS_FORMAT = "0.###";
    private const double MILLISECONDS_PER_SECOND = 1_000;

    /// <summary>How long a killed process gets to be reaped before the call returns anyway.</summary>
    private const int KILL_WAIT_MS = 2_000;
    private const int READ_BUFFER_CHARS = 4_096;

    /// <summary>
    /// Runs ffmpeg to completion, the timeout, or the token. stdout is copied into
    /// <paramref name="stdoutSink"/> when given, else drained and discarded.
    /// </summary>
    /// <exception cref="System.ComponentModel.Win32Exception">The executable could not be started.</exception>
    public static Task<FfmpegRunResult> RunAsync(
        string ffmpegPath,
        IReadOnlyList<string> arguments,
        TimeSpan timeout,
        Stream? stdoutSink,
        CancellationToken cancellationToken) =>
        RunAsync(ffmpegPath, arguments, timeout, stdoutSink, DEFAULT_STDERR_TAIL_CHARS, cancellationToken);

    /// <summary>
    /// As above, keeping the last <paramref name="stderrTailChars"/> of stderr, for listings ffmpeg prints there. When
    /// <paramref name="onStdoutLine"/> is given, stdout is read as text and each line handed to it instead of the sink.
    /// ffmpeg runs in <paramref name="workingDirectory"/> when given, so files there can be named short.
    /// </summary>
    public static async Task<FfmpegRunResult> RunAsync(
        string ffmpegPath,
        IReadOnlyList<string> arguments,
        TimeSpan timeout,
        Stream? stdoutSink,
        int stderrTailChars,
        CancellationToken cancellationToken,
        Action<string>? onStdoutLine = null,
        string? workingDirectory = null)
    {
        var clock = Stopwatch.StartNew();
        if (cancellationToken.IsCancellationRequested)
        {
            return new FfmpegRunResult(-1, false, true, string.Empty, clock.Elapsed);
        }

        ProcessStartInfo start = new(ffmpegPath)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = workingDirectory ?? string.Empty
        };
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        using var process = Process.Start(start) ?? throw new InvalidOperationException("ffmpeg could not be started.");

        // Killed inside Cancel() itself, not in a continuation: a caller on the UI thread may be cancelling as the app
        // exits, when a continuation queued on the dispatcher would never run and ffmpeg would outlive the app.
        using var killOnCancel = cancellationToken.Register(() => TryKill(process));
        process.StandardInput.Close();

        var stderrTask = ReadTailAsync(process.StandardError, stderrTailChars);
        var stdoutTask = onStdoutLine == null
            ? CopyOutputAsync(process.StandardOutput.BaseStream, stdoutSink)
            : ReadLinesAsync(process.StandardOutput, onStdoutLine);

        using var timeoutSource = new CancellationTokenSource(timeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutSource.Token);
        var timedOut = false;
        var cancelled = false;
        try
        {
            await process.WaitForExitAsync(linked.Token);
        }
        catch (OperationCanceledException)
        {
            cancelled = cancellationToken.IsCancellationRequested;
            timedOut = !cancelled;

            // The caller's cancel already killed it through killOnCancel; this is the kill for the timeout.
            TryKill(process);
            await Task.WhenAny(process.WaitForExitAsync(CancellationToken.None), Task.Delay(KILL_WAIT_MS, CancellationToken.None));
        }

        await Task.WhenAny(Task.WhenAll(stderrTask, stdoutTask), Task.Delay(KILL_WAIT_MS, CancellationToken.None));
        var tail = stderrTask.IsCompletedSuccessfully ? await stderrTask : string.Empty;
        var exitCode = process.HasExited ? process.ExitCode : -1;

        return new FfmpegRunResult(exitCode, timedOut, cancelled, tail, clock.Elapsed);
    }

    /// <summary>The arguments every non-interactive run starts with, followed by <paramref name="rest"/>.</summary>
    internal static IReadOnlyList<string> Quiet(params string[] rest) => ["-hide_banner", "-nostdin", "-loglevel", "error", .. rest];

    /// <summary>A time as ffmpeg's seconds argument: invariant, at most three decimals, so a millisecond is never rounded.</summary>
    internal static string Seconds(long milliseconds) =>
        (milliseconds / MILLISECONDS_PER_SECOND).ToString(SECONDS_FORMAT, CultureInfo.InvariantCulture);

    internal static string QuoteForLog(string argument) =>
        argument.Contains(' ', StringComparison.Ordinal) ? "\"" + argument + "\"" : argument;

    internal static void TryKill(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (Exception exception) when (ExceptionFilters.IsProcessStartFailure(exception))
        {
            // Already gone.
        }
    }

    private static async Task<string> ReadTailAsync(StreamReader reader, int tailChars)
    {
        StringBuilder tail = new();
        var buffer = new char[READ_BUFFER_CHARS];
        try
        {
            int read;
            while ((read = await reader.ReadAsync(buffer.AsMemory(), CancellationToken.None)) > 0)
            {
                tail.Append(buffer, 0, read);
                if (tail.Length > tailChars * 2)
                {
                    tail.Remove(0, tail.Length - tailChars);
                }
            }
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException)
        {
            // The pipe closed with the process; what was read is the tail.
        }

        return tail.Length > tailChars ? tail.ToString(tail.Length - tailChars, tailChars) : tail.ToString();
    }

    private static async Task ReadLinesAsync(StreamReader output, Action<string> onLine)
    {
        try
        {
            while (await output.ReadLineAsync(CancellationToken.None) is { } line)
            {
                onLine(line);
            }
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException)
        {
            // Same as below: a killed process closes its stdout mid-read.
        }
    }

    private static async Task CopyOutputAsync(Stream output, Stream? sink)
    {
        try
        {
            await output.CopyToAsync(sink ?? Stream.Null, CancellationToken.None);
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException)
        {
            // Same as above: a killed process closes its stdout mid-copy.
        }
    }
}
