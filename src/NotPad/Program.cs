using System.Globalization;
using System.Runtime.InteropServices;
using Avalonia;
using NotPad.Core;
using NotPad.Core.Instance;
using NotPad.Diagnostics;

namespace NotPad;

/// <summary>Process entry point, and the last place an exception can be recorded.</summary>
/// <remarks>
/// <para>
/// <b>The crash hooks are installed before Avalonia starts.</b> A failure during framework
/// initialisation — a missing native library, a broken graphics stack — happens before any
/// ViewModel exists to guard it, and without these hooks it produces a process that vanishes with
/// no explanation at all. This application exists to help people investigate bugs; it has no
/// excuse for being unable to explain its own.
/// </para>
/// <para>
/// <b>The crash log is written by hand, not through <c>FileLogSink</c>.</b> By the time this code
/// runs the composition root may not have been built, or may be the thing that failed. Resolving
/// the path directly and appending one block of text has no dependencies that can themselves be
/// broken.
/// </para>
/// </remarks>
internal static class Program
{
    private const int EXIT_SUCCESS = 0;
    private const int EXIT_FAILURE = 1;

    /// <summary>How long a second copy waits for the running one to accept its command.</summary>
    private const int FORWARD_TIMEOUT_MS = 2000;

    /// <summary>How often a second copy retries the lock while an unresponsive first copy may be shutting down.</summary>
    private const int TAKE_OVER_POLL_MS = 250;

    /// <summary>How long a second copy keeps retrying before giving up.</summary>
    private const int TAKE_OVER_WAIT_MS = 10_000;

    private const string NOT_ANSWERING_MESSAGE = "NotPad is already running but did not answer; try again in a moment.";

    /// <summary>Guards the crash log against two threads interleaving their stack traces.</summary>
    private static readonly Lock _crashLogGate = new();

    [STAThread]
    public static int Main(string[] args)
    {
        AppDomain.CurrentDomain.UnhandledException += OnUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;

        // Stopping a recording delivers Ctrl+C to ffmpeg's console, and for the instant this
        // process is attached to that console the event reaches it too. The runtime's default
        // answer to Ctrl+C is to exit, which took the application down mid-stop and lost the
        // recording. A desktop application never wants that answer, so it is cancelled for good.
        using var ignoreInterrupt = PosixSignalRegistration.Create(PosixSignal.SIGINT, context => context.Cancel = true);

        try
        {
            if (args.Contains(CaptureSelfTest.FLAG, StringComparer.Ordinal))
            {
                // Before Avalonia starts, and instead of it. The capture stack has no UI
                // dependency, and the sessions this diagnoses — a headless container, a Wayland
                // desktop with a misconfigured portal — are exactly the ones where bringing up a
                // window is the thing that fails first and hides the answer.
                return CaptureSelfTest.RunAsync().GetAwaiter().GetResult();
            }

            // Before Avalonia and before AppPaths: a second copy must not start a UI, move data folders or open the
            // database. It forwards its command line to the running copy and exits.
            var instance = SingleInstanceChannel.Acquire(SingleInstanceChannel.ResolveInstanceKey());
            if (!instance.IsPrimary)
            {
                var exitCode = ForwardOrTakeOver(ref instance, args);
                if (exitCode != null)
                {
                    return exitCode.Value;
                }
            }

            using var primary = instance;
            SingleInstanceChannel.Current = primary;
            primary.StartListening();
            BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
            return EXIT_SUCCESS;
        }
        catch (Exception exception)
        {
            // Last-resort boundary. Rethrowing here would replace a written explanation with an
            // operating-system crash dialog that says nothing useful and disappears.
            WriteCrashEntry("Fatal - the application could not start or could not continue", exception);
            return EXIT_FAILURE;
        }
    }

    /// <summary>A second copy: hand the command line to the running copy, or become the primary if it is going away.</summary>
    /// <returns>The exit code when this copy is done, or null when it took the lock and should start normally.</returns>
    /// <remarks>
    /// Never throws and never writes a crash entry: the crash path constructs <see cref="AppPaths"/>, which a second copy
    /// must not do. A first copy that holds the lock but does not answer is usually mid-shutdown, so the lock is retried
    /// for a short while before the user is told to try again.
    /// </remarks>
    private static int? ForwardOrTakeOver(ref SingleInstanceChannel instance, string[] args)
    {
        var command = SingleInstanceChannel.BuildCommand(args);
        if (instance.TryForward(command, TimeSpan.FromMilliseconds(FORWARD_TIMEOUT_MS)))
        {
            instance.Dispose();
            return EXIT_SUCCESS;
        }

        instance.Dispose();
        var key = SingleInstanceChannel.ResolveInstanceKey();
        var deadline = Environment.TickCount64 + TAKE_OVER_WAIT_MS;
        while (Environment.TickCount64 < deadline)
        {
            Thread.Sleep(TAKE_OVER_POLL_MS);
            var retry = SingleInstanceChannel.Acquire(key);
            if (retry.IsPrimary)
            {
                instance = retry;
                return null;
            }

            if (retry.TryForward(command, TimeSpan.FromMilliseconds(TAKE_OVER_POLL_MS)))
            {
                retry.Dispose();
                return EXIT_SUCCESS;
            }

            retry.Dispose();
        }

        Console.Error.WriteLine(NOT_ANSWERING_MESSAGE);
        return EXIT_FAILURE;
    }

    /// <summary>Used by the Avalonia XAML designer as well as by <see cref="Main"/>.</summary>
    public static AppBuilder BuildAvaloniaApp()
    {
        var builder = AppBuilder.Configure<App>()
            .UsePlatformDetect()

            // The embedded Inter font guarantees identical text rendering on a bare Linux box with
            // no fonts installed, which is exactly the machine a bug gets reproduced on.
            .WithInterFont()
            .LogToTrace();

#if DEBUG
        builder = builder.WithDeveloperTools();
#endif

        return builder;
    }

    private static void OnUnhandledException(object? sender, UnhandledExceptionEventArgs e) =>
        WriteCrashEntry(
            $"Unhandled exception - IsTerminating={e.IsTerminating.ToString(CultureInfo.InvariantCulture)}",
            e.ExceptionObject as Exception);

    private static void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        WriteCrashEntry("Unobserved task exception", e.Exception);

        // Marking it observed stops the finaliser thread from tearing the process down over a
        // background failure that has now been recorded.
        e.SetObserved();
    }

    /// <summary>Appends one entry to <c>logs/crash.log</c>. Never throws, whatever happens.</summary>
    private static void WriteCrashEntry(string context, Exception? exception)
    {
        try
        {
            AppPaths paths = new();
            var directory = Path.GetDirectoryName(paths.CrashLogPath);

            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            var entry =
                $"[{DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture)}] {context}"
                + Environment.NewLine
                + (exception?.ToString() ?? "(no exception object was supplied)")
                + Environment.NewLine
                + Environment.NewLine;

            lock (_crashLogGate)
            {
                File.AppendAllText(paths.CrashLogPath, entry);
            }
        }
        catch (Exception writeFailure)
        {
            // The crash log itself is unwritable — a read-only folder, or a full disk. There is
            // nowhere left to record anything, so standard error is the only remaining channel and
            // throwing from here would hide the original failure behind this one.
            Console.Error.WriteLine($"{AppConstants.APP_NAME}: the crash log could not be written. {writeFailure.Message}");
            Console.Error.WriteLine(exception?.ToString());
        }
    }
}
