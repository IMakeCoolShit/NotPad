using System.Diagnostics;
using NotPad.Core.Instance;
using Xunit;

namespace NotPad.Tests;

/// <summary>A real second copy of the built application, started twice against one data folder, forwards and exits.</summary>
/// <remarks>
/// The first copy is this test process holding the lock through the same channel <c>Program</c> uses, so no window is
/// ever shown on the desktop. The second is the real self-contained executable from the application's own build output
/// (the copy beside the tests has no runtime, because the app is self-contained). If forwarding were broken it would take
/// over after its wait and start a UI, so it is killed on timeout.
/// </remarks>
public sealed class SingleInstanceProcessTests : IDisposable
{
    private const int EXIT_WAIT_MS = 30000;
    private const int EXIT_SUCCESS = 0;
    private const string APPLICATION_NAME = "NotPad";
    private const string WINDOWS_EXECUTABLE_EXTENSION = ".exe";

    /// <summary>From <c>tests/NotPad.Tests/bin/{Configuration}/{tfm}/</c> up to the repository root.</summary>
    private const int LEVELS_TO_REPOSITORY_ROOT = 5;

    private static readonly TimeSpan _queueWait = TimeSpan.FromSeconds(10);

    private readonly TestEnvironment _environment = new();

    public void Dispose() => _environment.Dispose();

    [Fact]
    public async Task SecondProcess_QuickNote_ForwardsAndExitsWithoutOpeningTheDatabaseAsync()
    {
        var command = await RunSecondCopyAsync(SingleInstanceChannel.QUICK_NOTE_ARGUMENT);

        Assert.Equal(InstanceCommandKind.QuickNote, command.Kind);
    }

    [Fact]
    public async Task SecondProcess_File_ForwardsTheFullPathAsync()
    {
        var path = Path.Combine(_environment.RootDirectory, "outside.txt");
        await File.WriteAllTextAsync(path, "body");

        var command = await RunSecondCopyAsync(path);

        Assert.Equal(InstanceCommandKind.Open, command.Kind);
        Assert.Equal(Path.GetFullPath(path), command.Path);
    }

    /// <summary>Holds the lock for this test's data folder, runs the real application with <paramref name="argument"/>, and returns what it forwarded.</summary>
    private async Task<InstanceCommand> RunSecondCopyAsync(string argument)
    {
        Assert.False(File.Exists(_environment.Paths.DatabasePath));

        // TestEnvironment set the data folder variable, so this is the key the child resolves too.
        using var primary = SingleInstanceChannel.Acquire(SingleInstanceChannel.ResolveInstanceKey());
        Assert.True(primary.IsPrimary);
        var queued = WaitForCommandAsync(primary);
        primary.StartListening();

        ProcessStartInfo start = new(FindApplication())
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
        };
        start.ArgumentList.Add(argument);

        using var child = Process.Start(start);
        Assert.NotNull(child);
        using CancellationTokenSource timeout = new(EXIT_WAIT_MS);
        try
        {
            await child.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            child.Kill(entireProcessTree: true);
            Assert.Fail("The second copy did not exit; it did not forward.");
        }

        Assert.Equal(EXIT_SUCCESS, child.ExitCode);
        var command = await queued.WaitAsync(_queueWait);

        // The second copy never constructed AppPaths or opened the database.
        Assert.False(File.Exists(_environment.Paths.DatabasePath));
        return command;
    }

    /// <summary>The application's own build output for this configuration: <c>src/NotPad/bin/{Configuration}/{tfm}/{rid}/</c>.</summary>
    private static string FindApplication()
    {
        var testOutput = new DirectoryInfo(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar));
        var framework = testOutput.Name;
        var configuration = testOutput.Parent!.Name;
        var root = testOutput;
        for (var level = 0; level < LEVELS_TO_REPOSITORY_ROOT; level++)
        {
            root = root.Parent!;
        }

        var fileName = APPLICATION_NAME + (OperatingSystem.IsWindows() ? WINDOWS_EXECUTABLE_EXTENSION : string.Empty);
        var output = new DirectoryInfo(Path.Combine(root.FullName, "src", APPLICATION_NAME, "bin", configuration, framework));
        var executable = output.Exists
            ? output.EnumerateFiles(fileName, SearchOption.AllDirectories).OrderByDescending(file => file.LastWriteTimeUtc).FirstOrDefault()
            : null;
        Assert.True(executable != null, "The application's build output was not found; build src/NotPad first.");
        return executable.FullName;
    }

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

        return completion.Task;
    }
}
