using System.Globalization;
using System.Text;

namespace NotPad.Core;

/// <summary>Appends log lines to <c>logs/notpad.log</c>, rolling at 5 MB.</summary>
/// <remarks>
/// <para>
/// <b>The file handle is opened and closed per write.</b> Holding a buffered writer open would
/// be faster, but this app exists to help people investigate crashes, and a crash is exactly
/// when a buffer's contents are lost. Log volume is a handful of lines per session, so the cost
/// of an open/append/close is irrelevant next to the guarantee that whatever was logged before
/// the process died is on disk.
/// </para>
/// <para>
/// <b>A logging failure must never propagate.</b> If the folder is read-only or the volume is
/// full, throwing from here would take down the very error path that was trying to report the
/// real problem. That is the one place in the codebase where a caught exception does not reach a
/// logger, because it is the logger.
/// </para>
/// <para>
/// <b>A transient failure is retried and never disables the sink.</b> An earlier version set a
/// permanent <c>_disabled</c> flag on the first <see cref="IOException"/>, and the most common
/// cause of one is a sharing violation: a second instance of the application — which the design
/// explicitly permits — an antivirus scanner, or the user opening the log in a viewer. One
/// moment's contention silenced the log for the rest of the run, in exactly the session where
/// somebody was reading it to find out what went wrong. Only a failure that survives every retry
/// suppresses output, and only until <see cref="SUPPRESSION_SECONDS"/> have passed.
/// </para>
/// </remarks>
internal sealed class FileLogSink(IAppPaths paths) : ILogSink
{
    private const long MAX_LOG_BYTES = 5L * 1024 * 1024;
    private const string ROLLED_LOG_SUFFIX = ".1";
    private const string INFO_LEVEL = "INF";
    private const string WARN_LEVEL = "WRN";
    private const string ERROR_LEVEL = "ERR";

    /// <summary>Attempts per line, including the first. Three covers a scanner holding the file.</summary>
    private const int WRITE_ATTEMPTS = 3;

    /// <summary>Backoff before the second attempt. The third waits twice this.</summary>
    private const int RETRY_DELAY_MS = 25;

    /// <summary>
    /// How long the sink stays quiet after exhausting its retries, so a read-only folder does not
    /// cost an open, a stat and two sleeps on every subsequent line.
    /// </summary>
    private const int SUPPRESSION_SECONDS = 60;

    /// <summary>Owner read/write only. The log names the folder holding the user's screenshots.</summary>
    private const UnixFileMode UNIX_LOG_MODE = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    private readonly Lock _gate = new();

    private DateTime _suppressedUntilUtc = DateTime.MinValue;
    private bool _permissionsReported;

    public void Info(string message) => Write(INFO_LEVEL, message, null);

    public void Warn(string message) => Write(WARN_LEVEL, message, null);

    public void Error(string message, Exception? exception = null) => Write(ERROR_LEVEL, message, exception);

    private void Write(string level, string message, Exception? exception)
    {
        lock (_gate)
        {
            if (DateTime.UtcNow < _suppressedUntilUtc)
            {
                return;
            }

            var line = BuildLine(level, message, exception);

            for (var attempt = 1; attempt <= WRITE_ATTEMPTS; attempt++)
            {
                try
                {
                    var logFilePath = paths.LogFilePath;
                    Directory.CreateDirectory(Path.GetDirectoryName(logFilePath)!);
                    RollIfOversized(logFilePath);

                    File.AppendAllText(logFilePath, line, Encoding.UTF8);
                    RestrictPermissions(logFilePath);

                    return;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
                {
                    if (attempt < WRITE_ATTEMPTS)
                    {
                        // Almost always a sharing violation from a second instance or a scanner,
                        // and almost always gone within a few tens of milliseconds.
                        Thread.Sleep(RETRY_DELAY_MS * attempt);
                        continue;
                    }

                    // The folder is read-only, gone, or full. Say so once on standard error and
                    // stop burning I/O for a minute, rather than for the rest of the process.
                    _suppressedUntilUtc = DateTime.UtcNow.AddSeconds(SUPPRESSION_SECONDS);
                    Console.Error.WriteLine(
                        $"FileLogSink - suppressed for {SUPPRESSION_SECONDS.ToString(CultureInfo.InvariantCulture)}s - "
                        + $"Path={paths.LogFilePath} Error={ex.GetType().Name}: {ex.Message}");
                }
            }
        }
    }

    private static string BuildLine(string level, string message, Exception? exception)
    {
        StringBuilder line = new();
        line.Append(DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture));
        line.Append(' ');
        line.Append(level);
        line.Append(' ');
        line.Append(message);
        line.AppendLine();

        if (exception != null)
        {
            line.AppendLine(exception.ToString());
        }

        return line.ToString();
    }

    /// <summary>Keeps two generations: the live file and one <c>.1</c> behind it.</summary>
    private static void RollIfOversized(string logFilePath)
    {
        FileInfo current = new(logFilePath);
        if (!current.Exists || current.Length < MAX_LOG_BYTES)
        {
            return;
        }

        var rolledPath = logFilePath + ROLLED_LOG_SUFFIX;
        File.Delete(rolledPath);
        File.Move(logFilePath, rolledPath);
    }

    /// <summary>
    /// Takes the log file down to owner-only on Unix, where the default umask usually makes it
    /// world-readable.
    /// </summary>
    /// <remarks>
    /// The log records the data root, which names the user and says where their screenshots live.
    /// Failing to tighten the mode is not worth losing the line over — the line is already
    /// written, which is the part that matters — so the failure goes to standard error once and
    /// is then left alone. It cannot go to the log, because this is the log.
    /// </remarks>
    private void RestrictPermissions(string logFilePath)
    {
        if (OperatingSystem.IsWindows() || _permissionsReported)
        {
            return;
        }

        try
        {
            if (File.GetUnixFileMode(logFilePath) != UNIX_LOG_MODE)
            {
                File.SetUnixFileMode(logFilePath, UNIX_LOG_MODE);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            _permissionsReported = true;
            Console.Error.WriteLine(
                $"FileLogSink - the log file stays at its default permissions - Path={logFilePath} "
                + $"Error={ex.GetType().Name}: {ex.Message}");
        }
    }
}
