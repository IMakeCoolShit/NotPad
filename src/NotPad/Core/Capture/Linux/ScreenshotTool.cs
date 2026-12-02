using System.Diagnostics;
using System.Globalization;
using System.Runtime.Versioning;

namespace NotPad.Core.Capture.Linux;

/// <summary>A command-line screenshot program, and the package that provides it.</summary>
/// <remarks>
/// All three supported tools take the output path as their last argument, which is why
/// <see cref="LeadingArguments"/> is everything that comes before it rather than a template with
/// a placeholder. A placeholder would have to be escaped, and a path containing a space is
/// exactly the case that then breaks.
/// </remarks>
internal sealed record ScreenshotTool(string FileName, string PackageName, IReadOnlyList<string> LeadingArguments);

/// <summary>
/// The command-line screenshot programs to fall back on when there is no desktop portal, and the
/// <c>PATH</c> search that decides which of them exists.
/// </summary>
/// <remarks>
/// <para>
/// <b>This is the path for a session with a compositor but no portal</b> — a bare <c>sway</c> or
/// <c>river</c> with nothing else installed, or a portal package that is present but whose backend
/// is not. Those sessions have working screenshot tools, and refusing to capture on them because a
/// D-Bus service is absent would be a shame rather than a limitation.
/// </para>
/// <para>
/// <b>The order is deliberate.</b> <c>grim</c> first because it is the wlroots-native tool, needs
/// no desktop environment behind it and never shows a dialog. <c>spectacle</c> and
/// <c>gnome-screenshot</c> after it, because on the desktops that ship those the portal is
/// normally present and this list is not reached at all.
/// </para>
/// <para>
/// <b>The <c>PATH</c> search is a parameterised function rather than a call to a shell.</b>
/// Shelling out to <c>which</c> would add a process launch, depend on a program that is itself
/// optional, and be untestable on the machine this is written on. Taking the <c>PATH</c> string
/// and an "is this executable" predicate makes the whole selection testable anywhere.
/// </para>
/// </remarks>
internal static class ScreenshotTools
{
    /// <summary>How long a screenshot tool may take before it is killed.</summary>
    /// <remarks>
    /// Generous, because <c>spectacle</c> on a cold KDE session starts a whole application. Not
    /// unbounded, because a tool that opens an interactive selection would otherwise wait for a
    /// click that is never coming and hang the capture thread for the rest of the session.
    /// </remarks>
    private static readonly TimeSpan _toolTimeout = TimeSpan.FromSeconds(20);

    private const char PATH_SEPARATOR = ':';

    /// <summary>Where the executables are looked for. Read by the backend, never by this class.</summary>
    internal const string PATH_ENVIRONMENT_VARIABLE = "PATH";

    /// <summary>The tools, in the order they are tried.</summary>
    internal static readonly ScreenshotTool[] All =
    [
        new("grim", "grim", []),
        new("spectacle", "kde-spectacle", ["-b", "-n", "-o"]),
        new("gnome-screenshot", "gnome-screenshot", ["-f"])
    ];

    /// <summary>The first tool in <see cref="All"/> that exists on <paramref name="pathVariable"/>.</summary>
    /// <returns>The tool and its absolute path, or null when none of them is installed.</returns>
    internal static (ScreenshotTool Tool, string ExecutablePath)? FindFirstAvailable(
        string? pathVariable, Func<string, bool> isExecutable)
    {
        foreach (var tool in All)
        {
            var executablePath = FindExecutable(tool.FileName, pathVariable, isExecutable);

            if (executablePath != null)
            {
                return (tool, executablePath);
            }
        }

        return null;
    }

    /// <summary>Resolves <paramref name="fileName"/> against <paramref name="pathVariable"/>.</summary>
    /// <remarks>
    /// An empty <c>PATH</c> element means the current directory in the POSIX rules, and is skipped
    /// here on purpose: resolving a screenshot tool out of whatever folder the application happens
    /// to have been started from is a way to run something the user did not install.
    /// </remarks>
    internal static string? FindExecutable(string fileName, string? pathVariable, Func<string, bool> isExecutable)
    {
        if (string.IsNullOrEmpty(pathVariable))
        {
            return null;
        }

        foreach (var directory in pathVariable.Split(PATH_SEPARATOR))
        {
            if (string.IsNullOrEmpty(directory))
            {
                continue;
            }

            var candidate = directory.EndsWith('/')
                ? directory + fileName
                : $"{directory}/{fileName}";

            if (isExecutable(candidate))
            {
                return candidate;
            }
        }

        return null;
    }

    /// <summary>The sentence shown when neither a portal nor any of these tools is present.</summary>
    internal static string DescribeMissingTools() =>
        "Install xdg-desktop-portal together with the backend for your desktop, or one of these "
        + "screenshot tools: "
        + string.Join(", ", All.Select(static tool => $"{tool.FileName} (package {tool.PackageName})"))
        + ".";

    /// <summary>True when the path names a file the current user may execute.</summary>
    /// <remarks>
    /// The execute bit is checked rather than assumed. A <c>PATH</c> entry frequently contains a
    /// same-named data file or a directory, and launching one produces a confusing
    /// <c>Permission denied</c> instead of moving on to the next tool.
    /// </remarks>
    [SupportedOSPlatform("linux")]
    internal static bool IsExecutableFile(string path)
    {
        try
        {
            return File.Exists(path)
                && (File.GetUnixFileMode(path)
                    & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) != 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            // An unreadable PATH entry is not this application's problem to report; it is simply
            // not the tool being looked for.
            return false;
        }
    }

    /// <summary>Runs a tool so that it writes a PNG to <paramref name="outputPath"/>.</summary>
    /// <exception cref="ScreenCaptureException">The tool failed, timed out, or wrote nothing.</exception>
    internal static void Run(ScreenshotTool tool, string executablePath, string outputPath, ILogSink log)
    {
        ProcessStartInfo startInfo = new(executablePath)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        foreach (var argument in tool.LeadingArguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        startInfo.ArgumentList.Add(outputPath);

        using var process = Process.Start(startInfo)
            ?? throw new ScreenCaptureException($"The screenshot tool {tool.FileName} could not be started.");

        // Both pipes are drained before the wait, and standard output is drained on its own thread.
        // A redirected pipe that nobody reads blocks the child once its 64 KB buffer fills, and the
        // wait below would then time out on a tool that was working. Reading them one after the
        // other on this thread has the same problem in the other order.
        var standardOutput = Task.Run(process.StandardOutput.ReadToEnd);
        var standardError = process.StandardError.ReadToEnd();

        standardOutput.Wait(_toolTimeout);

        if (!process.WaitForExit(_toolTimeout))
        {
            KillQuietly(process, log);

            throw new ScreenCaptureException(
                $"The screenshot tool {tool.FileName} did not finish within "
                + $"{_toolTimeout.TotalSeconds.ToString(CultureInfo.InvariantCulture)} seconds.");
        }

        if (process.ExitCode != 0)
        {
            throw new ScreenCaptureException(
                $"The screenshot tool {tool.FileName} failed with exit code "
                + $"{process.ExitCode.ToString(CultureInfo.InvariantCulture)}. {Summarise(standardError)}");
        }

        if (!File.Exists(outputPath) || new FileInfo(outputPath).Length == 0)
        {
            throw new ScreenCaptureException(
                $"The screenshot tool {tool.FileName} reported success but wrote no image. {Summarise(standardError)}");
        }
    }

    private static void KillQuietly(Process process, ILogSink log)
    {
        try
        {
            process.Kill(entireProcessTree: true);
        }
        catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException or SystemException)
        {
            // It exited between the timeout and the kill, or the process tree is already gone.
            // Either way there is nothing left to stop and nothing the user can do about it.
            log.Info($"ScreenshotTools - the timed-out tool had already exited - {ex.GetType().Name}");
        }
    }

    /// <summary>One line of a tool's standard error, short enough to put in a status message.</summary>
    private static string Summarise(string standardError)
    {
        var trimmed = standardError.Trim();

        if (trimmed.Length == 0)
        {
            return string.Empty;
        }

        var firstLine = trimmed.Split('\n', 2)[0].Trim();

        return firstLine.Length > 200 ? firstLine[..200] : firstLine;
    }
}
