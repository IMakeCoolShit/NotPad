using System.Diagnostics;
using System.Text;

namespace NotPad.Core.Recording;

/// <summary>Runs a short-lived ffmpeg (a probe, a remux, a thumbnail, a clip) without any way to hang the caller.</summary>
/// <remarks>
/// <para>
/// Every hand-rolled <c>Process.Start(ffmpeg)</c> this replaces had one of three faults: it read
/// stderr only after the exit, so a chatty ffmpeg filled the 64 KB pipe and both sides waited for
/// ever; it waited with no timeout; or it timed out without killing, leaving the process running
/// against a file the user was about to open. Here both streams are drained from the moment of
/// start, the wait is bounded by a timeout linked to the caller's token, and either one kills the
/// whole process tree before the call returns.
/// </para>
/// <para>
/// stdin is redirected and closed at once, so an ffmpeg that would ask "overwrite? [y/N]" reads
/// EOF instead of waiting on a console nobody can see.
/// </para>
/// </remarks>
internal static class FfmpegProcess
{
    private const int DEFAULT_STDERR_TAIL_CHARS = 2_000;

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

    /// <summary>As above, keeping the last <paramref name="stderrTailChars"/> of stderr, for listings ffmpeg prints there.</summary>
    public static async Task<FfmpegRunResult> RunAsync(
        string ffmpegPath,
        IReadOnlyList<string> arguments,
        TimeSpan timeout,
        Stream? stdoutSink,
        int stderrTailChars,
        CancellationToken cancellationToken)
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
            CreateNoWindow = true
        };
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        using var process = Process.Start(start) ?? throw new InvalidOperationException("ffmpeg could not be started.");
        process.StandardInput.Close();

        var stderrTask = ReadTailAsync(process.StandardError, stderrTailChars);
        var stdoutTask = CopyOutputAsync(process.StandardOutput.BaseStream, stdoutSink);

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
        catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception)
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
