using System.Collections.Concurrent;
using System.Globalization;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;
using NotPad.Core.Focus;
using NotPad.Core.Storage;

namespace NotPad.Core.Instance;

/// <summary>One running copy per data folder: a lock file that says who is first, and a pipe the others talk to it through.</summary>
/// <remarks>
/// <para>
/// <b>A lock file, not a named mutex.</b> It behaves the same on Windows and Linux (on Unix .NET maps
/// <see cref="FileShare.None"/> to <c>flock</c>), and the operating system releases it when the process dies, so a crash
/// never leaves a copy that refuses to start. The file itself is never deleted; it is only ever held.
/// </para>
/// <para>
/// <b>The key is the data folder, and it is worked out without constructing <see cref="AppPaths"/></b>, whose constructor
/// moves data folders and migrates legacy ones: a second copy must not touch the data at all. Two copies pointed at
/// different data folders are different instances and both run.
/// </para>
/// <para>
/// <b>A second copy never opens the database.</b> It sends one line (<c>show</c>, <c>quick-note</c> or
/// <c>open</c>, a tab and a full path) and exits. The primary queues it until the shell drains it. The pipe is
/// <see cref="PipeOptions.CurrentUserOnly"/>, a message is at most <see cref="MAX_MESSAGE_BYTES"/> bytes, and anything
/// malformed is dropped with only its verb logged, never the payload.
/// </para>
/// <para>
/// <b>It fails open.</b> A lock file that cannot be opened for a reason other than "someone holds it" (permissions, a
/// missing folder) gives a normal, primary copy with no IPC, which is how the application behaved before this existed
/// and is safe because the store already tolerates a second writer. Nothing here throws.
/// </para>
/// </remarks>
internal sealed class SingleInstanceChannel(string pipeName, FileStream? lockStream, bool isPrimary, string? ipcDisabledReason)
    : IDisposable
{
    internal const string QUICK_NOTE_ARGUMENT = "--quick-note";

    private const string LOCK_FILE_FORMAT = "notpad-{0}.lock";
    private const string PIPE_NAME_PREFIX = "notpad-";
    private const int HASH_HEX_CHARS = 16;
    private const int MAX_MESSAGE_BYTES = 4096;
    private const int CLIENT_READ_TIMEOUT_MS = 2000;
    private const int MAX_CONSECUTIVE_FAILURES = 3;

    /// <summary>Two, so the next listener can open before the current one closes; only this process ever serves the name.</summary>
    private const int MAX_SERVER_INSTANCES = 2;

    /// <summary>The waits before the listener is rebuilt after it failed; the last one repeats. It never gives up for good.</summary>
    private static readonly int[] _listenerRetryDelaysMs = [1000, 5000, 30000];
    private const int LISTENER_STOP_WAIT_MS = 1000;
    private const int MAX_LOGGED_VERB_CHARS = 16;
    private const string VERB_SHOW = "show";
    private const string VERB_QUICK_NOTE = "quick-note";
    private const string VERB_OPEN = "open";
    private const char ARGUMENT_SEPARATOR = '\t';
    private const char LINE_END = '\n';
    private const string RUNTIME_DIRECTORY_VARIABLE = "XDG_RUNTIME_DIR";
    private const string UNIX_PIPE_FILE_PREFIX = "CoreFxPipe_";
    private const string EMPTY_VERB = "(empty)";

    private readonly ConcurrentQueue<InstanceCommand> _queue = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly Lock _gate = new();

    private ILogSink _log = NullLogSink.Instance;
    private bool _disabledReasonLogged;
    private Task? _listener;
    private bool _disposed;

    /// <summary>The channel <c>Program.Main</c> acquired; null in tests and in any process that never ran it.</summary>
    public static SingleInstanceChannel? Current { get; set; }

    /// <summary>True for the copy that holds the lock, and for a copy that failed open.</summary>
    public bool IsPrimary => isPrimary;

    /// <summary>The pipe this key's primary listens on; for tests that write raw bytes to it.</summary>
    internal string PipeName => pipeName;

    /// <summary><see cref="NullLogSink"/> until the application has a log; a fail-open reason is written once one is set.</summary>
    public ILogSink Log
    {
        get => _log;
        set
        {
            _log = value;
            if (ipcDisabledReason != null && !_disabledReasonLogged)
            {
                _disabledReasonLogged = true;
                _log.Warn($"SingleInstanceChannel - running without single instance - Reason={ipcDisabledReason}");
            }
        }
    }

    /// <summary>Raised on a pool thread after a command was queued; drain it with <see cref="TryDequeue"/>.</summary>
    public event EventHandler? CommandQueued;

    /// <summary>The instance key: the data folder this copy would use, normalised, without touching the disk.</summary>
    /// <remarks>Never constructs <see cref="AppPaths"/>: its constructor performs pending data-folder moves.</remarks>
    public static string ResolveInstanceKey()
    {
        var overridden = FirstNonBlank(
            Environment.GetEnvironmentVariable(AppConstants.DATA_DIRECTORY_ENVIRONMENT_VARIABLE),
            Environment.GetEnvironmentVariable(AppConstants.LEGACY_DATA_DIRECTORY_ENVIRONMENT_VARIABLE));
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(overridden ?? AppPaths.ResolveDefaultRootDirectory()));

        // NTFS is case-insensitive, so two spellings of one folder must be one instance there.
        return OperatingSystem.IsWindows() ? root.ToUpperInvariant() : root;
    }

    /// <summary>Takes the lock for <paramref name="instanceKey"/>, or learns that another copy holds it. Never throws.</summary>
    public static SingleInstanceChannel Acquire(string instanceKey)
    {
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(instanceKey)))[..HASH_HEX_CHARS]
            .ToLowerInvariant();
        var pipeName = PIPE_NAME_PREFIX + hash;

        try
        {
            var lockPath = Path.Combine(ResolveLockDirectory(), string.Format(CultureInfo.InvariantCulture, LOCK_FILE_FORMAT, hash));
            FileStream stream = new(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            return new SingleInstanceChannel(pipeName, stream, isPrimary: true, ipcDisabledReason: null);
        }
        catch (Exception exception) when (exception is UnauthorizedAccessException
            or DirectoryNotFoundException or PathTooLongException or FileNotFoundException)
        {
            // Not "someone holds it": the file cannot be had at all. Fail open, as the application behaved before.
            return new SingleInstanceChannel(pipeName, lockStream: null, isPrimary: true, exception.GetType().Name);
        }
        catch (IOException)
        {
            // Windows reports a sharing violation and Unix EWOULDBLOCK from flock; both are another copy holding it.
            return new SingleInstanceChannel(pipeName, lockStream: null, isPrimary: false, ipcDisabledReason: null);
        }
        catch (Exception exception)
        {
            // Last-resort boundary: this runs before any log exists, and the contract is that start-up never fails here.
            Console.Error.WriteLine($"{AppConstants.APP_NAME}: single-instance check skipped. {exception.GetType().Name}");
            return new SingleInstanceChannel(pipeName, lockStream: null, isPrimary: true, exception.GetType().Name);
        }
    }

    /// <summary>What this command line asks for: the quick-note box, a file to open, or just the window.</summary>
    /// <remarks>A file is the first argument naming an existing file, the same rule as the start-up path in <c>App</c>.</remarks>
    public static InstanceCommand BuildCommand(IReadOnlyList<string> args)
    {
        if (args.Contains(QUICK_NOTE_ARGUMENT, StringComparer.Ordinal))
        {
            return new InstanceCommand(InstanceCommandKind.QuickNote, Path: null);
        }

        foreach (var argument in args)
        {
            if (!string.IsNullOrWhiteSpace(argument) && File.Exists(argument))
            {
                return new InstanceCommand(InstanceCommandKind.Open, Path.GetFullPath(argument));
            }
        }

        return new InstanceCommand(InstanceCommandKind.Show, Path: null);
    }

    /// <summary>Starts taking commands from other copies. Primary only; idempotent; a failure leaves the app without IPC.</summary>
    public void StartListening()
    {
        lock (_gate)
        {
            if (!isPrimary || ipcDisabledReason != null || _disposed || _listener != null)
            {
                return;
            }

            var token = _stop.Token;
            _listener = Task.Run(() => ListenAsync(token), CancellationToken.None);
        }
    }

    /// <summary>Stops taking commands. Idempotent.</summary>
    public void StopListening()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _stop.Cancel();
        }
    }

    /// <summary>Sends <paramref name="command"/> to the primary. Secondary only.</summary>
    /// <returns>False when nobody answered within <paramref name="timeout"/>, or the command could not be sent.</returns>
    public bool TryForward(InstanceCommand command, TimeSpan timeout)
    {
        if (isPrimary)
        {
            return false;
        }

        var bytes = Encoding.UTF8.GetBytes(Encode(command) + LINE_END);
        if (bytes.Length > MAX_MESSAGE_BYTES)
        {
            Log.Warn($"SingleInstanceChannel - not forwarded, the message is too long - Kind={command.Kind}");
            return false;
        }

        // The primary may only take the foreground if the process that has it allows so; that is this one.
        ForegroundWindow.AllowAnyToTakeForeground();

        try
        {
            using NamedPipeClientStream client = new(".", pipeName, PipeDirection.Out, PipeOptions.CurrentUserOnly);
            client.Connect((int)timeout.TotalMilliseconds);
            client.Write(bytes);
            client.Flush();
            if (OperatingSystem.IsWindows())
            {
                // Closing before the server has read the bytes would discard them on Windows.
                client.WaitForPipeDrain();
            }

            return true;
        }
        catch (Exception exception) when (exception is TimeoutException or IOException or UnauthorizedAccessException)
        {
            Log.Warn($"SingleInstanceChannel - not forwarded - Kind={command.Kind} Error={exception.GetType().Name}");
            return false;
        }
    }

    public bool TryDequeue(out InstanceCommand command)
    {
        if (_queue.TryDequeue(out var queued))
        {
            command = queued;
            return true;
        }

        command = null!;
        return false;
    }

    /// <summary>Stops listening and releases the lock, so another copy can become the primary.</summary>
    public void Dispose()
    {
        Task? listener;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _stop.Cancel();
            listener = _listener;
        }

        // The listener catches everything it can meet, so waiting only bounds the time it takes to see the cancel.
        _ = listener?.Wait(LISTENER_STOP_WAIT_MS);
        _stop.Dispose();
        lockStream?.Dispose();
    }

    /// <summary>The wire form of a command: one line, verb first.</summary>
    internal static string Encode(InstanceCommand command) => command.Kind switch
    {
        InstanceCommandKind.QuickNote => VERB_QUICK_NOTE,
        InstanceCommandKind.Open => VERB_OPEN + ARGUMENT_SEPARATOR + command.Path,
        _ => VERB_SHOW
    };

    /// <summary>Reads one line back into a command, or null for anything malformed (an unknown verb, a relative path).</summary>
    internal static InstanceCommand? Parse(string line)
    {
        var separator = line.IndexOf(ARGUMENT_SEPARATOR, StringComparison.Ordinal);
        var verb = separator < 0 ? line : line[..separator];
        var argument = separator < 0 ? null : line[(separator + 1)..];

        return verb switch
        {
            VERB_SHOW when argument == null => new InstanceCommand(InstanceCommandKind.Show, Path: null),
            VERB_QUICK_NOTE when argument == null => new InstanceCommand(InstanceCommandKind.QuickNote, Path: null),
            VERB_OPEN when argument != null && Path.IsPathFullyQualified(argument) => new InstanceCommand(InstanceCommandKind.Open, argument),
            _ => null
        };
    }

    private static string? FirstNonBlank(params string?[] values) =>
        values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value))?.Trim();

    /// <summary><c>$XDG_RUNTIME_DIR</c> when it exists (private to the user, cleared at logout), else the temp folder.</summary>
    private static string ResolveLockDirectory()
    {
        var runtime = Environment.GetEnvironmentVariable(RUNTIME_DIRECTORY_VARIABLE);
        return !string.IsNullOrWhiteSpace(runtime) && Directory.Exists(runtime) ? runtime : Path.GetTempPath();
    }

    /// <summary>The verb of a dropped message, cut to letters and dashes, so nothing of the payload reaches the log.</summary>
    private static string DescribeVerb(string line)
    {
        var verb = new string([.. line.TakeWhile(c => char.IsAsciiLetter(c) || c == '-').Take(MAX_LOGGED_VERB_CHARS)]);
        return verb.Length == 0 ? EMPTY_VERB : verb;
    }

    private async Task ListenAsync(CancellationToken cancellationToken)
    {
        var staleSocketRemoved = false;
        var failures = 0;
        NamedPipeServerStream? next = null;

        while (!cancellationToken.IsCancellationRequested)
        {
            NamedPipeServerStream server;
            if (next != null)
            {
                server = next;
                next = null;
            }
            else
            {
                try
                {
                    server = CreateServer();
                }
                catch (IOException exception) when (!staleSocketRemoved && !OperatingSystem.IsWindows())
                {
                    // This copy holds the lock, so no other primary can be listening on this name: the socket file is left
                    // over from a run that crashed, and removing it is safe.
                    staleSocketRemoved = true;
                    Log.Warn($"SingleInstanceChannel - removing a stale socket - Error={exception.GetType().Name}");
                    AtomicFile.TryDelete(Path.Combine(Path.GetTempPath(), UNIX_PIPE_FILE_PREFIX + pipeName));
                    continue;
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
                {
                    // Retried rather than given up on: a dead listener makes every later launch silently do nothing.
                    failures++;
                    Log.Warn($"SingleInstanceChannel - not listening yet; retrying - Error={exception.GetType().Name} Failures={failures}");
                    if (!await WaitBeforeRetryAsync(failures, cancellationToken))
                    {
                        return;
                    }

                    continue;
                }
            }

            try
            {
                await ServeOneAsync(server, cancellationToken);
                failures = 0;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                Log.Info("SingleInstanceChannel - stopped listening");
                return;
            }
            catch (Exception exception) when (exception is IOException or ObjectDisposedException)
            {
                // A client hanging up mid-message costs only that message; a pipe that keeps failing is rebuilt after a wait.
                failures++;
                Log.Warn($"SingleInstanceChannel - a message was lost - Error={exception.GetType().Name} Failures={failures}");
                if (failures >= MAX_CONSECUTIVE_FAILURES && !await WaitBeforeRetryAsync(failures - MAX_CONSECUTIVE_FAILURES + 1, cancellationToken))
                {
                    return;
                }
            }
            finally
            {
                // The next instance exists before this one goes. On Unix the listening socket lives only while an instance
                // does, so closing first would let a sender connect to a socket that is being torn down: its bytes are
                // accepted and then lost, and it reports success. With the next instance open, the socket never closes.
                if (!cancellationToken.IsCancellationRequested)
                {
                    next = TryCreateNextServer();
                }

                await server.DisposeAsync();
            }
        }

        if (next != null)
        {
            await next.DisposeAsync();
        }
    }

    private NamedPipeServerStream CreateServer() => new(
        pipeName,
        PipeDirection.In,
        MAX_SERVER_INSTANCES,
        PipeTransmissionMode.Byte,
        PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

    /// <summary>The instance that takes over from the current one, or null to let the loop build one the usual way.</summary>
    private NamedPipeServerStream? TryCreateNextServer()
    {
        try
        {
            return CreateServer();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            Log.Warn($"SingleInstanceChannel - could not open the next listener early - Error={exception.GetType().Name}");
            return null;
        }
    }

    /// <summary>Waits before the next try; false when listening was stopped meanwhile.</summary>
    private static async Task<bool> WaitBeforeRetryAsync(int attempt, CancellationToken cancellationToken)
    {
        var delay = _listenerRetryDelaysMs[Math.Min(attempt, _listenerRetryDelaysMs.Length) - 1];
        try
        {
            await Task.Delay(delay, cancellationToken);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    private async Task ServeOneAsync(NamedPipeServerStream server, CancellationToken cancellationToken)
    {
        await server.WaitForConnectionAsync(cancellationToken);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(CLIENT_READ_TIMEOUT_MS);

        var buffer = new byte[MAX_MESSAGE_BYTES + 1];
        var total = 0;
        try
        {
            while (total < buffer.Length)
            {
                var read = await server.ReadAsync(buffer.AsMemory(total), timeout.Token);
                if (read == 0)
                {
                    break;
                }

                total += read;
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            Log.Warn("SingleInstanceChannel - message dropped, the sender was too slow");
            return;
        }

        if (total > MAX_MESSAGE_BYTES)
        {
            Log.Warn("SingleInstanceChannel - message dropped, it is too long");
            return;
        }

        var line = Encoding.UTF8.GetString(buffer, 0, total).TrimEnd('\r', LINE_END);
        var command = Parse(line);
        if (command == null)
        {
            Log.Warn($"SingleInstanceChannel - message dropped - Verb={DescribeVerb(line)}");
            return;
        }

        _queue.Enqueue(command);
        Log.Info($"SingleInstanceChannel - command queued - Kind={command.Kind}");
        CommandQueued?.Invoke(this, EventArgs.Empty);
    }
}
